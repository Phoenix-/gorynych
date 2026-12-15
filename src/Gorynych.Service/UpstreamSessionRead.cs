using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class UpstreamV2Connection
{
    const string SessionReadMethod = "_session/read";
    static readonly TimeSpan ReadPoll = TimeSpan.FromSeconds(4);
    readonly CancellationTokenSource readingStopped = new();
    readonly SemaphoreSlim readGate = new(1, 1);
    readonly ConcurrentDictionary<string, ReadOnlyOpen> readers = new(StringComparer.Ordinal);
    ReadBatch? activeRead;
    bool sessionRead;
    bool statusRead;

    sealed class ReadOnlyOpen(string id, string? cwd)
    {
        public string Id { get; } = id;
        public string? Cwd { get; } = cwd;
        public string? Cursor { get; set; }
        public bool ReplayAtNextOpen { get; set; }
        public bool SeenHolder { get; set; }
        public string? ReleaseMark { get; set; }
        public JsonObject? LastTitle { get; set; }
    }

    sealed class ReadBatch(string root, SubagentRouting subagents)
    {
        readonly HashSet<string> children = new(StringComparer.Ordinal);
        public List<JsonObject> Updates { get; } = [];

        public bool Stage(JsonObject notification)
        {
            if (UpdateMetadata.Text(notification["sessionId"]) is not { } id ||
                notification["update"] is not JsonObject row ||
                id != root && !children.Contains(id) && subagents.RootOf(id) != root) return false;
            if (SubagentRouting.Announcement(row) is { } child) children.Add(child);
            if (UpdateMetadata.Text(row["sessionUpdate"]) != "cursor_update")
                Updates.Add(notification);
            return true;
        }

        public bool HasHistory => Updates.Any(args => SessionJournal.IsTurnKind(
            UpdateMetadata.Text(args["update"]?["sessionUpdate"])));
    }

    void ReadCapabilities(JsonNode? metadata)
    {
        if (metadata is not JsonObject meta || meta["sessionRead"] is not JsonObject read) return;
        sessionRead = read["supported"] is JsonValue value && value.TryGetValue<bool>(out var supported) && supported;
        statusRead = name == "claude-acp" && read["filters"] is JsonObject filters && filters["subagents"] is JsonObject;
    }

    JsonNode? AdvertiseCatchUp(JsonNode? response)
    {
        if (sessionRead && response is JsonObject initialize)
        {
            if (initialize["agentCapabilities"] is not JsonObject capabilities)
                initialize["agentCapabilities"] = capabilities = new JsonObject();
            if (capabilities["_meta"] is not JsonObject meta)
                capabilities["_meta"] = meta = new JsonObject();
            meta[GorynychProtocol.CapCatchUp] = true;
        }
        return response;
    }

    internal void StopReading() => readingStopped.Cancel();

    async Task<JsonNode?> RequestWithReadFallbackAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (request.Params is not JsonObject parameters ||
            UpdateMetadata.Text(parameters["sessionId"]) is not { } id)
            return await AgentRequestAsync(request, ct);

        if (request.Method == GorynychProtocol.MethodCatchUp && sessionRead)
            return await CatchUpReaderAsync(id, parameters, ct);

        if (request.Method is AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete)
        {
            if (await ForgetReaderAsync(id, ct) && request.Method == AcpMethods.Agent.SessionClose) return new JsonObject();
            return await AgentRequestAsync(request, ct);
        }

        if (request.Method is not (AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume) || !sessionRead)
            return await AgentRequestAsync(request, ct);

        await ForgetReaderAsync(id, ct);
        try { return await AgentRequestAsync(request, ct); }
        catch (JsonRpcException e) when (UpstreamWriterRefusal.Holder(name, e) is { } holder)
        {
            var reader = new ReadOnlyOpen(id, UpdateMetadata.Text(parameters["cwd"]))
            {
                SeenHolder = writerHeld?.Invoke(id) == true,
            };
            await readGate.WaitAsync(ct);
            try
            {
                var batch = await ReadAsync(reader, ct);
                if (IsV2) openSessions.TryAdd(id, 0);
                await PublishReadAsync(reader, batch);
                readers[id] = reader;
            }
            finally { readGate.Release(); }

            request.AfterResult(() =>
            {
                _ = FollowAsync(reader);
                return Task.CompletedTask;
            });
            return new JsonObject
            {
                ["_meta"] = new JsonObject
                {
                    [GorynychProtocol.MetaInteractivity] = GorynychProtocol.InteractivityReadOnly,
                    [GorynychProtocol.MetaInteractivityReason] = $"This session is open in {holder}. Close it there before prompting here.",
                    [GorynychProtocol.MetaOpenElsewhere] = holder,
                },
            };
        }
    }

    async Task<JsonObject> CatchUpReaderAsync(string id, JsonObject parameters, CancellationToken ct)
    {
        await readGate.WaitAsync(ct);
        try
        {
            if (!readers.TryGetValue(id, out var reader) || reader.ReplayAtNextOpen) return new JsonObject();
            var replayFrom = parameters["_meta"]?[GorynychProtocol.MetaReplayFrom] as JsonObject;
            var cursor = reader.ReleaseMark is { } mark &&
                UpdateMetadata.Text(replayFrom?["type"]) == GorynychProtocol.ReplayAfterMark &&
                UpdateMetadata.Text(replayFrom?["mark"]) == mark ? reader.Cursor : null;
            var final = new ReadOnlyOpen(id, reader.Cwd) { Cursor = cursor, LastTitle = reader.LastTitle };
            ReadBatch batch;
            try { batch = await ReadAsync(final, ct); }
            catch (JsonRpcException e) when (InvalidCursor(e))
            {
                reader.ReplayAtNextOpen = true;
                return new JsonObject();
            }
            if (cursor is not null && final.ReplayAtNextOpen)
            {
                reader.ReplayAtNextOpen = true;
                return new JsonObject();
            }
            await PublishReadAsync(final, batch);
            reader.Cursor = final.Cursor;
            reader.LastTitle = final.LastTitle;
            reader.ReplayAtNextOpen = final.ReplayAtNextOpen;
            var replay = new JsonObject { ["from"] = cursor is null ? "start" : "mark" };
            if (reader.Cursor is not null) replay["mark"] = reader.ReleaseMark = Guid.NewGuid().ToString("N");
            else reader.ReleaseMark = null;
            return new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.MetaReplay] = replay } };
        }
        finally { readGate.Release(); }
    }

    static bool InvalidCursor(JsonRpcException error) => error.Code == JsonRpcException.InvalidParams &&
        error.ErrorData is JsonObject data && UpdateMetadata.Text(data["reason"]) == "invalid_cursor";

    async Task<bool> ForgetReaderAsync(string id, CancellationToken ct)
    {
        if (!readers.ContainsKey(id)) return false;
        await readGate.WaitAsync(ct);
        try
        {
            if (!readers.TryRemove(id, out _)) return false;
            if (IsV2) ForgetSession(id);
            return true;
        }
        finally { readGate.Release(); }
    }

    async Task<ReadBatch> ReadAsync(ReadOnlyOpen reader, CancellationToken ct)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = reader.Id,
            ["replayFrom"] = reader.Cursor is { } cursor
                ? new JsonObject { ["type"] = "cursor", ["cursorId"] = cursor }
                : new JsonObject { ["type"] = "start" },
        };
        if (reader.Cwd is { } cwd) parameters["cwd"] = cwd;
        if (statusRead) parameters["filters"] = new JsonObject { ["subagents"] = "status" };
        var batch = new ReadBatch(reader.Id, subagents);
        Volatile.Write(ref activeRead, batch);
        try
        {
            // Keep staging until the peer settles the read. The input loop
            // dispatches its notifications in wire order before the response.
            ct.ThrowIfCancellationRequested();
            var result = await upstream.SendRequestAsync(SessionReadMethod, parameters, CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            var nextCursor = UpdateMetadata.Text(result?["cursorId"]);
            if (reader.Cursor is not null && string.IsNullOrEmpty(nextCursor))
            {
                // Older peers can answer a cursor read with a full replay.
                reader.ReplayAtNextOpen = true;
                return new ReadBatch(reader.Id, subagents);
            }
            reader.Cursor = string.IsNullOrEmpty(nextCursor) ? null : nextCursor;
            if (reader.Cursor is null && batch.HasHistory) reader.ReplayAtNextOpen = true;
            return batch;
        }
        finally { Volatile.Write(ref activeRead, null); }
    }

    async Task PublishReadAsync(ReadOnlyOpen reader, ReadBatch batch)
    {
        var root = IsV2 ? Session(reader.Id) : null;
        if (root is not null) _ = root.BeginReplay();
        try
        {
            foreach (var update in batch.Updates)
            {
                if (update["update"] is JsonObject row)
                {
                    var kind = UpdateMetadata.Text(row["sessionUpdate"]);
                    if (kind == "replay_complete" && !IsV2) continue;
                    if (kind == "session_info_update" && row.ContainsKey("title") &&
                        UpdateMetadata.Text(update["sessionId"]) == reader.Id)
                    {
                        if (JsonNode.DeepEquals(row, reader.LastTitle)) continue;
                        reader.LastTitle = row.DeepClone().AsObject();
                    }
                }
                await ForwardNotificationAsync(Update, update);
            }
        }
        finally { root?.EndReplay(); }
    }

    async Task FollowAsync(ReadOnlyOpen reader)
    {
        var ct = readingStopped.Token;
        try
        {
            while (true)
            {
                await Task.Delay(ReadPoll, time, ct);
                await readGate.WaitAsync(ct);
                try
                {
                    if (readers.GetValueOrDefault(reader.Id) != reader) return;
                    var held = writerHeld?.Invoke(reader.Id);
                    if (held == true) reader.SeenHolder = true;
                    // A refusal can be more authoritative than a probe that never
                    // identified the holder. A later absence alone cannot clear it.
                    if (held == false && reader.SeenHolder)
                    {
                        var meta = new JsonObject { [GorynychProtocol.MetaInteractivity] = GorynychProtocol.InteractivityFull };
                        // This mark names the already published batch on this connection.
                        // The native cursor remains in memory.
                        if (reader.Cursor is not null && !reader.ReplayAtNextOpen)
                            meta[GorynychProtocol.MetaHistoryMark] = reader.ReleaseMark = Guid.NewGuid().ToString("N");
                        await SendUpdateAsync(reader.Id, new JsonObject
                        {
                            ["sessionUpdate"] = "session_info_update", ["_meta"] = meta,
                        });
                        return;
                    }
                    if (!reader.ReplayAtNextOpen)
                    {
                        try
                        {
                            var batch = await ReadAsync(reader, ct);
                            await PublishReadAsync(reader, batch);
                        }
                        catch (JsonRpcException e)
                        {
                            if (InvalidCursor(e))
                                reader.ReplayAtNextOpen = true;
                            else ServiceLog.Warn($"{name} {reader.Id}: read poll failed: {e.Message}");
                        }
                    }
                }
                finally { readGate.Release(); }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }
}
