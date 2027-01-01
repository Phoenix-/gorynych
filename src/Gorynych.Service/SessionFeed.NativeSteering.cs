using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    internal Guid? NativeSteerInterval(ClientConnection client, NativeReader reader)
    {
        lock (clientsGate)
        {
            if (native is not { GuardsInput: true, InputRetired: false } stream || Relaying || NativeViewOnly ||
                ActiveNativeReader(client) != reader) throw Conductor.NativeHistoryUnavailable();
            if (stream.Idle && !stream.UncertainInput) return null;
            return stream.SteerInterval ?? throw AcpSteering.Refused("turnNotSteerable", "No steerable foreground turn.");
        }
    }

    // Only armed while the request is in flight, under clientsGate. The ACK
    // and echo can arrive in either order. Observe validated batches before
    // releasing any frames, without retaining their text or a history cursor.
    internal sealed class NativeSteer(NativeStream stream, string expected)
    {
        internal readonly NativeStream Owner = stream;
        readonly Dictionary<string, int> offsets = new(StringComparer.Ordinal);
        bool closed;

        internal void Observe(NativeTranscript.Frame row, List<NativeTranscript.Frame> earlier)
        {
            if (closed) return;
            if (row.Kind == "state_update" && UpdateMetadata.Text(row.Value["state"]) is not ("running" or "requires_action"))
            {
                closed = true;
                return;
            }
            if (row.Kind is not ("user_message" or "user_message_chunk")) return;
            var id = (string)row.Value["messageId"]!;
            var seen = offsets.TryGetValue(id, out var offset);
            if (!seen)
            {
                // Refuse ambiguous bursts instead of collecting unbounded
                // candidate IDs while an adapter withholds its response.
                if (offsets.Count >= 32)
                {
                    offsets.Clear();
                    closed = true;
                    return;
                }
                if (earlier.Any(old => old.Session == row.Session && old.Kind is ("user_message" or "user_message_chunk")
                    && UpdateMetadata.Text(old.Value["messageId"]) == id)) offset = -1;
            }
            offsets[id] = offset < 0 ? -1 : Match(row, seen, offset);
        }

        int Match(NativeTranscript.Frame row, bool seen, int offset)
        {
            var block = row.Value["content"];
            if (row.Kind == "user_message")
            {
                if (seen) return -1;
                if (block is null or JsonArray { Count: 0 }) return 0;
                if (block is not JsonArray { Count: 1 } full) return -1;
                block = full[0];
            }
            return block is JsonObject text && UpdateMetadata.Text(text["type"]) == "text" &&
                UpdateMetadata.Text(text["text"]) is { Length: > 0 } part &&
                expected.AsSpan(offset).StartsWith(part, StringComparison.Ordinal) ? offset + part.Length : -1;
        }

        internal bool? Confirmed(string id) =>
            offsets.TryGetValue(id, out var count) && count == expected.Length ? true :
            closed || count < 0 ? false : null;

        internal void Consumed(string id)
        {
            if (offsets.ContainsKey(id)) offsets[id] = -1;
        }
    }

    internal NativeSteer? BeginNativeSteer(ClientConnection client, NativeReader reader, Guid interval, string text)
    {
        lock (clientsGate)
        {
            if (native is not { GuardsInput: true, InputRetired: false } stream || Relaying || NativeViewOnly ||
                ActiveNativeReader(client) != reader || stream.SteerInterval != interval) return null;
            var attempt = new NativeSteer(stream, text);
            stream.SteeringInputs.Add(attempt);
            return attempt;
        }
    }

    internal void EndNativeSteer(NativeSteer attempt)
    {
        lock (clientsGate) attempt.Owner.SteeringInputs.Remove(attempt);
    }

    internal async Task<bool> SawNativeSteerAsync(ClientConnection client, NativeReader reader,
        NativeSteer attempt, string id, CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (clientsGate)
            {
                if (native is not { } stream || ActiveNativeReader(client) != reader) return false;
                // A partial page can contain an apparent last chunk. Wait
                // for the pull's final page before confirming its contents.
                if (stream.GuardsInput && attempt.Confirmed(id) is { } inserted)
                {
                    if (inserted)
                        foreach (var other in stream.SteeringInputs) other.Consumed(id);
                    return inserted;
                }
                changed = stream.Changed.Task;
            }
            await changed.WaitAsync(ct);
        }
    }
}
