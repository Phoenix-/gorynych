using System.Diagnostics;
using System.Text.Json;
using Gorynych.Adapters.Codex;
using Gorynych.Adapters.Codex.Protocol;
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
    public Task CompareClaudeCopies() => CompareCopiesAsync("GORYNYCH_COLD_CLAUDE_COPIES", false);

    [TestMethod]
    public Task CompareCodexCopies() => CompareCopiesAsync("GORYNYCH_COLD_CODEX_COPIES", true);

    static async Task CompareCopiesAsync(string variable, bool codex)
    {
        var root = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(root)) Assert.Inconclusive($"Requires offline copies in {variable}.");
        var pairs = Directory.GetDirectories(root).Where(d => File.Exists(Path.Combine(d, "ready"))).ToArray();
        Assert.IsNotEmpty(pairs);
        foreach (var dir in pairs)
        {
            var temp = Directory.CreateTempSubdirectory("cold-replay-");
            try { await CompareAsync(dir, temp.FullName, codex); }
            finally { temp.Delete(recursive: true); }
        }
    }

    static async Task CompareAsync(string dir, string temp, bool codex)
    {
        const int limit = 5000;
        var original = Path.Combine(dir, "reference.jsonl");
        var reference = Path.Combine(temp, "reference.jsonl");
        File.Copy(original, reference);
        var before = new SessionJournal(reference, limit).ReadAll();
        var path = Path.Combine(temp, "cold.jsonl");
        var cold = new SessionJournal(path, limit, writeV2Records: true);
        var native = Path.Combine(dir, codex ? "turns.jsonl" : "native.jsonl");
        var updates = new List<JsonObject>();
        var timer = Stopwatch.StartNew();
        var source = codex ? "Codex" : "Claude";
        string? mark = null;
        if (codex)
        {
            bool more = true;
            foreach (var line in File.ReadLines(native))
            {
                Assert.IsTrue(more, "Trailing page after end of history.");
                var page = JsonSerializer.Deserialize(line, CodexJsonContext.Default.ThreadTurnsListResponse)!;
                foreach (var turn in page.Data)
                    foreach (var item in turn.Items)
                        foreach (var update in CodexAgent.ReplayOf(item))
                            updates.Add(AcpJson.ToNode<SessionUpdate>(update)!.AsObject());
                more = page.NextCursor is not null;
            }
            Assert.IsFalse(more, "Incomplete thread/turns/list export.");
        }
        else
        {
            var result = await TranscriptHistory.ReadAsync(native, cold.NativeMark, update =>
            {
                updates.Add(AcpJson.ToNode<SessionUpdate>(update)!.AsObject());
                return Task.CompletedTask;
            });
            if (result is null)
            {
                Console.WriteLine($"COLD unavailable source={source} parserNull=True");
                return;
            }
            Assert.IsFalse(result.FromMark);
            mark = result.Mark;
        }
        if (updates.Count == 0)
        {
            Console.WriteLine($"COLD unavailable source={source} referenceRows={before.Count}");
            return;
        }
        var plan = HistoryCatchUp.Make(cold.ReadAll(), updates, HistoryCatchUp.Replayed.All, source);
        Assert.AreEqual(HistoryCatchUp.Kind.Append, plan.Kind);
        await new SessionFeed("root", cold).AppendHistoryAsync(plan.Updates, plan.Trimmed);
        cold.NativeMark = mark;
        var reopened = new SessionJournal(path, limit);
        var after = reopened.ReadAll();
        timer.Stop();
        Assert.IsNotEmpty(after);

        // Negative control: ask the same source again with the mark but no local history.
        var suffix = codex ? null : await TranscriptHistory.ReadAsync(native, reopened.NativeMark, _ => Task.CompletedTask);
        var staleEmpty = codex ? "na" : (suffix is { FromMark: true, Sent: 0 }).ToString();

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
        Console.WriteLine($"COLD ok source={source} bytes={new FileInfo(native).Length} ms={timer.ElapsedMilliseconds} " +
            $"trim={File.Exists(original + ".trimmed")}/{reopened.Trimmed} " +
            $"{all} rootUser={Match("user_message_chunk")} rootAgent={Match("agent_message_chunk")} " +
            $"difference={InputDifference(before, after)} " +
            $"agentDelta={TextDelta(Text(before, "agent_message_chunk"), Text(after, "agent_message_chunk"))} " +
            $"userDelta={TextDelta(Text(before, "user_message_chunk"), Text(after, "user_message_chunk"))} " +
            $"staleEmpty={staleEmpty} peer={Peer(before)}/{Peer(after)} " +
            $"messages={CompareIds(before, after, "messageId")} tools={CompareIds(before, after, "toolCallId")} " +
            $"steer={Steers(before)}/{Steers(after)}");
    }

    // Compare the retained reference to native replay without exporting either text.
    internal static string TextDelta(string reference, string native)
    {
        if (reference == native) return "same";
        if (reference.Length == 0) return "native-only";
        if (native.Length == 0) return "reference-only";
        if (native.EndsWith(reference, StringComparison.Ordinal)) return "reference-suffix";
        if (reference.EndsWith(native, StringComparison.Ordinal)) return "native-suffix";
        if (native.StartsWith(reference, StringComparison.Ordinal)) return "reference-prefix";
        if (reference.StartsWith(native, StringComparison.Ordinal)) return "native-prefix";
        if (reference.ReplaceLineEndings() == native.ReplaceLineEndings()) return "line-endings";
        var start = 0;
        var end = 0;
        var limit = Math.Min(reference.Length, native.Length);
        while (start < limit && reference[start] == native[start]) start++;
        while (end < limit - start && reference[^(end + 1)] == native[^(end + 1)]) end++;
        if (start + end == limit) return reference.Length < native.Length ? "native-extra" : "reference-extra";
        return "other";
    }

    [TestMethod]
    public void TextDeltaDistinguishesTheDirectionOfLoss()
    {
        Assert.AreEqual("reference-suffix", TextDelta("b", "ab"));
        Assert.AreEqual("native-prefix", TextDelta("ab", "a"));
        Assert.AreEqual("native-extra", TextDelta("abcd", "abXcd"));
        Assert.AreEqual("reference-extra", TextDelta("abXcd", "abcd"));
        Assert.AreEqual("other", TextDelta("abXcd", "abYcd"));
        Assert.AreEqual("reference-only", TextDelta("abc", ""));
    }

    // Diagnostic only. Never infer identity, deduplicate a submission or modify replay from text.
    static string InputDifference(List<JsonNode> before, List<JsonNode> after)
    {
        static (string Text, string? Origin, bool Steer)[] Inputs(List<JsonNode> rows) => rows
            .Where(r => (string?)r["sessionUpdate"] == "user_message_chunk" &&
                r["content"] is JsonObject c && (string?)c["type"] == "text" && (string?)c["text"] is { Length: > 0 })
            .Select(r => ((string)r["content"]!["text"]!, (string?)r["_meta"]?[GorynychProtocol.MetaOrigin],
                (bool?)r["_meta"]?[GorynychProtocol.MetaSteered] == true)).ToArray();

        var a = Inputs(before);
        var b = Inputs(after);
        var left = a.Select(x => x.Text).ToArray();
        var right = b.Select(x => x.Text).ToArray();
        if (left.SequenceEqual(right)) return "same";
        if (left.Length > 0 && right.Length > left.Length && right.TakeLast(left.Length).SequenceEqual(left))
            return "suffix";

        var flags = new SortedSet<string>(StringComparer.Ordinal);
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            if (i < a.Length && j < b.Length && left[i] == right[j]) { i++; j++; }
            else if (j < b.Length && right[j].StartsWith("<task-notification", StringComparison.Ordinal))
            {
                flags.Add("notification");
                j++;
            }
            else if (i < a.Length && a[i].Origin == "spawn" && j + 1 < b.Length &&
                left[i] == right[j] + "\n\n" + right[j + 1])
            {
                flags.Add("spawn");
                i++;
                j += 2;
            }
            else if (i + 1 < a.Length && j < b.Length && right[j] == left[i] + "\n\n" + left[i + 1])
            {
                flags.Add("join");
                i += 2;
                j++;
            }
            else if (i < a.Length && (a[i].Steer || a[i].Origin is "peer" or "report" || left[i].StartsWith('/')))
            {
                flags.Add(a[i].Steer ? "steer" : a[i].Origin is "peer" or "report" ? "service" : "slash");
                i++;
            }
            else return "other";
        }
        return string.Join("/", flags);
    }

    [TestMethod]
    public void TextDiagnosticsKeepOrderAndDistinguishSplitsFromMissingInputs()
    {
        var spawn = Input("left\n\nright");
        spawn["_meta"] = new JsonObject { [GorynychProtocol.MetaOrigin] = "spawn" };
        Assert.AreEqual("spawn", InputDifference([spawn], [Input("left"), Input("right")]));
        Assert.AreEqual("join", InputDifference([Input("left"), Input("right")], [spawn]));
        Assert.AreEqual("suffix", InputDifference([Input("right")], [Input("left"), Input("right")]));
        Assert.AreEqual("other", InputDifference([Input("a"), Input("a")], [Input("a")]));
        Assert.AreEqual("other", InputDifference([Input("a"), Input("b")], [Input("b"), Input("a")]));
        var steer = Input("extra");
        steer["_meta"] = new JsonObject { [GorynychProtocol.MetaSteered] = true };
        Assert.AreEqual("notification/steer", InputDifference([Input("a"), steer],
            [Input("a"), Input("<task-notification>")]));
    }
}
