namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // One session/new on a dedicated host. The token belongs to the actual
    // conductor connection, which can disappear while adapter I/O is queued.
    // Nothing here survives that connection or contains an idempotency key.
    sealed class KeyOpening(CancellationToken lost, long start)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly CancellationToken Lost = lost;
        internal readonly long Start = start;
        internal bool Creating, Active, Revoked;
        internal string? Root;
        internal (Cursor After, Guid Id)? Permit;
        internal bool Valid => !Revoked && !Lost.IsCancellationRequested;
    }

    KeyOpening? keys; // under gate

    internal Guid? ReserveNewKeys(CancellationToken lost, long start)
    {
        lock (gate)
        {
            if (Volatile.Read(ref claimed) != 1 || keys is not null || !lost.CanBeCanceled ||
                lost.IsCancellationRequested || start != position) return null;
            keys = new(lost, start);
            return keys.Id;
        }
    }

    internal bool BeginKeyCreation(Guid opening, Guid source, long start)
    {
        lock (gate)
        {
            if (source != connection || keys is not { Valid: true, Creating: false } scope ||
                scope.Id != opening || scope.Start != start) return false;
            scope.Creating = true;
            return true;
        }
    }

    internal bool BindNewKeys(Guid opening, string root)
    {
        lock (gate)
        {
            if (keys is not { Valid: true, Creating: true, Root: null } scope ||
                scope.Id != opening || !Covers(new(connection, root, scope.Start))) return false;
            scope.Root = root;
            return true;
        }
    }

    internal bool ActivateNewKeys(CancellationToken lost, Guid opening, string root)
    {
        lock (gate)
        {
            if (keys is not { Valid: true, Active: false } scope || scope.Lost != lost ||
                scope.Id != opening || scope.Root != root) return false;
            scope.Active = true;
            return true;
        }
    }

    // One outstanding permission suffices. ForwardGate orders the check and
    // subsequent write, and AdapterHost reads that pair in order. A cancelled
    // check leaves no queue entry that could authorize a later submission.
    internal Guid? AllowKeyWrite(CancellationToken lost, Guid opening, Cursor after)
    {
        lock (gate)
        {
            if (keys is not { Valid: true, Active: true } scope || scope.Lost != lost || scope.Id != opening ||
                scope.Root != after.Root || after.Position < scope.Start || !CoversInput(after)) return null;
            var id = Guid.NewGuid();
            scope.Permit = (after, id);
            return id;
        }
    }

    internal bool TakeKeyWrite(CancellationToken lost, Guid permit, Cursor after)
    {
        lock (gate)
        {
            if (keys is not { Valid: true, Active: true, Permit: { } pending } scope || scope.Lost != lost ||
                pending.Id != permit || pending.After != after) return false;
            scope.Permit = null;
            return CoversInput(after);
        }
    }

    internal void RevokeNewKeys(CancellationToken lost, Guid opening)
    {
        lock (gate)
            if (keys is { } scope && scope.Lost == lost && scope.Id == opening)
                scope.Revoked = true;
    }

    // Retain classification even after revocation. A delayed request
    // cannot fall through to the ordinary prompt path.
    internal bool IsKeyRoot(string root)
    {
        lock (gate) return keys?.Root == root;
    }

    internal bool CanWriteKey(Cursor after)
    {
        lock (gate) return keys is { Valid: true, Active: true } scope && scope.Root == after.Root &&
            after.Position >= scope.Start && CoversInput(after);
    }
}
