using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal sealed partial class NativeCoordinator
{
    // At most one durable attempt per letter. Only queue delivery may bind
    // to a new opening, and only before the original attempt starts.
    sealed class Letter(JsonObject row, long generation, long turn)
    {
        internal readonly string Id = (string)row["id"]!;
        internal readonly string Recipient = (string)row["recipient"]!;
        internal readonly string Sender = (string)row["sender"]!;
        internal readonly long Sequence = (long)row["sequence"]!;
        internal readonly bool Steer = (string)row["delivery"]! == "steer";
        internal readonly long Generation = generation, Turn = turn;
        internal readonly string Body = Envelope(row);
        internal bool Active, Uncertain;
        internal MailboxStore.AcpClaim? Claim = MailboxStore.AcpClaimOf(row);
        internal string? Recorded = Text(row["acpSubmission"]?["messageId"]);
        internal readonly TaskCompletionSource<bool> Inserted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        static string Envelope(JsonObject row)
        {
            var copy = row.DeepClone().AsObject();
            copy["sender"] = Address((string)row["sender"]!).Root;
            return MailboxLetter.Format(copy);
        }
    }

    sealed record Recovery(Letter Letter, string Id, NativeInputMatch Match);

    // The response and input echo travel independently. Track offsets for
    // fresh candidate IDs on this writer only. An equal human input with
    // a different ID proves nothing about the letter.
    sealed class Attempt(Letter head)
    {
        readonly Dictionary<string, NativeInputMatch> candidates = new(StringComparer.Ordinal);
        internal readonly TaskCompletionSource<bool> Observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string? receipt;
        internal void Observe(string id, bool fresh, JsonObject update)
        {
            if (receipt is not null && id != receipt) return;
            if (fresh && candidates.Count < 32) candidates.TryAdd(id, new(head.Body));
            if (candidates.TryGetValue(id, out var match)) match.Append(update);
            Check();
        }
        internal void Bind(string message)
        {
            receipt = message;
            Check();
        }
        void Check()
        {
            if (receipt is not null && candidates.TryGetValue(receipt, out var candidate) &&
                (candidate.Complete || candidate.Invalid)) Observed.TrySetResult(candidate.Complete);
        }
        internal bool Matches => receipt is not null && candidates.TryGetValue(receipt, out var value) && value.Complete;
    }

    void Recover()
    {
        foreach (var target in mailbox.PendingRecipients())
        {
            var key = Address(target);
            if (queues.ContainsKey(key)) throw new InvalidDataException("Ambiguous native queue.");
            foreach (var row in mailbox.Read(target, 0, QueueLimit + 1, pendingOnly: true))
            {
                if (queues.GetValueOrDefault(key)?.Count >= QueueLimit || Text(row["recipient"]) != target ||
                    Text(row["delivery"]) is not ("queue" or "steer") || !RequestId(Text(row["id"])) ||
                    row["assignmentId"] is not null || row["delegation"]?.GetValue<bool>() == true)
                    throw new InvalidDataException("Invalid native queue entry.");
                var letter = new Letter(row, 0, 0);
                letter.Uncertain = row["started"]?.GetValue<bool>() == true;
                if (letter.Steer && !letter.Uncertain)
                {
                    if (!Expire(letter)) throw new InvalidDataException("Cannot settle an expired correction.");
                    continue;
                }
                if (!queues.TryGetValue(key, out var queue)) queues.Add(key, queue = new());
                queue.Enqueue(letter);
            }
        }
    }

    Letter? Head(NativePeerAddress key) =>
        queues.TryGetValue(key, out var pending) && pending.TryPeek(out var head) ? head : null;

    // Resolve only the original machine, provider, root and workspace. A
    // normal queue delivery does not require the sender to still be open.
    Opening? SenderOf(Letter letter) =>
        published.TryGetValue(Address(letter.Sender), out var sender) && sender.Address == letter.Sender
            ? sender : null;

    // Permission for an elevated recipient may have been unavailable
    // because the editor opened it before the sender after a restart.
    void SenderPublished(Opening sender)
    {
        foreach (var target in published.Values)
            if (target != sender && Head(target.Key) is { Steer: false } head && head.Sender == sender.Address)
                Wake(target);
    }

    // Called with gate held. The reader never performs a SQLite write.
    void Wake(Opening target)
    {
        if (!target.Current || Head(target.Key) is not { Active: false, Uncertain: false } letter) return;
        if (!Selected(Address(letter.Sender)) || letter.Recipient != target.Address) return;
        if (!target.CanWrite(letter))
        {
            if (letter.Steer) StartWorker(letter, () => RetireSteer(target, letter));
            return;
        }
        long revision = target.Revision;
        var submit = target.Submit!;
        StartWorker(letter, () => DeliverAsync(target, submit, letter, revision));
    }

    void StartWorker(Letter letter, Func<Task> action)
    {
        letter.Active = true;
        var task = Task.Run(action);
        workers.Add(task);
        _ = task.ContinueWith(t => { lock (gate) workers.Remove(t); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    void SettleHistory(Opening target, Recovery proof)
    {
        var head = proof.Letter;
        if (head.Claim is not { } claim || head.Active || !Selected(Address(head.Sender))) return;
        StartWorker(head, () =>
        {
            bool inserted = false;
            try { inserted = mailbox.ConfirmAcpInsertion(claim, proof.Id); }
            catch { Fail(); }
            finally { Finish(target, head, inserted); }
            return Task.CompletedTask;
        });
    }

    // A turn-bound correction that provably never reached the writer has
    // expired. Keep its failure on the durable row and release the next head.
    bool Expire(Letter letter) =>
        mailbox.MarkFailed(letter.Id, letter.Recipient, "Turn ended before peer dispatch.", expectedSequence: letter.Sequence);

    Task RetireSteer(Opening target, Letter letter)
    {
        bool retired = false;
        try { retired = Expire(letter); }
        catch { Fail(); }
        finally { Finish(target, letter, inserted: false, retired: retired); }
        return Task.CompletedTask;
    }

    async Task DeliverAsync(Opening target, NativePeerSubmit submit, Letter letter, long revision)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2), time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, target.Lifetime, deadline.Token);
        var ct = limit.Token;
        var evidence = new Attempt(letter);
        Opening? sender = null;
        long targetReader = 0, senderReader = 0;
        bool invoked = false, ended = false, claiming = false, inserted = false;
        TaskCompletionSource<bool>? denial = null;
        bool Current() => !ct.IsCancellationRequested && letter.Active && Head(target.Key) == letter &&
            target.Revision == revision && target.CanWrite(letter);

        // The permission client can only reject this letter. A revocation
        // or a timeout is not proof of denial. Serialize this decision with
        // TryCommit, then record it without blocking the observation gate.
        void Reject()
        {
            TaskCompletionSource<bool> done;
            lock (gate)
            {
                if (ended || invoked || ct.IsCancellationRequested || !target.Current || sender is not { Current: true })
                    return;
                invoked = true;
                denial = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            bool retired = false;
            try
            {
                retired = mailbox.MarkFailed(letter.Id, letter.Recipient, "Peer delivery permission denied.",
                    expectedSequence: letter.Sequence);
            }
            catch { Fail(); }
            finally { done.SetResult(retired); }
        }

        bool TryCommit()
        {
            lock (gate)
            {
                if (ended || invoked) return false;
                invoked = true;
                if (!Current()) return false;
                claiming = true;
            }
            // Do not block ordered state/user observations behind SQLite.
            // Recheck the grant and the turn after the durable claim.
            var claim = mailbox.ClaimAcpHead(letter.Recipient, target.Key.Agent, letter.Sequence, steer: letter.Steer);
            if (claim is null || claim.Id != letter.Id || !mailbox.AcpClaimCurrent(claim)) return false;
            lock (gate)
            {
                letter.Claim = claim;
                if (ended || !Current()) return false;
                // The deadline bounds admission and permission, not an
                // already claimed input. A native harness can be compacting
                // for minutes before it returns the ID or echoes the text.
                // Only loss of this opening or shutdown ends that wait.
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (!Current()) return false;
                target.Attempt = evidence;
                return true;
            }
        }

        try
        {
            lock (gate)
            {
                if (!Current()) return;
                sender = SenderOf(letter);
                targetReader = target.ReaderVersion;
                senderReader = sender?.ReaderVersion ?? 0;
            }
            var input = new NativePeerInput(letter.Body, letter.Steer, TryCommit)
            {
                Sender = Address(letter.Sender), Reject = Reject,
                IsSender = candidate =>
                {
                    lock (gate) return !ended && sender is { Current: true } && ReferenceEquals(sender, candidate);
                },
            };
            var id = await submit(input, ct).WaitAsync(ct);
            if (string.IsNullOrWhiteSpace(id)) return;
            lock (gate) if (target.Attempt != evidence) return;
            if (letter.Claim is not { } claim || !mailbox.RecordAcpReply(claim, id)) return;
            lock (gate)
            {
                letter.Recorded = id;
                evidence.Bind(id);
            }
            if (!await evidence.Observed.Task.WaitAsync(ct)) return;
            lock (gate)
                if (!target.Current || target.Attempt != evidence || !evidence.Matches) return;
            inserted = mailbox.ConfirmAcpInsertion(claim, id);
        }
        catch (Exception) { /* Disconnects, lost replies and storage failures cannot justify a resend. */ }
        finally
        {
            // If TryCommit never got as far as the database there is no
            // attempt to replay. A queue head can wait for a fresh idle.
            // Close the capability even if the callback returns it late.
            lock (gate) ended = true;
            if (denial is not null) Finish(target, letter, inserted: false, retired: await denial.Task);
            else if (claiming) Finish(target, letter, inserted);
            else if (letter.Steer) await RetireSteer(target, letter);
            else
            {
                lock (gate)
                {
                    letter.Active = false;
                    // A reader may have returned while the head was busy.
                    // Only reconsider an unclaimed queue entry, never a Steer.
                    if (published.TryGetValue(target.Key, out var live) &&
                        (live != target || live.Revision != revision || live.ReaderVersion != targetReader ||
                         SenderOf(letter) is { } currentSender &&
                         (currentSender != sender || currentSender.ReaderVersion != senderReader))) Wake(live);
                }
            }
        }
    }

    void Finish(Opening target, Letter letter, bool inserted, bool retired = false)
    {
        lock (gate)
        {
            target.Attempt = null;
            letter.Active = false;
            letter.Uncertain = !inserted && !retired;
            letter.Inserted.TrySetResult(inserted);
            if (letter.Uncertain) return;
            if (retired) rejected++;
            var queue = queues[target.Key];
            queue.Dequeue();
            if (queue.Count == 0) queues.Remove(target.Key);
            else if (published.TryGetValue(target.Key, out var live)) Wake(live);
        }
    }
}
