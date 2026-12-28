using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed partial class UpstreamV2Connection
{
    const string SessionReadMethod = "_session/read";
    internal const string PreviewHistory = "gorynych/previewHistory";
    static readonly TimeSpan ReadPoll = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    readonly CancellationTokenSource readingStopped = new();
    readonly ConcurrentDictionary<string, ReadOnlyOpen> readers = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, ReadBatch> readStreams = new(StringComparer.Ordinal);
    bool sessionRead;
    bool statusRead;

    sealed class ReadOnlyOpen(string id, string? cwd)
    {
        public string Id { get; } = id;
        public string? Cwd { get; } = cwd;
        public string? Cursor { get; set; }
        public bool ReplayAtNextOpen { get; set; }
        public bool SeenHolder { get; set; }
        public bool WaitingForCwd { get; init; }
        public string? ReleaseMark { get; set; }
        public JsonObject? LastTitle { get; set; }
        public readonly SemaphoreSlim Gate = new(1, 1);
        readonly Lock pollGate = new();
        CancellationTokenSource? poll;
        int controls;

        public CancellationTokenSource? StartPoll()
        {
            lock (pollGate) return controls == 0 ? poll = new CancellationTokenSource() : null;
        }

        public void EndPoll()
        {
            lock (pollGate)
            {
                poll!.Dispose();
                poll = null;
            }
        }

        // A lifecycle request cancels an active poll before waiting for its session's gate.
        public async Task<T> ControlAsync<T>(Func<Task<T>> action, CancellationToken ct)
        {
            lock (pollGate)
            {
                controls++;
                poll?.Cancel();
            }
            try
            {
                await Gate.WaitAsync(ct);
                try { return await action(); }
                finally { Gate.Release(); }
            }
            finally
            {
                lock (pollGate) controls--;
            }
        }
    }

    sealed class ReadBatch(string root, SubagentRouting subagents)
    {
        readonly Lock gate = new();
        readonly HashSet<string> children = new(StringComparer.Ordinal);
        // Only PublishReadAsync consumes these markers, in batch order. Preview
        // does not establish a live route, and a previous read may have ended.
        readonly HashSet<string> finished = new(StringComparer.Ordinal);
        internal string? Owner(string id) => id == root ? null : root;
        internal bool IsHistory(string id, JsonObject update)
        {
            if (UpdateMetadata.Text(update["sessionUpdate"]) != "replay_complete")
                return !finished.Contains(id);
            finished.Add(id);
            return false;
        }
        bool discard;
        public List<JsonObject> Updates { get; } = [];
        public string? Cursor { get; set; }
        public readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Stage(string id, JsonObject row, JsonObject notification)
        {
            lock (gate)
            {
                if (id != root && !children.Contains(id) && subagents.RootOf(id) != root) return false;
                if (SubagentRouting.Announcement(row) is { } child) children.Add(child);
                if (!discard && UpdateMetadata.Text(row["sessionUpdate"]) != "cursor_update") Updates.Add(notification);
                return true;
            }
        }

        public void Discard()
        {
            lock (gate)
            {
                discard = true;
                Updates.Clear();
            }
        }

        public bool HasHistory => Updates.Any(args => SessionJournal.IsTurnKind(
            UpdateMetadata.Text(args["update"]?["sessionUpdate"])));
    }

    bool StageReadUpdate(JsonObject notification)
    {
        if (UpdateMetadata.Text(notification["sessionId"]) is not { } id || notification["update"] is not JsonObject row)
            return false;
        if (readStreams.TryGetValue(id, out var direct) && direct.Stage(id, row, notification)) return true;
        return readStreams.Values.Any(batch => batch.Stage(id, row, notification));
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
            meta[PreviewHistory] = true;
        }
        return response;
    }

    internal void StopReading() => readingStopped.Cancel();

    async Task<JsonNode?> RequestWithReadFallbackAsync(JsonRpcRequest request, CancellationToken ct)
    {
        if (request.Params is not JsonObject parameters ||
            UpdateMetadata.Text(parameters["sessionId"]) is not { } id)
            return await AgentRequestAsync(request, ct);

        readers.TryGetValue(id, out var existing);
        if (request.Method == GorynychProtocol.MethodCatchUp && sessionRead &&
            parameters["_meta"]?[PreviewHistory] is JsonValue flag && flag.TryGetValue<bool>(out var preview) && preview)
        {
            // A one-shot replay has no writer, polling loop, live route or reusable release mark.
            if (existing is not null || openSessions.ContainsKey(id)) return new JsonObject();
            var snapshot = new ReadOnlyOpen(id, UpdateMetadata.Text(parameters["cwd"]));
            var batch = await ReadAsync(snapshot, null, ct);
            try { await PublishReadAsync(snapshot, batch); }
            finally { if (IsV2) ForgetSession(id); }
            return new JsonObject { ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaReplay] = new JsonObject { ["from"] = "start" },
            } };
        }
        if (request.Method == GorynychProtocol.MethodCatchUp && sessionRead)
            return existing is null ? new JsonObject() :
                await existing.ControlAsync(() => CatchUpReaderAsync(existing, parameters, ct), ct);

        if (existing is not null && request.Method is AcpMethods.Agent.SessionClose or AcpMethods.Agent.SessionDelete)
            return await existing.ControlAsync(CloseReaderAsync, ct);

        if (request.Method is not (AcpMethods.Agent.SessionLoad or AcpMethods.Agent.SessionResume) || !sessionRead)
            return await AgentRequestAsync(request, ct);

        return existing is null ? await OpenAsync() : await existing.ControlAsync(OpenAsync, ct);

        async Task<JsonNode?> CloseReaderAsync()
        {
            RetireReader(existing!);
            if (IsV2) ForgetSession(id);
            if (request.Method == AcpMethods.Agent.SessionClose) return new JsonObject();
            return await AgentRequestAsync(request, ct);
        }

        async Task<JsonNode?> OpenAsync()
        {
            // The isolated native history reader requires resume. A staged
            // _session/read has no corresponding open in the native window.
            var nativeHistory = request.Method == AcpMethods.Agent.SessionLoad && RequestsNativeHistory(parameters);
            // The upstream can accept a native open before finishing the cancelled read.
            // The two replays share the same session ID, so wait for the wire boundary.
            if (readStreams.TryGetValue(id, out var priorRead))
            {
                try { await priorRead.Settled.Task.WaitAsync(ReadTimeout, time, ct); }
                catch (TimeoutException)
                {
                    throw new JsonRpcException(JsonRpcException.InternalError,
                        "The cancelled upstream history read did not finish before opening the session timed out.");
                }
            }
            try
            {
                var opened = await AgentRequestAsync(request, ct);
                if (existing is not null) RetireReader(existing);
                return opened;
            }
            catch (JsonRpcException e) when (!nativeHistory)
            {
                var holder = UpstreamWriterRefusal.Holder(name, e);
                var cwd = UpdateMetadata.Text(parameters["cwd"]);
                // A missing directory alone does not prevent every harness from resuming.
                // Only accept the adapter's specific { cwd } refusal, never arbitrary invalid params.
                if (holder is null && !(name is "claude-acp" or "codex-acp" &&
                    e.Code == JsonRpcException.InvalidParams && e.ErrorData is JsonObject { Count: 1 } data &&
                    cwd is not null && UpdateMetadata.Text(data["cwd"]) == cwd &&
                    Path.IsPathFullyQualified(cwd) && !Directory.Exists(cwd))) throw;
                var reader = new ReadOnlyOpen(id, cwd)
                {
                    WaitingForCwd = holder is null,
                    SeenHolder = writerHeld?.Invoke(id) == true,
                };
                var batch = await ReadAsync(reader, cursor: null, ct);
                if (IsV2) openSessions.TryAdd(id, 0);
                await PublishReadAsync(reader, batch);
                readers[id] = reader;

                request.AfterResult(() =>
                {
                    _ = FollowAsync(reader);
                    return Task.CompletedTask;
                });
                var meta = new JsonObject
                {
                    [GorynychProtocol.MetaInteractivity] = GorynychProtocol.InteractivityReadOnly,
                    [GorynychProtocol.MetaInteractivityReason] = holder is null
                        ? $"The working directory is unavailable: {cwd}. Restore it before prompting here."
                        : $"This session is open in {holder}. Close it there before prompting here.",
                };
                if (holder is not null) meta[GorynychProtocol.MetaOpenElsewhere] = holder;
                return new JsonObject { ["_meta"] = meta };
            }
        }
    }

    void RetireReader(ReadOnlyOpen reader) =>
        readers.TryRemove(new KeyValuePair<string, ReadOnlyOpen>(reader.Id, reader));

    async Task<JsonObject> CatchUpReaderAsync(ReadOnlyOpen reader, JsonObject parameters, CancellationToken ct)
    {
        if (readers.GetValueOrDefault(reader.Id) != reader) return new JsonObject();
        if (reader.WaitingForCwd && !Directory.Exists(reader.Cwd))
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The working directory is still unavailable.");
        if (writerHeld?.Invoke(reader.Id) != false)
            throw new JsonRpcException(JsonRpcException.InvalidRequest, "The upstream history writer has not been confirmed free.");
        var replayFrom = parameters["_meta"]?[GorynychProtocol.MetaReplayFrom] as JsonObject;
        var cursor = !reader.ReplayAtNextOpen && reader.ReleaseMark is { } mark &&
            UpdateMetadata.Text(replayFrom?["type"]) == GorynychProtocol.ReplayAfterMark &&
            UpdateMetadata.Text(replayFrom?["mark"]) == mark ? reader.Cursor : null;
        ReadBatch? batch = null;
        if (cursor is not null)
        {
            try { batch = await ReadAsync(reader, cursor, ct); }
            catch (JsonRpcException e) when (InvalidCursor(e)) { }
            // Some peers answer a cursor read with an unmarked full replay.
            if (batch?.Cursor is null)
            {
                reader.ReplayAtNextOpen = true;
                cursor = null;
            }
        }
        if (cursor is null) batch = await ReadAsync(reader, cursor: null, ct);
        await PublishReadAsync(reader, batch!);
        var replay = new JsonObject { ["from"] = cursor is null ? "start" : "mark" };
        reader.ReleaseMark = reader.Cursor is null ? null : Guid.NewGuid().ToString("N");
        if (reader.ReleaseMark is { } next) replay["mark"] = next;
        return new JsonObject { ["_meta"] = new JsonObject { [GorynychProtocol.MetaReplay] = replay } };
    }

    static bool InvalidCursor(JsonRpcException error) => error.Code == JsonRpcException.InvalidParams &&
        error.ErrorData is JsonObject data && UpdateMetadata.Text(data["reason"]) == "invalid_cursor";

    async Task<ReadBatch> ReadAsync(ReadOnlyOpen reader, string? cursor, CancellationToken ct)
    {
        var parameters = new JsonObject
        {
            ["sessionId"] = reader.Id,
            ["replayFrom"] = cursor is not null
                ? new JsonObject { ["type"] = "cursor", ["cursorId"] = cursor }
                : new JsonObject { ["type"] = "start" },
        };
        if (reader.Cwd is { } cwd) parameters["cwd"] = cwd;
        if (statusRead) parameters["filters"] = new JsonObject { ["subagents"] = "status" };
        using var deadline = new CancellationTokenSource(ReadTimeout, time);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token, readingStopped.Token);
        var batch = new ReadBatch(reader.Id, subagents);
        var started = false;
        try
        {
            cancel.Token.ThrowIfCancellationRequested();
            // The peer does not label notifications with a request ID. Wait for the
            // previous read's wire response before accepting another batch for this root.
            while (!readStreams.TryAdd(reader.Id, batch))
                if (readStreams.TryGetValue(reader.Id, out var prior))
                    await prior.Settled.Task.WaitAsync(cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            var pending = await upstream.StartRequestWithResultObserverAsync(SessionReadMethod, parameters,
                onReceipt: null, cancel.Token, onSettled: Complete);
            started = true;
            var result = await pending;
            cancel.Token.ThrowIfCancellationRequested();
            var nextCursor = UpdateMetadata.Text(result?["cursorId"]);
            batch.Cursor = string.IsNullOrEmpty(nextCursor) ? null : nextCursor;
            return batch;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The upstream may already have enqueued more frames when the cancel was sent.
            // Keep consuming them until the wire response settles this read.
            batch.Discard();
            if (deadline.IsCancellationRequested && !ct.IsCancellationRequested && !readingStopped.IsCancellationRequested)
                throw new JsonRpcException(JsonRpcException.InternalError, "Upstream session read timed out.");
            throw;
        }
        finally
        {
            if (!started) Complete();
        }

        void Complete()
        {
            readStreams.TryRemove(new KeyValuePair<string, ReadBatch>(reader.Id, batch));
            batch.Settled.TrySetResult();
        }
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
                await ForwardNotificationAsync(Update, update, batch);
            }
        }
        finally { root?.EndReplay(); }
        reader.Cursor = batch.Cursor;
        reader.ReplayAtNextOpen = reader.Cursor is null && batch.HasHistory;
    }

    async Task FollowAsync(ReadOnlyOpen reader)
    {
        var ct = readingStopped.Token;
        try
        {
            while (true)
            {
                await Task.Delay(ReadPoll, time, ct);
                await reader.Gate.WaitAsync(ct);
                try
                {
                    if (readers.GetValueOrDefault(reader.Id) != reader) return;
                    if (reader.StartPoll() is not { } poll) continue;
                    try
                    {
                        if (await PollReaderAsync(reader, poll.Token)) return;
                    }
                    catch (OperationCanceledException) when (poll.IsCancellationRequested) { }
                    finally { reader.EndPoll(); }
                }
                finally { reader.Gate.Release(); }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    async Task<bool> PollReaderAsync(ReadOnlyOpen reader, CancellationToken ct)
    {
        if (reader.WaitingForCwd && !Directory.Exists(reader.Cwd)) return false;
        var held = writerHeld?.Invoke(reader.Id);
        if (held == true) reader.SeenHolder = true;
        // A refusal can be more authoritative than a probe that never
        // identified the holder. A later absence alone cannot clear it.
        if (held == false && (reader.WaitingForCwd || reader.SeenHolder))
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
            return true;
        }
        if (!reader.ReplayAtNextOpen)
        {
            try
            {
                var batch = await ReadAsync(reader, reader.Cursor, ct);
                if (reader.Cursor is not null && batch.Cursor is null)
                    reader.ReplayAtNextOpen = true;
                else
                    await PublishReadAsync(reader, batch);
            }
            catch (JsonRpcException e)
            {
                if (InvalidCursor(e))
                    reader.ReplayAtNextOpen = true;
                else ServiceLog.Warn($"{name} {reader.Id}: read poll failed: {e.Message}");
            }
        }
        return false;
    }
}
