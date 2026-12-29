using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

// Explicit authority over two local test sessions, separate from delegation.
// One named letter and one linked reply. A tool retry may recover a receipt
// with its original request ID, but it never starts transport.
internal sealed partial class NativePeerCoordinator
{
    sealed class Conversation(string body, string answer, bool steerReply)
    {
        internal readonly string Body = body, Answer = answer;
        internal readonly bool SteerReply = steerReply;
        internal string? Sent, Replied;
    }

    sealed class ListPause
    {
        internal readonly TaskCompletionSource Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One ordinary read by the recipient keeps its foreground work open.
    // The test releases the tool when the adapter receives the Steer RPC,
    // before waiting for a receipt or echo.
    readonly ListPause? listing;
    internal Task Listing => listing!.Seen.Task;
    internal void ResumeListing() => listing!.Release.TrySetResult(true);

    async Task<JsonObject> ListPeerAsync(JsonObject args, CancellationToken ct)
    {
        lock (gate)
        {
            if (!Current() || conversation is null || (string?)args["token"] != child.Token ||
                args.Any(k => k.Key is not ("token" or "paged")) || !listing!.Seen.TrySetResult()) throw Denied();
        }
        if (!await listing.Release.Task.WaitAsync(ct) || !Current()) throw Denied();
        return new JsonObject
        {
            ["caller"] = pair!.Target.Root,
            ["sessions"] = new JsonArray(new JsonObject
            {
                ["sessionId"] = pair.Sender.Root, ["agent"] = pair.Sender.Agent,
            }),
        };
    }

    Conversation? conversation;
    internal string? LetterId { get { lock (gate) return conversation?.Sent; } }
    internal string? ReplyId { get { lock (gate) return conversation?.Replied; } }

    internal void AuthorizeConversation(string body, string answer, bool steerReply = false)
    {
        lock (gate)
        {
            if (revoked || pair is not null || !parent.Active || !child.Active ||
                string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(answer)) throw Denied();
            var route = new NativeMailRoute(parent.Address!, child.Address!);
            if (!route.LocalTo(route.Sender.Machine) || route.Sender.Root == route.Target.Root) throw Denied();
            pair = route;
            conversation = new(body, answer, steerReply);
        }
    }

    JsonObject AcceptLetter(Conversation chat, bool fromParent, string method, JsonObject args, string? id)
    {
        var route = fromParent ? pair! : new NativeMailRoute(pair!.Target, pair.Sender);
        var steer = fromParent || chat.SteerReply;
        var body = fromParent ? chat.Body : chat.Answer;
        var destination = fromParent ? "sessionId" : "messageId";
        var previous = fromParent ? chat.Sent : chat.Replied;
        if (method != (fromParent ? GorynychProtocol.MethodSendMessage : GorynychProtocol.MethodReplyMessage) ||
            !Guid.TryParseExact(id, "N", out _) || previous is not null && previous != id ||
            args.Any(k => k.Key != destination && k.Key is not ("text" or "delivery" or "_meta")) ||
            (string?)args["text"] != body || (string?)args["delivery"] != (steer ? "steer" : "queue") ||
            (string?)args[destination] != (fromParent ? route.Target.Root : chat.Sent) ||
            !fromParent && (chat.Sent is null || id == chat.Sent || (bool?)box.Find(chat.Sent)?["delivered"] != true))
            throw Denied();
        var row = route.Accept(box, id!, body, fromParent ? null : chat.Sent, steer);
        if (!route.Owns(row) || (string?)row["delivery"] != (steer ? "steer" : "queue")) throw Denied();
        if (fromParent) chat.Sent = id;
        else chat.Replied = id;
        return new JsonObject { ["status"] = "accepted", ["messageId"] = id, ["delivery"] = steer ? "steer" : "queue" };
    }
}
