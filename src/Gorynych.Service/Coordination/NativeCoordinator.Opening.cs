using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class NativeCoordinator
{
    sealed class Opening : INativePeerOpening
    {
        readonly NativeCoordinator owner;
        readonly string agent;
        readonly string? expected;
        readonly CancellationTokenSource lifetime = new();
        // Keep only user IDs for deduplication. No history frames, message
        // text, tool results or child transcripts are retained here.
        readonly HashSet<string> inputs = new(StringComparer.Ordinal);
        readonly Recovery? recovery;
        bool input, cancelled, disposed;
        string state = "unknown";
        int? background;
        // Keep retry identities for this grant even after a delivered row
        // is trimmed from the bounded store. An expired ID cannot become new.
        internal readonly HashSet<string> Requests = new(StringComparer.Ordinal);
        internal readonly string Token = Guid.NewGuid().ToString("N");
        internal readonly long Generation;
        internal long Revision { get; private set; }
        internal long ReaderVersion { get; private set; }
        internal string? Title { get; private set; }
        internal DateTimeOffset Updated { get; private set; }
        internal NativePeerAddress Key { get; private set; }
        internal string Cwd { get; private set; } = "";
        internal string Address { get; private set; } = "";
        internal bool SupportsSteer { get; private set; }
        internal NativePeerSubmit? Submit { get; private set; }
        internal Attempt? Attempt;
        internal CancellationToken Lifetime => lifetime.Token;
        internal bool Current => owner.Available && !disposed && Submit is not null;
        internal bool Held => owner.holds.Contains(Key);
        internal bool Running => !Held && state == "running" && background == 0 && input;
        internal bool Quiet => !Held && state == "idle" && background == 0 && !input;
        internal bool CanWrite(Letter letter) =>
            Current && Address == letter.Recipient && (letter.Steer ? Running &&
                Generation == letter.Generation && Revision == letter.Turn : Quiet);

        public McpServerStdio Server { get; }

        internal Opening(NativeCoordinator owner, string agent, string? expected, long generation)
        {
            this.owner = owner;
            this.agent = agent;
            this.expected = expected;
            Generation = generation;
            Server = new()
            {
                Name = "pair_" + Guid.NewGuid().ToString("N")[..10],
                Command = owner.executable,
                Args = ["peers", "--pipe", owner.pipe, "--token", Token],
                Env = [],
            };
            if (expected is not null && owner.Head(new(agent, expected)) is { Uncertain: true, Recorded: { } id } head)
                recovery = new(head, id, new NativeInputMatch(head.Body));
        }

        public bool Publish(string root, string cwd, string? title, bool supportsSteer, NativePeerSubmit submit)
        {
            lock (owner.gate)
            {
                if (disposed || Submit is not null) return false;
                try
                {
                    var key = new NativePeerAddress(agent, root);
                    if (!owner.Available || submit is null || expected is not null && root != expected ||
                        !owner.Selected(key) || !Path.IsPathFullyQualified(cwd) || owner.published.ContainsKey(key))
                    {
                        Revoke();
                        return false;
                    }
                    Key = key;
                    Cwd = FolderPath.Normalize(cwd);
                    Address = Endpoint(key, Cwd);
                    Title = title ?? Title;
                    Updated = DateTimeOffset.UtcNow;
                    if (cancelled) owner.holds.Set(key, true);
                    SupportsSteer = supportsSteer;
                    Submit = submit;
                    owner.published.Add(key, this);
                    if (recovery is { Match.Complete: true } proof && proof.Letter == owner.Head(key) &&
                        Address == proof.Letter.Recipient)
                        owner.SettleHistory(this, proof);
                    else owner.Wake(this);
                    owner.SenderPublished(this);
                    return true;
                }
                catch
                {
                    Revoke();
                    return false;
                }
            }
        }

        public void Observe(JsonObject update, bool replay)
        {
            lock (owner.gate)
            {
                if (disposed || !owner.Available) return;
                try
                {
                    var kind = Text(update["sessionUpdate"]);
                    if (kind is "user_message" or "user_message_chunk")
                    {
                        if (Text(update["messageId"]) is not { Length: > 0 } id)
                        {
                            Revoke();
                            return;
                        }
                        bool fresh = inputs.Add(id);
                        if (replay)
                        {
                            if (Submit is null && recovery?.Id == id) recovery.Match.Append(update);
                            return;
                        }
                        Attempt?.Observe(id, fresh, update);
                        if (fresh)
                        {
                            if (Current && Held && Attempt is null && owner.Head(Key) is not { Uncertain: true })
                                owner.holds.Set(Key, false);
                            input = true;
                            Revision++;
                            Updated = DateTimeOffset.UtcNow;
                        }
                    }
                    else if (replay) return;
                    else if (kind == "state_update")
                    {
                        if (Text(update["state"]) is not ("unknown" or "idle" or "running" or "requires_action") ||
                            update["background"] is not (null or JsonArray))
                        {
                            Revoke();
                            return;
                        }
                        var next = Text(update["state"])!;
                        var count = (update["background"] as JsonArray)?.Count;
                        if (next != state || count != background || next == "idle") Revision++;
                        if (next == "idle" && Text(update["stopReason"]) == "cancelled") Hold();
                        // A permission pause invalidates pending Steers via Revision,
                        // but the same foreground input can resume afterwards.
                        if (next is "unknown" or "idle") input = false;
                        state = next;
                        background = count;
                    }
                    else if (kind == "session_info_update")
                    {
                        if (update["_meta"] is { } meta && (meta is not JsonObject obj ||
                            obj.ContainsKey(GorynychProtocol.MetaInteractivity) &&
                            Text(obj[GorynychProtocol.MetaInteractivity]) != GorynychProtocol.InteractivityFull))
                        {
                            Revoke();
                            return;
                        }
                        if (update.ContainsKey("title")) Title = Text(update["title"]);
                    }
                    if (Current) owner.Wake(this);
                }
                catch { Revoke(); }
            }
        }

        public void ReaderAvailable()
        {
            lock (owner.gate)
            {
                if (!Current) return;
                ReaderVersion++;
                owner.Wake(this);
                owner.SenderPublished(this);
            }
        }

        public void Cancel()
        {
            lock (owner.gate)
            {
                if (!disposed && owner.Available) Hold();
            }
        }

        void Hold()
        {
            cancelled = true;
            Revision++;
            input = false;
            if (Current)
            {
                try { owner.holds.Set(Key, true); }
                catch { owner.Fail(); }
            }
        }

        internal void Revoke()
        {
            if (disposed) return;
            disposed = true;
            owner.offers.Remove(Token);
            if (Submit is not null) owner.published.Remove(Key);
            Submit = null;
            inputs.Clear();
            Requests.Clear();
            _ = lifetime.CancelAsync();
        }

        public void Dispose()
        {
            lock (owner.gate) Revoke();
        }
    }
}
