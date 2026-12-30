using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

public sealed partial class Conductor
{
    internal bool NativeArchiveAvailable => NativeCatalog && options.NativeArchive is not null;

    // Apply the overlay only to an editor page. A cold resume must still
    // find an archived root, including on an otherwise empty page.
    void ProjectNativeArchive(string adapter, ListSessionsResponse page, bool includeArchived)
    {
        if (!NativeCatalog) return;
        var archive = options.NativeArchive ?? throw ArchiveUnavailable();
        foreach (var row in page.Sessions)
            (row.Meta ??= [])[GorynychProtocol.MetaArchived] = archive.IsArchived(adapter, row.SessionId);
        if (!includeArchived)
            page.Sessions.RemoveAll(row => (bool)row.Meta![GorynychProtocol.MetaArchived]!);
    }

    static JsonRpcException ArchiveUnavailable() =>
        new(JsonRpcException.InternalError, "The native archive is unavailable. The adapter catalog is unchanged.");

    internal async Task<JsonNode?> ArchiveNativeAsync(ClientConnection client, JsonRpcRequest request, CancellationToken ct)
    {
        var scope = client.AgentScope ?? DefaultAgent;
        if (!NativeArchiveAvailable || request.Params is not JsonObject args ||
            UpdateMetadata.Text(args["sessionId"]) is not { Length: > 0 } id ||
            args["archived"] is not JsonValue flag || !flag.TryGetValue<bool>(out var archived) ||
            args.ContainsKey("token") || args["_meta"]?[GorynychProtocol.MetaPeerToken] is not null ||
            args["_meta"]?[GorynychProtocol.MetaAgent] is { } agent && UpdateMetadata.Text(agent) != scope)
            throw new JsonRpcException(JsonRpcException.InvalidParams, "Expected a native session ID and archive flag on this provider.");

        // Resolve via the same adapter proof as a cold open. Never resume,
        // create a peer offer, or issue any session input to set a flag.
        var record = await FindNativeRootAsync(options.NativeSelection!, id, ct, scope);
        if (record.Agent != scope) throw NativeHistoryUnavailable();
        await UpdateNativeArchiveAsync(scope, id, archived, ct);
        return new JsonObject();
    }

    async Task UpdateNativeArchiveAsync(string agent, string id, bool archived, CancellationToken ct)
    {
        await archiveGate.WaitAsync(ct);
        try
        {
            var archive = options.NativeArchive ?? throw ArchiveUnavailable();
            if (!archive.SetArchived(agent, id, archived)) return;
            AnnounceList(id, agent, "updated", activity: false);
            if (feeds.TryGetValue(id, out var feed)) feed.NotifyNativeArchive(archived);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ServiceLog.Warn($"Native archive update failed ({e.GetType().Name}).");
            throw ArchiveUnavailable();
        }
        finally { archiveGate.Release(); }
    }

    // Only the adapter's actual insertion receipt restores the card.
    // Metadata I/O cannot invalidate that receipt or invite another write.
    async Task RestoreNativeAfterInputAsync(string id)
    {
        if (options.NativeArchive is not { } archive ||
            options.NativeSelection?.OwnerOf(id) is not { } agent || !archive.IsArchived(agent, id)) return;
        try { await UpdateNativeArchiveAsync(agent, id, false, CancellationToken.None); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ServiceLog.Warn($"An accepted input could not restore its archived card ({e.GetType().Name}).");
        }
    }
}

internal sealed partial class SessionFeed
{
    internal void NotifyNativeArchive(bool archived)
    {
        lock (clientsGate)
        {
            if (native is not { CurrentUnderGate: true } stream) return;
            foreach (var reader in stream.Readers.Values)
                if (reader.Active && reader.CurrentUnderGate && !reader.Client.IsClosingV2(SessionId))
                    reader.Client.Notify(AcpMethods.Client.SessionUpdate, new JsonObject
                    {
                        ["sessionId"] = SessionId,
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "session_info_update",
                            ["_meta"] = new JsonObject { [GorynychProtocol.MetaArchived] = archived },
                        },
                    });
        }
    }
}
