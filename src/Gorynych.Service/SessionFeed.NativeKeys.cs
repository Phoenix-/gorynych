using System.Text;

namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // The host route lock precedes clientsGate. Capture this particular
    // opening, even if the same client and host RPC are later reused.
    internal NativeStream? BeginNativeKey(ClientConnection client, NativeReader sender, Guid opening)
    {
        lock (clientsGate)
        {
            if (native is not { Created: true } stream || ActiveNativeReader(client) != sender ||
                !stream.GuardsInput || stream.KeyOpening != opening || stream.AwaitingCreator ||
                stream.Restriction is not null) return null;
            return (stream.KeyWrites ??= new()).TryStart() ? stream : null;
        }
    }

    internal bool CurrentNativeKey(NativeStream stream)
    {
        lock (clientsGate) return stream.CurrentUnderGate && stream.KeyOpening is not null;
    }

    internal void EndNativeKey(NativeStream stream, string? id)
    {
        lock (clientsGate)
        {
            // Once admitted, a missing answer cannot establish that the
            // adapter did nothing. Do not unload this opening on old idle.
            if (id is null) stream.UncertainInput = true;
            if (stream.CurrentUnderGate && !stream.KeyWrites!.Finish(id))
                stream.StopUnderGate(failed: true);
            else stream.SignalUnderGate();
        }
    }

    // Only the close fence uses these public IDs. There is no key lookup
    // here. All calls, even identical concurrent ones, go to the adapter.
    internal sealed class NativeKeyWrites
    {
        int pending;
        long bytes;
        readonly HashSet<string> accepted = new(StringComparer.Ordinal);

        // A broken peer may acknowledge inputs forever without emitting a
        // single row. Bound even that case by the shared transcript budget.
        internal bool TryStart()
        {
            if (pending + accepted.Count >= NativeIngress.FollowMaxRows) return false;
            pending++;
            return true;
        }

        internal bool Finish(string? id)
        {
            pending--;
            if (id is null || !accepted.Add(id)) return true;
            bytes += Encoding.UTF8.GetByteCount(id);
            return bytes <= NativeIngress.FollowMaxBytes;
        }

        internal bool CanClose(string root, List<NativeTranscript.Frame> frames)
        {
            if (pending != 0) return false;
            // An ACK can precede both running and the user echo. A retained
            // retry can refer to an earlier turn with no further updates.
            bool ended = false;
            for (int i = frames.Count - 1; i >= 0 && accepted.Count != 0; --i)
            {
                var row = frames[i];
                if (row.Session != root) continue;
                if (row.Kind == "state_update" && UpdateMetadata.Text(row.Value["state"]) == "idle" &&
                    row.Value["stopReason"] is not null) ended = true;
                if (ended && row.Kind is ("user_message" or "user_message_chunk") &&
                    UpdateMetadata.Text(row.Value["messageId"]) is { } id && accepted.Remove(id))
                    bytes -= Encoding.UTF8.GetByteCount(id);
            }
            return accepted.Count == 0;
        }
    }
}
