using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Gorynych.Service.Hosts;

/// Comparison only. A new attachment starts a new sample, never a continuation.
internal readonly record struct NativeHostSample(string Adapter, string Host, Guid Attachment,
    long Sequence, NativeSessionUpdate Observation);

internal sealed class NativeHostShadow
{
    internal const string Key = "gorynych/nativeShadow";
    internal volatile Subscription? Current;

    // No waiting on a slow diagnostic consumer on the projection path. A skipped
    // sample consumes its number. The next delivered sample exposes the gap.
    internal sealed class Receiver(Action<NativeHostSample> observe)
    {
        readonly Queue<NativeHostSample> queue = new();
        bool draining;

        internal void Offer(NativeHostSample sample)
        {
            lock (queue)
            {
                if (queue.Count >= 32) return;
                queue.Enqueue(sample);
                if (draining) return;
                draining = true;
            }
            _ = Task.Run(Drain);
        }

        void Drain()
        {
            while (true)
            {
                NativeHostSample sample;
                lock (queue)
                {
                    if (!queue.TryDequeue(out sample)) { draining = false; return; }
                }
                try { observe(sample); }
                catch (Exception e) { ServiceLog.Warn($"Native comparison failed: {e.GetType().Name}"); }
            }
        }
    }

    internal sealed class Subscription
    {
        internal Guid Attachment { get; } = Guid.NewGuid();
        readonly Channel<JsonObject> queue = Channel.CreateBounded<JsonObject>(32);
        readonly object gate = new();
        long sequence;

        internal void Publish(NativeSessionUpdate observation)
        {
            lock (gate)
            {
                queue.Writer.TryWrite(new JsonObject
                {
                    ["attachment"] = Attachment.ToString("D"), ["sequence"] = ++sequence,
                    ["sessionId"] = observation.SessionId, ["owner"] = observation.OwnerSessionId,
                    ["history"] = observation.History, ["interval"] = observation.ForegroundInterval?.ToString("D"),
                    ["update"] = observation.Update,
                });
            }
        }

        internal async Task DrainAsync(Func<JsonObject, Task<bool>> send, CancellationToken ct)
        {
            try
            {
                await foreach (var sample in queue.Reader.ReadAllAsync(ct))
                    if (ct.IsCancellationRequested || !await send(sample)) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    internal static NativeHostSample? Decode(string adapter, string host, JsonObject sample)
    {
        if (!Guid.TryParseExact(UpdateMetadata.Text(sample["attachment"]), "D", out var attachment) ||
            sample["sequence"] is not JsonValue seq || !seq.TryGetValue<long>(out var number) || number < 1 ||
            UpdateMetadata.Text(sample["sessionId"]) is not { Length: > 0 } id ||
            sample["history"] is not JsonValue flag || !flag.TryGetValue<bool>(out var history) ||
            sample["update"] is not JsonObject row) return null;
        var owner = UpdateMetadata.Text(sample["owner"]);
        if (sample["owner"] is not null && string.IsNullOrEmpty(owner)) return null;
        Guid? interval = null;
        if (sample["interval"] is not null)
        {
            if (!Guid.TryParseExact(UpdateMetadata.Text(sample["interval"]), "D", out var parsed)) return null;
            interval = parsed;
        }
        return new(adapter, host, attachment, number, new(id, owner, row.DeepClone().AsObject())
        {
            History = history, ForegroundInterval = interval,
        });
    }
}
