using Gorynych.Service;

namespace Gorynych.Tests;

// Deliberately exit inside a SQLite callback. Only an existing synthetic
// queue under the test directory and its dedicated local pipe are eligible.
internal static class NativeAssignmentInterrupt
{
    internal static async Task RunAsync(string[] args)
    {
        if (args is not [var pipe, var name, var parent, var child, var folder, var cut] ||
            !pipe.StartsWith("gyn207-", StringComparison.Ordinal) || !Guid.TryParseExact(pipe[7..], "N", out _) ||
            !Guid.TryParseExact(folder, "N", out _) || !Guid.TryParseExact(parent, "D", out _) ||
            !Guid.TryParseExact(child, "D", out _) || parent == child || name is not ("claude-acp" or "codex-acp") ||
            cut is not ("hold" or "reserve" or "publish" or "transfer" or "start" or "reply"
                or "observe" or "done" or "receipt" or "release"))
            throw new ArgumentException("Expected an isolated delegation test.");

        var root = Path.Combine(Path.GetTempPath(), "gorynych-tests", folder);
        var db = Path.Combine(root, "gorynych.db");
        if (!File.Exists(db)) throw new FileNotFoundException("Missing test mailbox.");
        const string machine = "test-station";
        var pair = new NativeMailRoute(new(machine, name, parent), new(machine, name, child));
        var queue = new MailboxStore(db);
        var results = new ReportStore(Path.Combine(root, "results"), sqliteDatabase: db);
        var worker = new NativeAssignmentClient(queue, results, pair);
        var decision = worker.Current("work");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;

        MailboxStore.AcpClaim attempt;
        await using (var send = await NativeMailboxOpening.OpenAsync(queue, pair, machine, pipe, ct))
        {
            if (!send.ApproveAssignment(decision, (long)queue.Find("work")!["sequence"]!))
                throw new InvalidOperationException("Task not eligible.");
            attempt = await send.SubmitHeadAsync(ct) ?? throw new InvalidOperationException("No assignment claim.");
            while (!send.Confirm("work")) await Task.Delay(20, ct);
        }

        // The script chooses to publish a result for the observed task.
        var id = (string)queue.Find("work")!["acpSubmission"]!["messageId"]!;
        if (cut == "hold") queue.SqliteForTests.AfterCommitForTests = () => Environment.Exit(73);
        if (cut == "reserve")
        {
            // The assignment is held, the report ID exists, and the next
            // mailbox commit would bind the two.
            int commits = 0;
            queue.SqliteForTests.BeforeCommitForTests = () =>
            {
                if (++commits == 2) Environment.Exit(73);
            };
        }
        if (cut == "publish")
        {
            // Reserve, publish, then exit in the producer acknowledgement.
            int commits = 0;
            results.SqliteForTests.BeforeCommitForTests = () =>
            {
                if (++commits == 3) Environment.Exit(73);
            };
        }
        var report = worker.Publish(pair.Target, attempt, id, "explicit fixture result");
        if (cut == "transfer") queue.SqliteForTests.AfterCommitForTests = () => Environment.Exit(73);
        worker.ReconcileNotice(attempt, report);

        var notice = queue.Read(pair.Sender.Participant, 0, 1, true).Single();
        var back = new NativeMailRoute(pair.Target, pair.Sender);
        await using var tell = await NativeMailboxOpening.OpenAsync(queue, back, machine, pipe, ct);
        if (!tell.ApproveNotice(worker, report, (long)notice["sequence"]!))
            throw new InvalidOperationException("Notice not eligible.");

        var writes = 0;
        queue.SqliteForTests.BeforeCommitForTests = () =>
        {
            if ((cut, ++writes) is ("reply", 2) or ("release", 5)) Environment.Exit(73);
        };
        queue.SqliteForTests.AfterCommitForTests = () =>
        {
            if ((cut, writes) is ("start", 1) or ("observe", 2) or ("done", 3) or ("receipt", 4))
                Environment.Exit(73);
        };
        var claim = await tell.SubmitHeadAsync(ct) ?? throw new InvalidOperationException("No notice claim.");
        while (!tell.Confirm(claim.Id)) await Task.Delay(20, ct);
        worker.ReconcileNotice(attempt, report);
        throw new InvalidOperationException("Missed interruption point.");
    }
}
