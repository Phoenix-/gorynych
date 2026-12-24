using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalLabTests
{
    static Conductor Open(string root, bool shadow) => new(new ConductorOptions
    {
        DataDirectory = root, ServiceId = "journal-lab", JournalShadow = shadow,
    }, [new ScriptedAdapter("fake", (_, _, _) => throw new InvalidOperationException("No adapter expected"))]);

    static JsonObject Message(string id) => new()
    {
        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same text" }
    };

    [TestMethod]
    public async Task RemovingShadowEnablesV2WithoutPromotingOrResumingTheOldCopy()
    {
        var root = TestDirs.New();
        const string session = "cutover";
        var file = SessionJournal.FileNameFor(session);
        var primary = Path.Combine(root, "journal", file);
        var shadow = Path.Combine(root, "journal-shadow", file);
        await using (var dual = Open(root, true))
            dual.Feed(session).Journal.Append(Message("control"));
        var captured = File.ReadAllBytes(shadow);
        await using (var single = Open(root, false))
            single.Feed(session).Journal.Append(Message("versioned"));
        Assert.AreEqual(SessionJournal.ShadowStatus.Lagging, SessionJournal.CheckShadow(primary, shadow));
        await using (var resumed = Open(root, true))
            resumed.Feed(session).Journal.Append(Message("control-again"));

        CollectionAssert.AreEqual(captured, File.ReadAllBytes(shadow));
        var stored = File.ReadAllLines(primary).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        CollectionAssert.AreEqual(new[] { false, true, false },
            stored.Select(row => row.ContainsKey(JournalUpdateFormat.Marker)).ToArray());
        var replay = new SessionJournal(primary, 5000).CaptureReplay().V1().ToArray();
        CollectionAssert.AreEqual(new[] { "control", "versioned", "control-again" },
            replay.Select(row => (string)row["messageId"]!).ToArray());
        CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, replay.Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public async Task DiagnosticCopyNeverBecomesTheSourceOfLiveReads()
    {
        var root = TestDirs.New();
        const string session = "lab";
        var file = SessionJournal.FileNameFor(session);
        var primary = Path.Combine(root, "journal", file);
        var shadow = Path.Combine(root, "journal-shadow", file);
        await using (var original = Open(root, false))
            original.Feed(session).Journal.Append(Message("first"));
        Assert.IsFalse(File.Exists(shadow));

        await using (var dual = Open(root, true))
        {
            var journal = dual.Feed(session).Journal;
            journal.Append(Message("second"));
            Assert.IsFalse(JsonNode.Parse(File.ReadLines(primary).Last())!.AsObject().ContainsKey(JournalUpdateFormat.Marker));
            Assert.AreEqual(2, (int?)JsonNode.Parse(File.ReadLines(shadow).Last())![JournalUpdateFormat.Marker]?["version"]);
            Assert.AreEqual(SessionJournal.ShadowStatus.Current, SessionJournal.CheckShadow(primary, shadow));
            var comparison = JournalComparison.Compare(journal, new SessionJournal(shadow, 5000));
            Assert.IsTrue(comparison.Equivalent, comparison.Detail);
        }

        // Even after a restart, a corrupt diagnostic stream must not block opening
        // or appending to the authoritative session.
        File.AppendAllText(shadow, "{\"partial\":");
        await using var reopened = Open(root, true);
        var live = reopened.Feed(session).Journal;
        live.Append(Message("third"));
        CollectionAssert.AreEqual(new[] { "first", "second", "third" },
            live.ReadAll().Select(row => (string?)row["messageId"]).ToArray());
        Assert.AreEqual(SessionJournal.ShadowStatus.Lagging, SessionJournal.CheckShadow(primary, shadow));
    }
}
