using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gorynych.Acp.JsonRpc;

/// <summary>An incoming JSON-RPC request.</summary>
public sealed record JsonRpcRequest(JsonNode Id, string Method, JsonNode? Params)
{
    /// <summary>
    /// The position of this message among everything received on the connection, so a
    /// handler can tell whether a notification (such as <c>session/cancel</c>) came after it.
    /// </summary>
    public long Sequence { get; init; }

    public long ReceivedAt { get; } = Stopwatch.GetTimestamp();

    /// <summary>Observes the completed reply, including failures and the number of bytes flushed.</summary>
    public Action<Exception?, int>? ResponseCompleted { get; set; }

    /// <summary>
    /// Track which messages on this connection could follow this result.
    /// The peer can read the complete line before FlushAsync returns. The
    /// position alone never proves a successful write. Use AfterResult for that.
    /// </summary>
    public ResultOrder ObserveResultOrder() => Order ??= new();
    internal ResultOrder? Order { get; private set; }

    public sealed class ResultOrder
    {
        internal long BeforeDelimiter;

        public bool MayPrecede(long sequence)
        {
            var before = Volatile.Read(ref BeforeDelimiter);
            return before > 0 && sequence > before;
        }
    }

    readonly List<Func<Task>> afterResult = [];

    /// <summary>
    /// Runs <paramref name="action"/> once the request's result has been written to the peer, so
    /// what it sends reaches the peer after the result: an ACP client knows a new session only
    /// from the <c>session/new</c> result, and drops its updates before it. Actions run in the
    /// order they were added; none runs when the request fails or its result cannot be written.
    /// </summary>
    public void AfterResult(Func<Task> action)
    {
        lock (afterResult) afterResult.Add(action);
    }

    internal Func<Task>[] TakeAfterResult()
    {
        lock (afterResult)
        {
            var actions = afterResult.ToArray();
            afterResult.Clear();
            return actions;
        }
    }
}

/// <summary>A JSON-RPC error, thrown by a request handler or received as a response.</summary>
public sealed class JsonRpcException(int code, string message, JsonNode? data = null) : Exception(message)
{
    public int Code { get; } = code;
    public JsonNode? ErrorData { get; } = data;

    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int RequestCancelled = -32800;
    public const int AuthRequired = -32000;
    public const int ResourceNotFound = -32002;
}

