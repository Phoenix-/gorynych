using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.PilotPair;

internal sealed partial class Pair
{
    // One observer stays attached for the lifetime of each grant. Opening a
    // fresh reader to steer a long active session would require another replay.
    // Keep only root input IDs and the user rows of one unconfirmed write.
    sealed partial class Peer
    {
        readonly HashSet<string> children = new(StringComparer.Ordinal), markers = new(StringComparer.Ordinal);
        readonly HashSet<string> inputs = new(StringComparer.Ordinal);
        internal readonly Queue<Letter> Queue = new();
        internal readonly Channel<bool> Changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite,
        });
        bool complete, bound;
        string activity = "unknown";
        int? background;
        string? input;
        internal long Revision { get; private set; }
        internal Attempt? Attempt;
        internal bool Held { get; private set; }
        internal bool Quiet => !Held && activity == "idle" && background == 0 && input is null;
        internal bool Running => !Held && activity == "running" && background == 0 && input is not null;
        internal bool AcceptsQueue => !Held && background == 0 && activity is "idle" or "running";
        internal bool CanWrite(Letter letter) =>
            letter.Steer ? Running && Revision == letter.Turn : Quiet;

        internal JsonObject Describe() => new()
        {
            ["id"] = Id, ["connected"] = Connected, ["held"] = Held,
            ["activity"] = Connected ? activity : "unknown",
            ["background"] = Connected ? background : null,
        };

        Task Observe(string method, JsonNode? parameters)
        {
            try
            {
                lock (pair.gate)
                {
                    if (method == GorynychProtocol.MethodRestarting) pair.Fail("service_restarting");
                    if (method != "session/update" || pair.stop.IsCancellationRequested) return Task.CompletedTask;
                    if (parameters?["update"] is not JsonObject row ||
                        Text(parameters["sessionId"]) is not { Length: > 0 } address ||
                        Text(row["sessionUpdate"]) is not { } kind)
                        throw new PairError("invalid_update");
                    if (kind == "subagent_update" || address != Id) ObserveChild(address, kind, row);
                    else ObserveRoot(kind, row);
                }
            }
            catch (Exception ex) { pair.Fail(ex is PairError e ? e.Code : "invalid_update"); }
            return Task.CompletedTask;
        }

        static bool QuietChild(JsonObject row) => Text(row["state"]) is "idle" or "unknown" &&
            row["background"] is null or JsonArray { Count: 0 };

        void ObserveChild(string address, string kind, JsonObject row)
        {
            if (address != Id && !children.Contains(address)) throw new PairError("unexpected_address");
            if (kind == "subagent_update")
            {
                if (SubagentRouting.Announcement(row) is not { Length: > 0 } child ||
                    pair.peers.Any(p => p.Id == child)) throw new PairError("invalid_child");
                if (!(address == Id ? complete : markers.Contains(address))) children.Add(child);
                else if (!children.Contains(child) || row["state"] is JsonObject state && !QuietChild(state))
                    throw new PairError("child_activity");
                return;
            }
            if (kind == "replay_complete")
            {
                if (!markers.Add(address)) throw new PairError("duplicate_marker");
                return;
            }
            if (!markers.Contains(address)) return;
            if (kind is "session_info_update" or "usage_update" || kind == "state_update" && QuietChild(row)) return;
            throw new PairError("child_activity");
        }

        void ObserveRoot(string kind, JsonObject row)
        {
            if (kind == "replay_complete")
            {
                if (complete) throw new PairError("duplicate_marker");
                complete = true;
                return;
            }
            if (kind is "user_message" or "user_message_chunk")
            {
                if (Text(row["messageId"]) is not { Length: > 0 } id) throw new PairError("missing_input_id");
                bool fresh = inputs.Add(id);
                if (!complete) return;
                if (Attempt is { } pending) pending.Observe(id, fresh, row, Rpc!.NotificationFrameBytes, Id);
                if (fresh)
                {
                    // A human stop is sticky across idle and activity on
                    // the other root. A coordinator write already in flight
                    // cannot release the stop with its own late echo.
                    if (Held && Attempt is null) Held = false;
                    input = id;
                    Revision++;
                }
                Changed.Writer.TryWrite(true);
                return;
            }
            if (kind == "session_info_update" && Restricted(row))
                throw new PairError("read_only");
            if (kind != "state_update") return;
            if (!complete || Text(row["state"]) is not ("unknown" or "idle" or "running" or "requires_action") ||
                row["background"] is not (null or JsonArray)) throw new PairError("invalid_state");
            var next = Text(row["state"])!;
            var count = (row["background"] as JsonArray)?.Count;
            if (activity != next || count != background || next == "idle") Revision++;
            if (next == "idle" && Text(row["stopReason"]) == "cancelled") Held = true;
            if (next is "idle" or "unknown" or "requires_action") input = null;
            activity = next;
            background = count;
            Changed.Writer.TryWrite(true);
        }
    }

    sealed class Attempt
    {
        readonly HashSet<string> freshInputs = new(StringComparer.Ordinal);
        readonly List<(string Address, JsonObject Update)> rows = [];
        int bytes;

        internal void Observe(string id, bool fresh, JsonObject row, int size, string root)
        {
            if (fresh) freshInputs.Add(id);
            if (rows.Count >= 8192 || size > 8 * 1024 * 1024 - bytes) throw new PairError("input_evidence_limit");
            bytes += size;
            rows.Add((root, row));
        }

        internal bool Matches(string root, string id, string body) => freshInputs.Contains(id) &&
            Gorynych.Tests.NativeMailboxEvidence.Matches(rows, root, id, body, replay: false);
    }
}
