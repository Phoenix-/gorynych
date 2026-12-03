using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionJournalConcurrencyTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReaderDoesNotRewriteAnAppendStillBeingWritten(bool legacy)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var first = "{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"first\"},\"_meta\":{\"gorynych/position\":\"1\"}}\n";
        var second = "{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"second\"},\"_meta\":{\"gorynych/position\":\"2\"}}\n";
        if (legacy) first = first.Replace(",\"_meta\":{\"gorynych/position\":\"1\"}", "");
        File.WriteAllText(path, first, new UTF8Encoding(false));
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(second);
        writer.Write(bytes.AsSpan(0, bytes.Length / 2)); writer.Flush();
        var reader = new SessionJournal(path, 100);
        Assert.AreEqual(1, reader.ReadAll().Count);
        writer.Write(bytes.AsSpan(bytes.Length / 2)); writer.Flush();
        CollectionAssert.AreEqual(new[] { "first", "second" }, reader.ReadAll().Select(x => (string?)x["content"]?["text"]).ToArray());
    }

    [TestMethod]
    public async Task IndependentWritersAndReaderKeepEveryCommittedEntry()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var first = new SessionJournal(path, 1000);
        var second = new SessionJournal(path, 1000);
        var reader = new SessionJournal(path, 1000);
        using var start = new ManualResetEventSlim();
        Task Write(SessionJournal journal, string prefix) => Task.Run(() =>
        {
            start.Wait();
            for (var i = 0; i < 100; i++)
                journal.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = prefix + i,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = prefix + i } });
        });
        var one = Write(first, "a"); var two = Write(second, "b");
        start.Set();
        while (!one.IsCompleted || !two.IsCompleted)
        {
            var snapshot = reader.ReadAll();
            var positions = snapshot.Select(SessionJournal.PositionOf).ToArray();
            Assert.AreEqual(positions.Length, positions.Distinct().Count());
            await Task.Yield();
        }
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(30));
        var entries = reader.ReadAll();
        Assert.AreEqual(200, entries.Count);
        CollectionAssert.AreEqual(Enumerable.Range(1, 200).Select(i => (long)i).ToArray(),
            entries.Select(SessionJournal.PositionOf).ToArray());
        Assert.AreEqual(200, entries.Select(e => (string?)e["messageId"]).Distinct().Count());
    }

    [TestMethod]
    public void CrashedTornTailIsRepairedBeforeTheNextAppend()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        File.WriteAllText(path, "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"1\"}}\n{\"sessionUpdate\":", new UTF8Encoding(false));
        var journal = new SessionJournal(path, 100);
        Assert.AreEqual(1, journal.ReadAll().Count);
        journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var reloaded = new SessionJournal(path, 100).ReadAll();
        CollectionAssert.AreEqual(new long[] { 1, 2 }, reloaded.Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public async Task ReaderSurvivesConcurrentCompactionAndAtomicReplacement()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 32);
        var reader = new SessionJournal(path, 32);
        var writing = Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
                writer.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m" + i,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = "line " + i } });
        });
        while (!writing.IsCompleted)
        {
            var positions = reader.ReadAll().Select(SessionJournal.PositionOf).ToArray();
            Assert.IsTrue(positions.SequenceEqual(positions.Order()));
            Assert.AreEqual(positions.Length, positions.Distinct().Count());
            await Task.Yield();
        }
        await writing.WaitAsync(TimeSpan.FromSeconds(30));
        var final = reader.ReadAll();
        Assert.AreEqual(200, SessionJournal.PositionOf(final[^1]));
        CollectionAssert.AreEqual(writer.ReadAll().Select(SessionJournal.PositionOf).ToArray(),
            final.Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void AppendAfterReadDoesNotMakeAnOldSnapshotLookCurrent()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var one = "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"1\"}}\n";
        var two = "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"}}\n";
        File.WriteAllText(path, one, new UTF8Encoding(false));
        var reader = new SessionJournal(path, 100);
        reader.AfterReadForTests = () => { reader.AfterReadForTests = null; File.AppendAllText(path, two, new UTF8Encoding(false)); };
        Assert.AreEqual(1, reader.ReadAll().Count);
        CollectionAssert.AreEqual(new long[] { 1, 2 }, reader.ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void SameSizeAndTimestampReplacementStillInvalidatesAnotherReadersCache()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100);
        var reader = new SessionJournal(path, 100);
        JsonObject Entry(string text) => new() { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } };
        writer.Append(Entry("a"));
        Assert.AreEqual("a", (string?)reader.ReadAll()[0]["content"]?["text"]);
        var before = new FileInfo(path); var length = before.Length; var timestamp = before.LastWriteTimeUtc;
        writer.Replace([Entry("b")], DateTimeOffset.UtcNow, null, false);
        Assert.AreEqual(length, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(path));
        Assert.AreEqual("b", (string?)reader.ReadAll()[0]["content"]?["text"]);
    }

    [TestMethod]
    public void CompletedTailAfterSnapshotIsNeverDiscardedByRecovery()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var one = "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"1\"}}\n";
        var two = "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"}}\n";
        File.WriteAllText(path, one, new UTF8Encoding(false));
        var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(two);
        writer.Write(bytes.AsSpan(0, bytes.Length / 2)); writer.Flush();
        try
        {
            var reader = new SessionJournal(path, 100);
            reader.AfterReadForTests = () =>
            {
                reader.AfterReadForTests = null;
                writer.Write(bytes.AsSpan(bytes.Length / 2)); writer.Flush(); writer.Dispose();
            };
            var result = reader.ReadAll();
            CollectionAssert.AreEqual(new long[] { 1, 2 }, result.Select(SessionJournal.PositionOf).ToArray());
            CollectionAssert.AreEqual(new long[] { 1, 2 }, new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
        }
        finally { writer.Dispose(); }
    }

}
