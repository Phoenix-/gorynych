using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;

namespace Gorynych.Service;

internal sealed class SessionOpenTiming(JsonRpcRequest request, bool v2, Action<string>? observer)
{
    internal enum Phase { Queue, HostStart, UpstreamOpen, CatchUp, Journal }
    readonly long[] ticks = [Stopwatch.GetTimestamp() - request.ReceivedAt, 0, 0, 0, 0];
    long responseStart;
    long replayBytes;
    int replayUpdates;
    int pageUpdates;
    bool upstreamOpened;
    bool first;
    bool live;

    public string? Agent { get; set; }
    bool import;
    public bool JournalFallback { get; set; }
    public string? FirstHistory { get; set; }
    TaskCompletionSource<bool>? responseWritten;
    internal Task<bool> WaitForResponseAsync() =>
        (responseWritten ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    public Action<int> CountFrame => countFrame ??= RecordFrame;
    Action<int>? countFrame;

    public void Identify(SessionFeed feed, string agent)
    {
        Agent ??= agent;
        if (request.Method != GorynychProtocol.MethodRead) first = feed.MarkClientOpen();
    }

    public void BeginImport(SessionFeed feed)
    {
        import = true;
        first = feed.MarkClientOpen();
    }

    public void ObserveLive(bool value) => live = value;
    public void PageReady(int count)
    {
        pageUpdates = count;
        responseStart = Stopwatch.GetTimestamp();
    }

    void RecordFrame(int bytes)
    {
        Interlocked.Increment(ref replayUpdates);
        Interlocked.Add(ref replayBytes, bytes);
    }

    public Scope Measure(Phase phase)
    {
        if (phase == Phase.UpstreamOpen) upstreamOpened = true;
        return new Scope(this, phase);
    }

    public readonly struct Scope(SessionOpenTiming timing, Phase phase) : IDisposable
    {
        readonly long start = Stopwatch.GetTimestamp();
        public void Dispose() => timing.ticks[(int)phase] += Stopwatch.GetTimestamp() - start;
    }

    public void Complete(Exception? error, int responseBytes)
    {
        responseWritten?.TrySetResult(error is null);
        if (request.Method == GorynychProtocol.MethodRead && !import) return;
        var now = Stopwatch.GetTimestamp();
        if (responseStart != 0)
        {
            ticks[(int)Phase.Journal] += now - responseStart;
            if (responseBytes > 0) { replayUpdates = pageUpdates; replayBytes = responseBytes; }
        }

        static double Seconds(long elapsed) => (double)elapsed / Stopwatch.Frequency;
        double Elapsed(Phase phase) => Seconds(ticks[(int)phase]);
        var outcome = error switch
        {
            OperationCanceledException or JsonRpcException { Code: JsonRpcException.RequestCancelled } => "open cancelled",
            not null => "open failed",
            _ when JournalFallback => "opened from journal after adapter error",
            _ => "opened",
        };
        var detail = error is null ? "" : error is JsonRpcException rpc ? $"; error {rpc.Code}" : $"; {error.GetType().Name}";
        var session = ServiceLog.Field(UpdateMetadata.Text((request.Params as JsonObject)?["sessionId"]));
        var adapter = ServiceLog.Field(Agent);
        var method = v2 ? request.Method + " v2" : request.Method;
        var route = FirstHistory ?? (upstreamOpened ? "upstream open attempted" : live ? "already live" : "no upstream open");
        var firstOpen = first ? "; first open since service start" : "";
        var total = now - request.ReceivedAt;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{adapter} {session}: {outcome} in {Seconds(total):F3} s ({method}; " +
            $"queue {Elapsed(Phase.Queue):F3}, host start {Elapsed(Phase.HostStart):F3}, upstream open {Elapsed(Phase.UpstreamOpen):F3}, " +
            $"catch-up {Elapsed(Phase.CatchUp):F3}, journal to client {Elapsed(Phase.Journal):F3}, other {Seconds(Math.Max(0, total - ticks.Sum())):F3}; " +
            $"{replayUpdates} updates, {replayBytes} bytes; {route}{firstOpen}{detail})");
        ServiceLog.Info(line);
        observer?.Invoke(line);
    }
}
