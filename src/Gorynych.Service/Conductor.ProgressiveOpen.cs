using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    // Full history requests only. A reconnect with a cursor, driver transfer or reattachment
    // must resolve native ownership and the exact replay boundary before answering.
    async Task<JsonNode?> TryProgressiveOpenAsync(ClientConnection client, SessionUse use, long? after,
        List<McpServer>? servers, CancellationToken ct, SessionOpenTiming timing)
    {
        var record = use.Record;
        var feed = use.Feed;
        var host = HostOf(record);
        var id = record.SessionId;
        if (feed.PendingJournalRepair is not null || !client.TakesNotices || host.Name is not ("claude-acp" or "codex-acp" or "omp") ||
            !record.Listed || record.SwitchedOpenPending || host.IsLive(id) || host.HasUnattachedHost(record) ||
            feed.ReattachedOpenRoute is not null || feed.ReadOnly is not null || feed.AgentTurnRunning ||
            feed.Clients().Length != 0 || !feed.OpenGate.Wait(0)) return null;

        JsonRpcConnection? target = null;
        var handedOff = false;
        try
        {
            if (host.IsLive(id) || feed.Clients().Length != 0) return null;
            var cached = feed.Journal.HasTurns;
            if (!cached)
            {
                if (host.Name == "omp") return null;
                await host.AwaitHostOfAsync(record, ct);
                if (host.IsLive(id)) return null;
                target = await host.OpenTargetAsync(id, ct, timing);
                if (host.IsLive(id) || !host.CanPreview(target)) return null;
                using (timing.Measure(SessionOpenTiming.Phase.CatchUp))
                    if (!await PreviewHistoryAsync(host, target, feed, record, ct) || !feed.Journal.HasTurns)
                        return null;
            }

            var position = after is null
                ? await feed.ReplayAndAttachAsync(client, false, ct, timing)
                : await feed.ResumeAndAttachAsync(client, after, target, false, ct, timing);
            await NoticeOnOpenAsync(feed, client);
            var result = WithLinkState(feed.State(), feed, position, host.SteersOn(target));
            if (client.IsV2 && feed.AvailableCommands() is { } commands) result.AsObject()["availableCommands"] = commands;
            timing.FirstHistory = cached ? "journal first" : "adapter history first";

            // Keep the reservation through the response write. An immediate prompt queues on
            // OpenGate and cannot open a second writer or bypass the client's MCP configuration.
            var answered = timing.WaitForResponseAsync();
            feed.EnterUse();
            handedOff = true;
            Track(FinishAsync());
            return result;

            async Task FinishAsync()
            {
                var token = shutdown.Token;
                var start = Stopwatch.GetTimestamp();
                try
                {
                    if (await Task.WhenAny(answered, client.Rpc.Completion).WaitAsync(token) != answered || !await answered) return;
                    if (feed.Clients().Length == 0 || IsStopping(host.Name)) return;
                    if (target is null)
                    {
                        await host.AwaitHostOfAsync(record, token);
                        if (host.IsLive(id)) return;
                        target = await host.OpenTargetAsync(id, token);
                    }
                    if (host.IsLive(id)) return;
                    if (cached && host.Name != "omp" && host.CanPreview(target))
                        await PreviewHistoryAsync(host, target, feed, record, token);
                    if (feed.Clients().Length == 0 || host.IsLive(id)) return;
                    feed.ProgressiveOpen = true;
                    await OpenAsync(host, target, store.Get(id) ?? record, token, servers);
                    if (host.Name == "codex-acp" && host.IsUpstreamV2(target))
                        await SendAttachedUpstreamStateAsync(host, target, client, feed);
                    else if (feed.Clients().Contains(client)) SendAttachedActivity(client, feed);
                    ServiceLog.Info($"{host.Name} {id}: background open finished in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception e)
                {
                    ServiceLog.Warn($"{host.Name} {id}: background open failed: {e.Message}");
                    if (!host.IsLive(id))
                        await SetInteractivityAsync(feed, new($"Showing saved history. Reopen to retry. {e.Message}", null));
                }
                finally
                {
                    feed.ProgressiveOpen = false;
                    if (target is not null) host.DoneOpening(target);
                    feed.OpenGate.Release();
                    feed.ExitUse();
                    IdleFromNow(id);
                }
            }
        }
        finally
        {
            if (!handedOff)
            {
                if (target is not null) host.DoneOpening(target);
                feed.OpenGate.Release();
            }
        }
    }

    async Task<bool> PreviewHistoryAsync(AgentHost host, JsonRpcConnection rpc, SessionFeed feed,
        SessionRecord record, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        feed.BeginHistoryImport(rpc);
        feed.BeginReplay(feed.Journal.MaxEntries, all: true);
        (List<JsonObject> Updates, bool Dropped) history;
        JsonNode? reply;
        try
        {
            reply = await rpc.SendRequestAsync(GorynychProtocol.MethodCatchUp, new JsonObject
            {
                ["sessionId"] = record.SessionId, ["cwd"] = record.Cwd,
                ["_meta"] = new JsonObject { [UpstreamV2Connection.PreviewHistory] = true },
            }, ct);
        }
        catch (Exception e) when (e is JsonRpcException or IOException)
        {
            ServiceLog.Info($"{host.Name} {record.SessionId}: preview unavailable: {e.Message}");
            return false;
        }
        finally
        {
            history = feed.EndReplay();
            feed.EndHistoryImport(rpc);
        }
        if (TextOf(reply?["_meta"]?[GorynychProtocol.MetaReplay]?["from"]) != "start") return false;
        ServiceLog.Info($"{host.Name} {record.SessionId}: preview {feed.ReplayInputBytes} bytes in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms");
        return await CatchUpAsync(host, feed, history.Updates, history.Dropped, HistoryCatchUp.Replayed.All, null);
    }
}
