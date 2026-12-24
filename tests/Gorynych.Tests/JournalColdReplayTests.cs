using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Claude;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalColdReplayTests
{
    static JsonObject Input(string id) => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = id },
    };

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RebuildRequiresFreshHostNativeAndClientCursors(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "old.jsonl");
        var old = new SessionJournal(path, 16, versioned);
        old.AppendMany([Input("old-1"), Input("old-2")]);
        old.NativeMark = "prior";
        var cursor = old.CaptureReplay().Position;
        var pending = old.ReservePromptReceipt("steer:key", DateTimeOffset.UnixEpoch);
        var overlay = new SessionRecord { HostSeen = "latest/7", OtherHostSeen = ["previous/4"] };

        // Negative control: merely losing JSONL leaves both sources of stale progress.
        var stalePath = Path.Combine(TestDirs.New(), "stale.jsonl");
        File.Copy(path + ".native", stalePath + ".native");
        var stale = new SessionJournal(stalePath, 16, versioned);
        var staleFeed = new SessionFeed("root", stale);
        staleFeed.RestoreHostCursors(overlay);
        Assert.IsEmpty(stale.ReadAll());
        Assert.AreEqual("prior", stale.NativeMark);
        Assert.IsFalse(staleFeed.TakeFromHost("latest/7"));
        Assert.IsFalse(staleFeed.TakeFromHost("previous/4"));

        var freshPath = Path.Combine(TestDirs.New(), "fresh.jsonl");
        File.Copy(path + ".prompt-receipts.json", freshPath + ".prompt-receipts.json");
        var fresh = new SessionJournal(freshPath, 16, versioned);
        var feed = new SessionFeed("root", fresh);
        feed.RestoreHostCursors(new SessionRecord());
        Assert.IsNull(fresh.NativeMark);
        Assert.IsTrue(feed.TakeFromHost("latest/7"));
        Assert.IsTrue(feed.TakeFromHost("previous/4"));
        Assert.IsFalse(feed.TakeFromHost("latest/7"));

        var plan = HistoryCatchUp.Make(fresh.ReadAll(), [Input("native-1"), Input("native-2")],
            HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        await feed.AppendHistoryAsync(plan.Updates, plan.Trimmed);

        var reopened = new SessionJournal(freshPath, 16, versioned);
        Assert.AreEqual(cursor, reopened.CaptureReplay().Position);
        Assert.IsEmpty(reopened.ReadAfter(cursor));
        CollectionAssert.AreEqual(new[] { "native-1", "native-2" },
            reopened.ReadAfter(0).Select(r => (string?)r["messageId"]).ToArray());
        var retry = reopened.ReservePromptReceipt("steer:key", DateTimeOffset.UnixEpoch.AddHours(1));
        Assert.IsTrue(retry.Existing);
        Assert.AreEqual(pending.MessageId, retry.MessageId);
        Assert.AreEqual(SessionJournal.PromptReceiptState.Pending, retry.State);
    }

    [TestMethod]
    public async Task CompareClaudeCopies()
    {
        var root = Environment.GetEnvironmentVariable("GORYNYCH_COLD_CLAUDE_COPIES");
        if (string.IsNullOrEmpty(root)) Assert.Inconclusive("Requires offline Claude and journal copies.");
        var pairs = Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, "ready"))).ToArray();
        Assert.IsNotEmpty(pairs);
        foreach (var dir in pairs)
        {
            var temp = Directory.CreateTempSubdirectory("cold-replay-");
            try { await CompareAsync(dir, temp.FullName); }
            finally { temp.Delete(recursive: true); }
        }
    }

    static async Task CompareAsync(string dir, string temp)
    {
        const int limit = 5000;
        var original = Path.Combine(dir, "reference.jsonl");
        var reference = Path.Combine(temp, "reference.jsonl");
        File.Copy(original, reference);
        var before = new SessionJournal(reference, limit).ReadAll();
        var path = Path.Combine(temp, "cold.jsonl");
        var cold = new SessionJournal(path, limit, writeV2Records: true);
        var native = Path.Combine(dir, "native.jsonl");
        var updates = new List<JsonObject>();
        var timer = Stopwatch.StartNew();
        var result = await TranscriptHistory.ReadAsync(native, cold.NativeMark, update =>
        {
            updates.Add(AcpJson.ToNode<SessionUpdate>(update)!.AsObject());
            return Task.CompletedTask;
        });
        if (result is null || updates.Count == 0)
        {
            Console.WriteLine($"COLD unavailable parserNull={result is null} referenceRows={before.Count}");
            return;
        }
        Assert.IsFalse(result.FromMark);
        var plan = HistoryCatchUp.Make(cold.ReadAll(), updates, HistoryCatchUp.Replayed.All, "Claude");
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        await new SessionFeed("root", cold).AppendHistoryAsync(plan.Updates, plan.Trimmed);
        cold.NativeMark = result.Mark;
        var reopened = new SessionJournal(path, limit);
        var after = reopened.ReadAll();
        timer.Stop();
        Assert.IsNotEmpty(after);

        // Negative control: ask the same source again with the mark but no local history.
        var suffix = await TranscriptHistory.ReadAsync(native, reopened.NativeMark, _ => Task.CompletedTask);
        var staleEmpty = suffix is { FromMark: true, Sent: 0 };

        // A narrow diagnostic. Concatenation ignores text chunk boundaries.
        static string Text(List<JsonNode> rows, string kind) => string.Concat(rows
            .Where(r => (string?)r["sessionUpdate"] == kind && r["content"] is JsonObject c && (string?)c["type"] == "text")
            .Select(r => (string?)r["content"]!["text"]));
        static HashSet<string> Ids(List<JsonNode> rows, string key) =>
            rows.Select(r => (string?)r[key]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        static string CompareIds(List<JsonNode> a, List<JsonNode> b, string key)
        {
            var left = Ids(a, key);
            var right = Ids(b, key);
            return $"{left.Count}/{right.Count}/{left.Intersect(right).Count()}";
        }
        static int Steers(List<JsonNode> rows) =>
            rows.Count(r => (bool?)r["_meta"]?[GorynychProtocol.MetaSteered] == true);
        static int Peer(List<JsonNode> rows) =>
            rows.Count(r => (string?)r["_meta"]?[GorynychProtocol.MetaOrigin] == "peer");
        string Match(string kind)
        {
            var a = Text(before, kind);
            var b = Text(after, kind);
            return a == b ? a.Length == 0 ? "empty" : "equal" : "different";
        }
        var all = $"user={Match("user_message_chunk")} agent={Match("agent_message_chunk")}";
        before.RemoveAll(r => SubagentRouting.SessionOf(r) is not null);
        after.RemoveAll(r => SubagentRouting.SessionOf(r) is not null);
        Console.WriteLine($"COLD ok bytes={new FileInfo(native).Length} ms={timer.ElapsedMilliseconds} " +
            $"trim={File.Exists(original + ".trimmed")}/{reopened.Trimmed} " +
            $"{all} rootUser={Match("user_message_chunk")} rootAgent={Match("agent_message_chunk")} " +
            $"staleEmpty={staleEmpty} peer={Peer(before)}/{Peer(after)} " +
            $"messages={CompareIds(before, after, "messageId")} tools={CompareIds(before, after, "toolCallId")} " +
            $"steer={Steers(before)}/{Steers(after)}");
    }
}