/// <summary>
/// JSON-RPC 2.0 over a duplex byte stream, one message per line (the ACP stdio framing).
/// Requests from the peer run concurrently; notifications are handled in arrival order,
/// before any later response completes, so a prompt's updates always precede its result.
/// </summary>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    static readonly JsonSerializerOptions WireOptions = AcpJson.TextOptions;
    static readonly byte[] NewLine = [(byte)'\n'];

    readonly Stream input;
    readonly Stream output;
    readonly SemaphoreSlim writeGate = new(1, 1);
    sealed record PendingResponse(TaskCompletionSource<JsonNode?> Completion, Action<JsonNode?>? OnReceipt, Action? OnSettled);
    readonly ConcurrentDictionary<long, PendingResponse> pending = new();
    readonly ConcurrentDictionary<string, CancellationTokenSource> incoming = new();
    readonly CancellationTokenSource lifetime = new();
    // lifetime's token, taken once: a write may still run while DisposeAsync disposes lifetime,
    // whose Token then throws.
    readonly CancellationToken stopping;
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long nextId;
    long received;
    Task? readLoop;

    public JsonRpcConnection(Stream input, Stream output, string name)
    {
        this.input = input;
        this.output = output;
        Name = name;
        stopping = lifetime.Token;
    }

    /// <summary>A label for logs.</summary>
    public string Name { get; }

    /// <summary>Handles requests from the peer. Return the result, or throw <see cref="JsonRpcException"/>.</summary>
    public Func<JsonRpcRequest, CancellationToken, Task<JsonNode?>>? RequestHandler { get; set; }

    /// <summary>
    /// Called on the read loop as each request arrives, before the next message is read and before
    /// <see cref="RequestHandler"/> runs on the thread pool (with the same request object): what must
    /// hold from the moment the peer asked, in the order of the stream. It must not block; what it
    /// throws is logged.
    /// </summary>
    public Action<JsonRpcRequest>? RequestArrived { get; set; }

    /// <summary>
    /// Called once a request's answer (its result or its error) has been written to the peer, or
    /// could not be: the end of what <see cref="RequestArrived"/> began. What it throws is logged.
    /// </summary>
    public Action<JsonRpcRequest>? RequestDone { get; set; }

    /// <summary>Local control fields to discard from the peer's JSON-RPC error data before exposing it to callers.</summary>
    public IReadOnlyList<string>? LocalErrorDataKeys { get; set; }

    /// <summary>Handles notifications from the peer, one at a time in arrival order.</summary>
    public Func<string, JsonNode?, Task>? NotificationHandler { get; set; }

    /// <summary>Receives every line sent ("&gt;") and received ("&lt;"), for logs and fixtures.</summary>
    public Action<string, string>? Trace { get; set; }

    /// <summary>Receives handler failures and malformed input.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// The notification that cancels a request, sent and received with its <c>requestId</c>:
    /// ACP's <c>$/cancel_request</c> by default; MCP calls it <c>notifications/cancelled</c>.
    /// </summary>
    public string CancelNotification { get; init; } = AcpMethods.Protocol.CancelRequest;

    /// <summary>The <see cref="JsonRpcRequest.Sequence"/> position of the notification being handled.</summary>
    public long NotificationSequence { get; private set; }
    string? notificationFrame;
    public int NotificationFrameBytes => notificationFrame is null ? 0 : Encoding.UTF8.GetByteCount(notificationFrame) + 1;

    /// <summary>Completes when the peer closes the stream or the connection is disposed.</summary>
    public Task Completion => closed.Task;

    public bool IsClosed => closed.Task.IsCompleted;

    public void Start() => readLoop ??= Task.Run(ReadLoopAsync);

    public async Task<JsonNode?> SendRequestAsync(string method, JsonNode? @params, CancellationToken ct = default) =>
        await await StartRequestAsync(method, @params, ct);

    /// <summary>
    /// Sends a request and completes once it is written, returning the task of its result.
    /// Lets a caller order the request against later messages without waiting for the answer.
    /// </summary>
    public Task<Task<JsonNode?>> StartRequestAsync(string method, JsonNode? @params, CancellationToken ct = default) =>
        StartRequestWithResultObserverAsync(method, @params, null, ct);

    /// <summary>Samples a successful response on the reader before completing its task. The callback must be cheap and nonblocking.</summary>
    public Task<Task<JsonNode?>> StartRequestObservedAsync(string method, JsonNode? @params, Action? onReceipt, CancellationToken ct = default) =>
        StartRequestWithResultObserverAsync(method, @params, onReceipt is null ? null : _ => onReceipt(), ct);

    /// <summary>
    /// Observes a successful result on the reader before it can dispatch later messages.
    /// The optional settlement observer sees success or error, even after local cancellation.
    /// It can delimit a stream of notifications sent before the reply. Callbacks must be cheap and nonblocking.
    /// </summary>
    public async Task<Task<JsonNode?>> StartRequestWithResultObserverAsync(string method, JsonNode? @params,
        Action<JsonNode?>? onReceipt, CancellationToken ct = default, Action? onSettled = null)
    {
        var (id, message, tcs) = PrepareRequest(method, @params, onReceipt, onSettled);
        var registration = ct.Register(() =>
        {
            var waiting = onSettled is null ? pending.TryRemove(id, out _) : pending.ContainsKey(id);
            if (waiting && tcs.TrySetCanceled(ct))
                _ = SendNotificationAsync(CancelNotification, new JsonObject { ["requestId"] = id });
        });
        _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
        try
        {
            await WriteAsync(message);
        }
        catch (Exception e)
        {
            if (pending.TryRemove(id, out _)) tcs.TrySetException(e);
            throw;
        }
        return tcs.Task;
    }

    (long Id, JsonObject Message, TaskCompletionSource<JsonNode?> Result) PrepareRequest(string method,
        JsonNode? parameters, Action<JsonNode?>? onReceipt, Action? onSettled)
    {
        var id = Interlocked.Increment(ref nextId);
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = parameters;
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = new PendingResponse(tcs, onReceipt, onSettled);
        if (IsClosed) { pending.TryRemove(id, out _); throw new IOException($"{Name}: connection closed"); }
        return (id, message, tcs);
    }

    /// <summary>
    /// Forward a request whose outcome belongs to the peer. Check admission under
    /// the write gate. Once committed, relay cancellation after the request and
    /// still await the actual response. Closing the connection ends the wait.
    /// </summary>
    public async Task<JsonNode?> ForwardRequestAsync(string method, JsonNode? parameters,
        Func<bool> commit, CancellationToken ct) =>
        await await StartForwardRequestAsync(method, parameters, commit, ct);

    /// <summary>
    /// Like ForwardRequestAsync, but release the caller's ordering gate after the frame is written.
    /// A relay can distinguish explicit withdrawal from losing the downstream connection.
    /// </summary>
    public async Task<Task<JsonNode?>> StartForwardRequestAsync(string method, JsonNode? parameters,
        Func<bool> commit, CancellationToken ct, Action<JsonNode?>? onReceipt = null, Func<bool>? canWithdraw = null)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ct.ThrowIfCancellationRequested();
        var (id, message, result) = PrepareRequest(method, parameters, onReceipt, null);
        try
        {
            if (!await WriteCoreAsync(message, commit, admission: ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                throw new JsonRpcException(JsonRpcException.InvalidRequest, "Forwarding no longer permitted.");
            }
        }
        catch
        {
            pending.TryRemove(id, out _);
            throw;
        }

        // Register after writing so the withdrawal cannot overtake the request.
        return WaitForOutcomeAsync();

        async Task<JsonNode?> WaitForOutcomeAsync()
        {
            using var registration = ct.Register(() => _ = WithdrawAsync());
            return await result.Task.ConfigureAwait(false);
        }

        async Task WithdrawAsync()
        {
            try
            {
                await SendGuardedNotificationAsync(CancelNotification, new JsonObject { ["requestId"] = id },
                    () => pending.ContainsKey(id) && (canWithdraw?.Invoke() ?? true)).ConfigureAwait(false);
            }
            catch (IOException) { /* Connection loss settles the pending call. */ }
        }
    }

    public Task SendNotificationAsync(string method, JsonNode? @params, Action<int>? countBytes = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params is not null) message["params"] = @params;
        return WriteAsync(message, countBytes);
    }

    /// <summary>Buffers consecutive notifications using the same newline framing as ordinary writes.</summary>
    public sealed class NotificationBatch(JsonRpcConnection connection, Action<int>? countBytes = null, bool autoFlush = true)
    {
        const int ChunkBytes = 64 * 1024;
        readonly ArrayBufferWriter<byte> bytes = new();
        readonly List<int> frameLengths = [];

        public bool IsEmpty => bytes.WrittenCount == 0;
        public bool IsFull => bytes.WrittenCount >= ChunkBytes;

        public Task AddAsync(string method, JsonNode? parameters)
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            var start = bytes.WrittenCount;
            using (var writer = new Utf8JsonWriter(bytes, new JsonWriterOptions { Encoder = WireOptions.Encoder }))
                message.WriteTo(writer, WireOptions);
            bytes.Write(NewLine);
            frameLengths.Add(bytes.WrittenCount - start);
            return autoFlush && IsFull ? FlushAsync() : Task.CompletedTask;
        }

        public async Task FlushAsync(CancellationToken deadline = default)
        {
            if (bytes.WrittenCount == 0) return;
            await connection.WriteFramesAsync(bytes.WrittenMemory, appendNewLine: false, commit: null,
                admission: deadline, deadline: deadline).ConfigureAwait(false);
            var offset = 0;
            foreach (var length in frameLengths)
            {
                countBytes?.Invoke(length);
                if (connection.Trace is { } trace)
                    trace(">", Encoding.UTF8.GetString(bytes.WrittenSpan.Slice(offset, length - NewLine.Length)));
                offset += length;
            }
            bytes.Clear();
            frameLengths.Clear();
        }
    }

    /// <summary>
    /// Commits a notification under the ordinary write gate. The synchronous guard is called
    /// after the closed check, immediately before the frame is written. It must not block.
    /// False suppresses the entire frame; true is the ordered publication point.
    /// </summary>
    public Task<bool> SendGuardedNotificationAsync(string method, JsonNode? @params, Func<bool> commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params is not null) message["params"] = @params;
        return WriteCoreAsync(message, commit);
    }

    /// <summary>
    /// Writes one message. On a connection that is closed, or closes meanwhile, it fails with an
    /// <see cref="IOException"/>, never anything else: callers take that as "the peer is gone" (the
    /// service then asks another client), so a write that races <see cref="DisposeAsync"/> must not
    /// surface as a cancellation or a disposed object.
    /// </summary>
    async Task WriteAsync(JsonObject message, Action<int>? countBytes = null) =>
        await WriteCoreAsync(message, null, countBytes).ConfigureAwait(false);

    async Task<bool> WriteCoreAsync(JsonObject message, Func<bool>? commit, Action<int>? countBytes = null,
        CancellationToken admission = default, JsonRpcRequest.ResultOrder? order = null)
    {
        var text = message.ToJsonString(WireOptions);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (!await WriteFramesAsync(bytes, appendNewLine: true, commit, admission, order: order).ConfigureAwait(false)) return false;
        countBytes?.Invoke(bytes.Length + NewLine.Length);
        Trace?.Invoke(">", text);
        return true;
    }

    async Task<bool> WriteFramesAsync(ReadOnlyMemory<byte> bytes, bool appendNewLine, Func<bool>? commit,
        CancellationToken admission, CancellationToken deadline = default, JsonRpcRequest.ResultOrder? order = null)
    {
        // A forwarded request can be withdrawn while queued. Only a transport
        // deadline may interrupt a frame once the write has begun.
        using var waiting = admission.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(stopping, admission) : null;
        try
        {
            await writeGate.WaitAsync(waiting?.Token ?? stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsClosed || stopping.IsCancellationRequested)
        {
            throw new IOException($"{Name}: connection closed");
        }
        try
        {
            if (IsClosed) throw new IOException($"{Name}: connection closed");
            // Expiry before we hand bytes to the stream has no effect on other writers.
            admission.ThrowIfCancellationRequested();
            try
            {
                if (commit is not null && !commit()) return false;
                await WriteOutputAsync(bytes, appendNewLine, order).WaitAsync(deadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !IsClosed)
            {
                // A frame may be incomplete. Close before giving the gate to another writer.
                _ = DisposeAsync().AsTask();
                throw;
            }
            catch (OperationCanceledException)
            {
                throw new IOException($"{Name}: connection closed");
            }
            catch (Exception e) when (e is not IOException)
            {
                throw new IOException($"{Name}: write failed", e);
            }
        }
        finally
        {
            writeGate.Release();
        }
        return true;
    }

    async Task WriteOutputAsync(ReadOnlyMemory<byte> bytes, bool appendNewLine, JsonRpcRequest.ResultOrder? order)
    {
        await output.WriteAsync(bytes, stopping).ConfigureAwait(false);
        if (appendNewLine)
        {
            if (order is not null) Volatile.Write(ref order.BeforeDelimiter, Volatile.Read(ref received));
            await output.WriteAsync(NewLine, stopping).ConfigureAwait(false);
        }
        await output.FlushAsync(stopping).ConfigureAwait(false);
    }

    async Task ReadLoopAsync()
    {
        try
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 1 << 16, leaveOpen: true);
            while (!stopping.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(stopping).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                Trace?.Invoke("<", line);
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { Log?.Invoke($"{Name}: unparsable line: {Truncate(line)}"); continue; }
                if (message is null) { Log?.Invoke($"{Name}: not a JSON-RPC object: {Truncate(line)}"); continue; }
                await DispatchAsync(message, line).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log?.Invoke($"{Name}: read loop failed: {e.Message}"); }
        finally
        {
            Close();
        }
    }

    async Task DispatchAsync(JsonObject message, string line)
    {
        var method = message["method"] is JsonValue m && m.TryGetValue<string>(out var s) ? s : null;
        var id = message["id"];
        var sequence = Interlocked.Increment(ref received);
        if (method is null)
        {
            CompleteResponse(id, message);
            return;
        }
        var @params = message["params"];
        @params?.Parent?.AsObject().Remove("params");
        if (id is null)
        {
            if (method == CancelNotification)
            {
                var key = @params?["requestId"]?.ToJsonString();
                if (key is not null && incoming.TryGetValue(key, out var cts))
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }
            if (NotificationHandler is null) return;
            NotificationSequence = sequence;
            notificationFrame = line;
            try { await NotificationHandler(method, @params).ConfigureAwait(false); }
            catch (Exception e) { Log?.Invoke($"{Name}: notification {method} failed: {e}"); }
            finally { notificationFrame = null; }
            return;
        }
        id = id.DeepClone();
        var request = new JsonRpcRequest(id, method, @params) { Sequence = sequence };
        // Registered here, before the next message is read, so a cancel right behind the request finds it.
        var requestKey = id.ToJsonString();
        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        incoming[requestKey] = requestCts;
        if (RequestArrived is { } arrived)
            try { arrived(request); }
            catch (Exception e) { Log?.Invoke($"{Name}: request {method} on arrival: {e}"); }
        _ = Task.Run(() => HandleRequestAsync(request, requestKey, requestCts));
    }

    void CompleteResponse(JsonNode? id, JsonObject message)
    {
        long key;
        if (id is JsonValue v && (v.TryGetValue(out key) || (v.TryGetValue<string>(out var str) && long.TryParse(str, out key))))
        {
            if (!pending.TryRemove(key, out var pendingResponse)) return;
            var tcs = pendingResponse.Completion;
            try { pendingResponse.OnSettled?.Invoke(); }
            catch (Exception e) { Log?.Invoke($"{Name}: response settlement observer failed: {e}"); }
            if (message["error"] is JsonObject error)
            {
                var code = error["code"] is JsonValue c && c.TryGetValue<int>(out var ci) ? ci : JsonRpcException.InternalError;
                var text = error["message"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : "error";
                var data = error["data"]?.DeepClone();
                if (data is JsonObject fields && LocalErrorDataKeys is { } reserved)
                    foreach (var field in reserved) fields.Remove(field);
                tcs.TrySetException(new JsonRpcException(code, text, data));
            }
            else
            {
                var result = message["result"];
                message.Remove("result");
                try { pendingResponse.OnReceipt?.Invoke(result); }
                catch (Exception e) { Log?.Invoke($"{Name}: response receipt observer failed: {e}"); }
                tcs.TrySetResult(result);
            }
        }
        else Log?.Invoke($"{Name}: response with unknown id {id?.ToJsonString()}");
    }

    async Task HandleRequestAsync(JsonRpcRequest request, string key, CancellationTokenSource cts)
    {
        using var owned = cts;
        JsonObject response;
        var succeeded = false;
        Exception? failure = null;
        try
        {
            if (RequestHandler is null) throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {request.Method}");
            var result = await RequestHandler(request, cts.Token).ConfigureAwait(false);
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request.Id.DeepClone(), ["result"] = result ?? new JsonObject() };
            succeeded = true;
        }
        catch (Exception e)
        {
            failure = e;
            var (code, text, data) = e switch
            {
                JsonRpcException j => (j.Code, j.Message, j.ErrorData?.DeepClone()),
                OperationCanceledException => (JsonRpcException.RequestCancelled, "Request cancelled", null),
                JsonException j => (JsonRpcException.InvalidParams, j.Message, null),
                _ => (JsonRpcException.InternalError, e.Message, (JsonNode?)null),
            };
            if (e is not JsonRpcException and not OperationCanceledException)
                Log?.Invoke($"{Name}: request {request.Method} failed: {e}");
            var error = new JsonObject { ["code"] = code, ["message"] = text };
            if (data is not null) error["data"] = data;
            response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request.Id.DeepClone(), ["error"] = error };
        }
        finally
        {
            incoming.TryRemove(key, out _);
        }
        var written = true;
        var observer = request.ResponseCompleted;
        int responseBytes = 0;
        try
        {
            await WriteCoreAsync(response, null, observer is null ? null : bytes => responseBytes = bytes,
                order: succeeded ? request.Order : null).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { written = false; failure ??= e; }
        if (observer is not null)
            try { observer(failure, responseBytes); }
            catch (Exception e) { Log?.Invoke($"{Name}: response observer for {request.Method}: {e}"); }
        if (RequestDone is { } done)
            try { done(request); }
            catch (Exception e) { Log?.Invoke($"{Name}: request {request.Method} when done: {e}"); }
        if (!written || !succeeded) return;
        foreach (var action in request.TakeAfterResult())
            try { await action().ConfigureAwait(false); }
            catch (Exception e) { Log?.Invoke($"{Name}: after the result of {request.Method}: {e}"); }
    }

    void Close()
    {
        if (!closed.TrySetResult()) return;
        foreach (var (id, tcs) in pending)
            if (pending.TryRemove(id, out _)) tcs.Completion.TrySetException(new IOException($"{Name}: connection closed"));
        foreach (var (_, cts) in incoming)
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    int disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Close();
        lifetime.Cancel();
        try { output.Dispose(); } catch { }
        try { input.Dispose(); } catch { }
        if (readLoop is not null)
            try { await readLoop.ConfigureAwait(false); } catch { }
        lifetime.Dispose();
    }

    static string Truncate(string s) => s.Length > 300 ? s[..300] + "..." : s;
}
