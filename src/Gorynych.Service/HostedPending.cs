namespace Gorynych.Service;

// Experiment only. The caller authenticates the actor and authorizes the chat
// incarnation. Reading a snapshot has no dependency on a host, journal or client
// cursor and cannot dispatch work. Never serialize the confirmation handle.
internal sealed record HostedPending(IReadOnlyList<HostedPending.Item> Ordered, long? SteeringSlot)
{
    internal sealed record Item(long Revision, string Id, InputKind Kind, string Envelope,
        InputState State, Dismissal? Confirmation);

    // Keep the original attempt across a confirmation dialog. PromptRequired
    // can release a claim and a later attempt can reuse the very same revision.
    internal sealed class Dismissal(InputChat chat, long revision, string attempt)
    {
        // Called only for an explicitly confirmed dismissal. A successful retry
        // also returns true. Refresh the snapshot instead of appending an event.
        internal bool Confirm(SqliteInputQueue queue, InputChat current, string actor) =>
            chat == current && queue.Dismiss(current, actor, revision, attempt);
    }

    internal static HostedPending Restore(SqliteInputQueue queue, InputChat chat, string actor)
    {
        var rows = queue.Read(chat, out var latestSteering);
        var ordered = new Item[rows.Length];
        long? slot = null;
        for (var i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.Kind == InputKind.Steering && row.Revision == latestSteering)
                slot = row.Revision;
            var confirmation = row.Actor == actor && row.Kind == InputKind.Steering &&
                row.State is InputState.Claimed or InputState.Handed && row.Claim is { } claim
                ? new Dismissal(chat, row.Revision, claim.Attempt) : null;
            ordered[i] = new(row.Revision, row.Id, row.Kind, row.Envelope, row.State, confirmation);
        }
        // The 1.0 singleton is independent of the shared list. Never promote
        // another entry when the last set was removed or its history is unknown.
        return new(ordered, slot);
    }
}
