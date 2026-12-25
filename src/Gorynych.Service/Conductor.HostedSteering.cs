using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class AgentHost
{
    // One source per open route. Even closing and reopening on the very
    // same physical connection must invalidate the previous capability.
    internal sealed record SteeringSource(InputChat Chat, Guid Token);
    Dictionary<string, SteeringSource>? steeringSources; // linksGate

    internal SteeringSource? BindSteeringRoute(InputChat chat, HostLink expected) =>
        OnCurrentRoute<SteeringSource?>(chat.Session, expected.Rpc, link =>
        {
            if (link != expected || link.HostId is null || Name != "claude-acp") return null;
            steeringSources ??= new(StringComparer.Ordinal);
            if (steeringSources.TryGetValue(chat.Session, out var current))
                return current.Chat == chat ? current : null;
            return steeringSources[chat.Session] = new(chat, Guid.NewGuid());
        }, null);

    internal SteeringSource? AdmitSteering(string session, JsonRpcConnection rpc, string hostId, Guid token) =>
        OnCurrentRoute<SteeringSource?>(session, rpc, link =>
            link.HostId == hostId && steeringSources?.TryGetValue(session, out var current) == true &&
                current.Token == token ? current : null, null);
}

public sealed partial class Conductor
{
    int pendingProcessing;
    internal int PendingProcessing => Volatile.Read(ref pendingProcessing);

    // Admission under linksGate is the fence. Once admitted, the immutable
    // source identifies only old attempts even if the worker runs after a move.
    void OnSteeringProcessed(AgentHost host, JsonNode? args, JsonRpcConnection? rpc, string? hostId)
    {
        if (options.HostedSteeringQueue is not { } queue || rpc is null || hostId is null ||
            args is not JsonObject data || data["_meta"] is not JsonObject meta ||
            UpdateMetadata.Text(data["sessionId"]) is not { Length: > 0 } session ||
            !Guid.TryParseExact(UpdateMetadata.Text(meta[UpstreamV2Connection.Processed]), "D", out var token) ||
            !Guid.TryParseExact(UpdateMetadata.Text(data["messageId"]), "D", out var native) || native == Guid.Empty ||
            !Guid.TryParseExact(UpdateMetadata.Text(data["resultId"]), "D", out var result) || result == Guid.Empty ||
            host.AdmitSteering(session, rpc, hostId, token) is not { } source) return;

        var attempt = UpstreamV2Connection.ReadAttempt(meta[UpstreamV2Connection.SteeringAttempt]);
        if (attempt == null && meta.ContainsKey(UpstreamV2Connection.SteeringAttempt)) return;

        // Never block the RPC reader on SQLite. Overflow and I/O failure
        // leave delivery unresolved and cannot authorize a second send.
        if (Interlocked.Increment(ref pendingProcessing) > 128)
        {
            Interlocked.Decrement(ref pendingProcessing);
            ServiceLog.Warn("Hosted steering confirmation backlog full.");
            return;
        }
        Track(Task.Run(() =>
        {
            try
            {
                if (!queue.ObserveProcessed(source.Chat, token, native, result, attempt))
                    ServiceLog.Warn("Unmatched or conflicting hosted steering confirmation.");
            }
            catch (Exception e)
            {
                ServiceLog.Warn($"Hosted steering confirmation failed: {e.GetType().Name}");
            }
            finally { Interlocked.Decrement(ref pendingProcessing); }
        }));
    }
}
