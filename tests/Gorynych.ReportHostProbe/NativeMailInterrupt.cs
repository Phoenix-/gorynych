using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

// One standalone coordinator. Its only connection to the surviving
// service is an ordinary ACP client pipe. Stop inside the real SQLite
// writer, without unwinding the mailbox or disposing the RPC connection.
internal static class NativeMailInterrupt
{
    internal static async Task RunAsync(string[] args)
    {
        if (args is not [var pipe, var name, var root, var folder, var write, var point] ||
            !pipe.StartsWith("gyn207-", StringComparison.Ordinal) || !Guid.TryParseExact(pipe[7..], "N", out _) ||
            !Guid.TryParseExact(folder, "N", out _) || !Guid.TryParseExact(root, "D", out _) ||
            name is not ("claude-acp" or "codex-acp") || point is not ("before" or "after") ||
            !int.TryParse(write, out var stopAt) || stopAt is < 1 or > 3)
            throw new ArgumentException("Expected an isolated native mailbox test.");

        var db = Path.Combine(Path.GetTempPath(), "gorynych-tests", folder, "gorynych.db");
        if (!File.Exists(db)) throw new FileNotFoundException("Missing test mailbox.");
        var store = new MailboxStore(db);
        var writes = 0;
        void Stop()
        {
            if (++writes == stopAt) Environment.Exit(73);
        }
        if (point == "before") store.SqliteForTests.BeforeCommitForTests = Stop;
        else store.SqliteForTests.AfterCommitForTests = Stop;

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(15), ct)
            ?? throw new IOException("Missing test service.");
        await using var rpc = new JsonRpcConnection(connection, connection, "mailbox-interrupt");
        var rows = new ConcurrentQueue<(string Address, JsonObject Update)>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.NotificationHandler = (method, p) =>
        {
            if (method == "session/update" && p?["update"] is JsonObject row &&
                (string?)p["sessionId"] is { } address)
            {
                rows.Enqueue((address, row));
                if (address == root && (string?)row["sessionUpdate"] == "state_update" && (string?)row["state"] == "idle")
                {
                    ready.TrySetResult();
                    if (row["stopReason"] is not null) ended.TrySetResult();
                }
            }
            return Task.CompletedTask;
        };
        rpc.Start();
        var hello = await rpc.SendRequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 2,
            ["info"] = new JsonObject { ["name"] = "mailbox-interrupt", ["version"] = "1" },
            ["capabilities"] = new JsonObject(),
        }, ct);
        if ((int?)hello?["protocolVersion"] != 2) throw new InvalidDataException("Expected ACP v2.");
        await rpc.SendRequestAsync("session/resume", new JsonObject
        {
            ["sessionId"] = root, ["replayFrom"] = new JsonObject { ["type"] = "start" },
        }, ct);
        await ready.Task.WaitAsync(ct);
        var offset = rows.Count;
        var client = new NativeMailboxClient(store, name, root, rpc.SendRequestAsync);
        var claim = await client.SubmitHeadAsync(ct) ?? throw new InvalidOperationException("No queue head.");
        await ended.Task.WaitAsync(ct);
        client.Confirm(claim.Id, rows.Skip(offset), replay: false);
        throw new InvalidOperationException("Did not reach the requested commit.");
    }
}
