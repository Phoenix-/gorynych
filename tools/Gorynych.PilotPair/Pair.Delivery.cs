using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.PilotPair;

internal sealed partial class Pair
{
    // One writer per destination. A queued letter waits for a quiet
    // foreground, while a correction can use only its original turn.
    async Task DispatchAsync(Peer target)
    {
        try
        {
            while (await target.Changed.Reader.WaitToReadAsync(stop.Token))
            {
                target.Changed.Reader.TryRead(out _);
                Letter head;
                long revision;
                lock (gate)
                {
                    if (!Ready || !target.Queue.TryPeek(out var item)) continue;
                    head = item;
                    if (!target.CanWrite(head))
                    {
                        if (head.Steer) throw new PairError("turn_changed");
                        continue;
                    }
                    revision = target.Revision;
                }
                await SubmitAsync(target, head, revision);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex is PairError e ? e.Code : "unconfirmed_delivery"); }
        finally
        {
            lock (gate)
                foreach (var letter in target.Queue) letter.Inserted.TrySetResult(false);
        }
    }

    async Task SubmitAsync(Peer target, Letter letter, long revision)
    {
        var sender = peers.Single(p => p != target);
        var row = mailbox.Find(letter.Id) ?? throw new PairError("letter_missing");
        if (Text(row["sender"]) != sender.Endpoint.Address || Text(row["recipient"]) != target.Endpoint.Address ||
            (long?)row["sequence"] != letter.Sequence || row["acpSubmission"] is not null)
            throw new PairError("letter_mismatch");

        row = row.DeepClone().AsObject();
        row["sender"] = sender.Id;
        var body = MailboxLetter.Format(row);
        var request = new JsonObject
        {
            ["sessionId"] = target.Id,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = body }),
        };
        if (letter.Steer)
            request["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaSteering] = new JsonObject { ["idleBehavior"] = "promptRequired" },
            };

        var evidence = new Attempt();
        MailboxStore.AcpClaim? claim = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;

        bool Current() => Ready && !ct.IsCancellationRequested && target.Revision == revision &&
            target.CanWrite(letter) && target.Queue.Peek() == letter;
        bool Commit()
        {
            lock (gate) if (!Current()) return false;
            // Do not block the reader under a SQLite write. Revalidate
            // against live state under the RPC writer after the commit.
            claim = mailbox.ClaimAcpHeadForTests(target.Endpoint.Address, Target.Agent, letter.Sequence, steer: letter.Steer);
            if (claim is null) return false;
            lock (gate) letter.Claimed = true;
            bool retained = claim.Id == letter.Id && mailbox.AcpClaimCurrentForTests(claim);
            lock (gate)
            {
                if (!retained || !Current()) return false;
                target.Attempt = evidence;
                return true;
            }
        }

        // Do not translate cancellation of the observer into cancellation
        // of a user turn. Never try a second RPC after a failed attempt.
        var call = await target.Rpc!.StartForwardRequestAsync(
            letter.Steer ? GorynychProtocol.MethodSteering : "session/prompt", request, Commit, ct, canWithdraw: () => false);
        var result = await call.WaitAsync(ct);
        var message = letter.Steer
            ? Text(result?["outcome"]) == "injected" ? Text(result?["_meta"]?[GorynychProtocol.MetaSteeringMessageId]) : null
            : Text(result?["messageId"]);
        if (claim is null || string.IsNullOrWhiteSpace(message) || !mailbox.RecordAcpReplyForTests(claim, message))
            throw new PairError("unconfirmed_receipt");

        while (true)
        {
            lock (gate)
            {
                if (!Ready) throw new PairError("connection_lost");
                if (evidence.Matches(target.Id, message, body))
                {
                    if (!mailbox.ConfirmAcpInsertionForTests(claim, message)) throw new PairError("unconfirmed_insertion");
                    target.Attempt = null;
                    target.Queue.Dequeue();
                    delivered++;
                    letter.Inserted.TrySetResult(true);
                    target.Changed.Writer.TryWrite(true);
                    return;
                }
            }
            await target.Changed.Reader.ReadAsync(ct);
        }
    }
}
