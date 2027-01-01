using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

// Owns the optional local peer channel. Only the Runtime knows how to send
// user input. An opening lends that ability until the corresponding unload.
internal sealed partial class NativeCoordinator : INativeCoordinator
{
    const string PipePrefix = "gyn-native-peers-";
    internal static bool IsPeerPipe(string? pipe) => pipe is not null &&
        pipe.StartsWith(PipePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(pipe.AsSpan(PipePrefix.Length), "N", out _);

    readonly Lock gate = new();
    readonly Lock admission = new();
    readonly string executable;
    readonly string pipe = PipePrefix + Guid.NewGuid().ToString("N");
    readonly HashSet<NativePeerAddress>? allowed;
    readonly NativeArchiveOverlay? archive;
    readonly NativeRootFlags holds;
    readonly FileStream lease;
    readonly MailboxStore mailbox;
    readonly CancellationTokenSource stop = new();
    readonly Task[] listeners;
    readonly Dictionary<string, Opening> offers = new(StringComparer.Ordinal);
    readonly Dictionary<NativePeerAddress, Opening> published = [];
    readonly Dictionary<NativePeerAddress, Queue<Letter>> queues = [];
    readonly HashSet<Task> workers = [];
    readonly TimeProvider time;
    long generation;
    bool closed, failed;
    int accepting, rejected;
    Task? shutdown;

    internal static NativeCoordinator Start(NativeCoordinatorOptions options, NativeArchiveOverlay? archive = null) =>
        new(options, archive);

    NativeCoordinator(NativeCoordinatorOptions options, NativeArchiveOverlay? archive)
    {
        if (!Path.IsPathFullyQualified(options.ServiceExecutable) || !File.Exists(options.ServiceExecutable) ||
            !Path.IsPathFullyQualified(options.DataDirectory))
            throw new ArgumentException("Expected the service executable and private coordination directory.");
        executable = options.ServiceExecutable;
        time = options.Time;
        this.archive = archive;
        allowed = options.Allowed?.ToHashSet();
        if (allowed?.Any(key => !NativeRootFlags.Valid(key)) == true)
            throw new ArgumentException("Invalid peer selection.");
        var directory = options.DataDirectory;
        Directory.CreateDirectory(directory);
        if (DataFolder.Protect(directory) is { Failed: true }) throw new IOException("Cannot protect native coordination.");
        lease = new FileStream(Path.Combine(directory, "coordinator.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            holds = new NativeRootFlags(directory, "holds");
            mailbox = new MailboxStore(Path.Combine(directory, "coordinator.db"));
            Recover();
            listeners = [ListenAsync(), ListenAsync(), ListenAsync(), ListenAsync()];
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    bool Available => !closed && !failed;
    bool Selected(NativePeerAddress key) => NativeRootFlags.Valid(key) && (allowed is null || allowed.Contains(key));

    public INativePeerOpening? Offer(string agent, string? expectedRoot)
    {
        if (agent is not ("codex-acp" or "claude-acp") ||
            (expectedRoot is null ? allowed is not null : !Selected(new(agent, expectedRoot)))) return null;
        lock (gate)
        {
            if (!Available) return null;
            var opening = new Opening(this, agent, expectedRoot, ++generation);
            offers.Add(opening.Token, opening);
            return opening;
        }
    }

    public void UserCancelled(NativePeerAddress key) => SetUnpublishedUserHold(key, held: true);
    public void UserInputAccepted(NativePeerAddress key) => SetUnpublishedUserHold(key, held: false);

    void SetUnpublishedUserHold(NativePeerAddress key, bool held)
    {
        lock (gate)
        {
            // A published opening owns its ordered observation of user input.
            if (!Available || !Selected(key) || published.ContainsKey(key)) return;
            if (!held && Head(key) is { Active: true } or { Uncertain: true }) return;
            try { holds.Set(key, held); }
            catch { Fail(); }
        }
    }

    public NativeCoordinatorStatus Status()
    {
        lock (gate)
        {
            int waiting = 0, inFlight = accepting, uncertain = failed ? 1 : 0;
            foreach (var queue in queues.Values)
                foreach (var letter in queue)
                    if (letter.Active) inFlight++;
                    else if (letter.Uncertain) uncertain++;
                    else waiting++;
            return new(published.Count, waiting, inFlight, uncertain, holds.Count) { Rejected = rejected };
        }
    }

    static string? Text(JsonNode? n) => UpdateMetadata.Text(n);

    // Keep an old queue bound to its original workspace, even if a different
    // workspace later presents the same adapter and root. Neither a peer
    // token nor a raw working directory belongs in the durable queue.
    static string Endpoint(NativePeerAddress key, string normalized)
    {
        var path = OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        var address = new JsonArray(Environment.MachineName, key.Agent, key.Root, digest).ToJsonString();
        if (address.Length > 512) throw new ArgumentException("Peer address too long.");
        return address;
    }

    static NativePeerAddress Address(string endpoint)
    {
        if (JsonNode.Parse(endpoint) is JsonArray { Count: 4 } a &&
            Text(a[0]) == Environment.MachineName && Text(a[1]) is { } agent && Text(a[2]) is { } root &&
            Text(a[3]) is { Length: 64 } && NativeRootFlags.Valid(new(agent, root))) return new(agent, root);
        throw new InvalidDataException("Invalid peer mailbox address.");
    }

    void Fail()
    {
        lock (gate)
        {
            if (!Available) return;
            failed = true;
            _ = stop.CancelAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (shutdown is not null) return new(shutdown);
            closed = true;
            foreach (var opening in offers.Values.ToArray()) opening.Revoke();
            return new(shutdown = CloseAsync(workers.ToArray()));
        }
    }

    async Task CloseAsync(Task[] outstanding)
    {
        // Admission can be in COMMIT and need the observation gate again.
        // Never wait on it while holding that gate, even for an idle pipe.
        await Task.Yield();
        await stop.CancelAsync();
        try { await Task.WhenAll(listeners.Concat(outstanding)).ConfigureAwait(false); }
        finally
        {
            lock (admission) lease.Dispose();
            stop.Dispose();
        }
    }
}
