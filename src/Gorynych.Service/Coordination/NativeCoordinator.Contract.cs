using System.Text.Json.Nodes;
using Gorynych.Acp;

namespace Gorynych.Service;

// Session Runtime owns every connection, generation and write. Coordination
// may borrow an existing writable opening. It never acquires a reader.
internal readonly record struct NativePeerAddress(string Agent, string Root);

// Null allows both supported adapters. An explicit set is exact and
// excludes creation (the ID returned by session/new cannot be preselected).
internal sealed record NativeCoordinatorOptions(
    string ServiceExecutable, string DataDirectory, IReadOnlyCollection<NativePeerAddress>? Allowed = null)
{
    internal TimeProvider Time { get; init; } = TimeProvider.System;
}

// A returning host may have a user and no valid MCP server. Keep this
// observer separate from permission to publish an opening or send input.
internal interface INativeUserObserver
{
    void UserCancelled(NativePeerAddress key);
    void UserInputAccepted(NativePeerAddress key);
}

internal interface INativeCoordinator : INativeUserObserver, IAsyncDisposable
{
    // One offer per actual upstream new/resume of a user root. Null means
    // proceed without peers. Shared readers reuse the existing opening.
    INativePeerOpening? Offer(string agent, string? expectedRoot);
    NativeCoordinatorStatus Status();
}

internal readonly record struct NativeCoordinatorStatus(
    int Openings, int Pending, int InFlight, int Uncertain, int Held)
{
    internal int Rejected { get; init; }
}

internal interface INativePeerOpening : IDisposable
{
    // Only the intended upstream adapter receives this descriptor.
    McpServerStdio Server { get; }

    // Borrow the ordered root update object, excluding all child addresses.
    // Include state after the root marker, even before Publish. Mark history
    // explicitly, including any repeated replay on the same connection.
    void Observe(JsonObject update, bool replay);

    // Another reader has successfully joined the same published opening.
    void ReaderAvailable();

    // Explicit user stop. Idle alone must not release a hold.
    void Cancel();

    // Once, after successful publication to the creator/reader and only for
    // a verified writable root. Failure disables peers for this opening.
    // Dispose on failure, unload, close, loss of authority or route change.
    bool Publish(string root, string cwd, string? title, bool supportsSteer, NativePeerSubmit submit);
}

// Bound to this specific opening. Check route ownership, generation, input
// coverage and turn again at the actual writer. Invoke TryCommit there once,
// before the first byte. A false result forbids the write. Never fall back
// from Steer to a prompt. Return only the adapter's accepted message ID.
// Cancelling this wait must never cancel the user's turn or cause a retry.
internal delegate Task<string?> NativePeerSubmit(NativePeerInput input, CancellationToken ct);
internal sealed record NativePeerInput(string Text, bool Steer, Func<bool> TryCommit)
{
    internal NativePeerAddress Sender { get; init; }

    // Before consulting a sender's permissions, match the actual opening
    // selected for this attempt. A raw session ID cannot identify a workspace.
    internal Func<INativePeerOpening, bool> IsSender { get; init; } = static _ => false;

    // Only an explicit refusal before TryCommit. A lost opening or a cancelled
    // wait is not a refusal. A late refusal cannot retract a committed attempt.
    internal Action? Reject { get; init; }
}
