namespace Gorynych.Service;

internal sealed partial class SessionFeed
{
    // The host route lock precedes clientsGate. Capture this particular
    // opening, even if the same client and host RPC are later reused.
    internal NativeStream? BeginNativeKey(ClientConnection client, NativeReader sender, NativeIngress owner)
    {
        lock (clientsGate)
        {
            if (native is not { Created: true } stream || ActiveNativeReader(client) != sender ||
                !owner.CoversNewKey(stream.LastReadUnderGate)) return null;
            (stream.KeyWrites ??= new()).Pending++;
            return stream;
        }
    }

    internal bool CurrentNativeKey(NativeStream stream)
    {
        lock (clientsGate) return stream.CurrentUnderGate;
    }

    internal void EndNativeKey(NativeStream stream, string? id)
    {
        lock (clientsGate)
        {
            var writes = stream.KeyWrites!;
            writes.Pending--;
            if (id is not null) writes.Accepted.Add(id);
            stream.SignalUnderGate();
        }
    }

    // Only the close fence uses these public IDs. There is no key lookup
    // here. All calls, even identical concurrent ones, go to the adapter.
    internal sealed class NativeKeyWrites
    {
        internal int Pending;
        internal readonly HashSet<string> Accepted = new(StringComparer.Ordinal);

        internal bool CanClose(string root, List<NativeTranscript.Frame> frames)
        {
            if (Pending != 0) return false;
            // An ACK can precede both running and the user echo. A retained
            // retry can refer to an earlier turn with no further updates.
            bool ended = false;
            for (int i = frames.Count - 1; i >= 0 && Accepted.Count != 0; --i)
            {
                var row = frames[i];
                if (row.Session != root) continue;
                if (row.Kind == "state_update" && UpdateMetadata.Text(row.Value["state"]) == "idle" &&
                    row.Value["stopReason"] is not null) ended = true;
                if (ended && row.Kind is "user_message" or "user_message_chunk" &&
                    UpdateMetadata.Text(row.Value["messageId"]) is { } id)
                    Accepted.Remove(id);
            }
            return Accepted.Count == 0;
        }
    }
}
