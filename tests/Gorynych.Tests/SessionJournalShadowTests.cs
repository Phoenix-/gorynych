using System.Text.Json.Nodes;
using Gorynych.Service;
using Status = Gorynych.Service.SessionJournal.ShadowStatus;

namespace Gorynych.Tests;

[TestClass]
public sealed class SessionJournalShadowTests
{
    static (string Primary, string Shadow) Paths()
    {
        var root = TestDirs.New();
        return (Path.Combine(Directory.CreateDirectory(Path.Combine(root, "journal")).FullName, "session.jsonl"),
            Path.Combine(root, "journal-shadow", "session.jsonl"));
    }

    static JsonObject Chunk(string id, string text = "text") => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    static JsonNode[] Rows(string path) => File.ReadLines(path).Where(line => line.Length != 0)
        .Select(line => JsonNode.Parse(line)!).ToArray();

    [TestMethod]
    public void PendingCheckpointInvalidatesWarmWriterEvenWithUnchangedTimestamp()
    {
        var (primary, shadow) = Paths();
        var writer = new SessionJournal(primary, 100, writeV2Records: false);
        writer.EnableShadow(shadow);
        writer.Append(Chunk("first"));
        var state = shadow + ".shadow-state";
        var stamp = File.GetLastWriteTimeUtc(state);
        File.WriteAllText(state, "pending\n");
        File.SetLastWriteTimeUtc(state, stamp);
        writer.Append(Chunk("next"));
        Assert.AreEqual(2, Rows(primary).Length);
        Assert.AreEqual(1, Rows(shadow).Length);
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));
    }

    [TestMethod]
    public void WarmWriterResumesAfterAnotherInstanceCommits()
    {
        var (primary, shadow) = Paths();
        var first = new SessionJournal(primary, 100, writeV2Records: false);
        var second = new SessionJournal(primary, 100, writeV2Records: false);
        first.EnableShadow(shadow);
        second.EnableShadow(shadow);
        first.Append(Chunk("first"));
        second.Append(Chunk("other"));
        first.Append(Chunk("again"));
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primary, shadow));
        Assert.AreEqual(3, Rows(shadow).Length);
        Assert.IsTrue(JournalComparison.Compare(first, new SessionJournal(shadow, 100)).Equivalent);
    }

    [TestMethod]
    [DataRow("response")]
    [DataRow("recovered")]
    public void SeedPreservesPrimaryBytesAndNewRowsCarryInsertionEvidence(string evidence)
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.Append(Chunk("legacy"));
        var before = File.ReadAllBytes(primary);

        journal.EnableShadow(shadow);
        Assert.AreEqual(Status.Uninitialized, SessionJournal.CheckShadow(primary, shadow));
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(shadow)));
        var inserted = Chunk("steer");
        inserted["_meta"] = new JsonObject { ["gorynych/steered"] = true };
        var details = new JournalUpdateFormat.InsertionDetails(
            evidence == "response" ? JournalUpdateFormat.InsertionEvidence.Response : JournalUpdateFormat.InsertionEvidence.Recovered,
            "key");
        journal.AppendMany([inserted], details);

        CollectionAssert.AreEqual(before, File.ReadAllBytes(shadow)[..before.Length]);
        var primaryRows = Rows(primary);
        var shadowRows = Rows(shadow);
        Assert.IsTrue(primaryRows.All(row => row[JournalUpdateFormat.Marker] is null));
        var marker = shadowRows[1][JournalUpdateFormat.Marker]!;
        Assert.AreEqual(2, (int?)marker["version"]);
        Assert.AreEqual(evidence, (string?)marker["insertion"]?["evidence"]);
        Assert.AreEqual("key", (string?)marker["insertion"]?["idempotencyKey"]);
        CollectionAssert.AreEqual(primaryRows.Select(SessionJournal.PositionOf).ToArray(),
            shadowRows.Select(SessionJournal.PositionOf).ToArray());
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primary, shadow));

        var restarted = new SessionJournal(primary, 100, writeV2Records: false);
        restarted.EnableShadow(shadow);
        restarted.Append(Chunk("next"));
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primary, shadow));
        Assert.AreEqual(3L, SessionJournal.PositionOf(Rows(shadow)[^1]));
    }

    [TestMethod]
    public void ShadowCompactsAgainstItsOwnByteBudgetAndKeepsPrimaryPositions()
    {
        var (primary, shadow) = Paths();
        var text = new string('x', 500);
        var sample = Path.Combine(Path.GetDirectoryName(primary)!, "sample.jsonl");
        new SessionJournal(sample, 100, writeV2Records: false).AppendMany([Chunk("one", text), Chunk("two", text)]);
        var journal = new SessionJournal(primary, 100, writeV2Records: false, maxJournalBytes: new FileInfo(sample).Length);
        journal.EnableShadow(shadow);
        journal.AppendMany([Chunk("one", text), Chunk("two", text)]);

        Assert.AreEqual(2, Rows(primary).Length);
        Assert.AreEqual(2L, SessionJournal.PositionOf(Rows(shadow).Single()));
        Assert.IsFalse(journal.Trimmed);
        Assert.IsTrue(new SessionJournal(shadow, 100).Trimmed);
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primary, shadow));

        var now = DateTimeOffset.UtcNow;
        journal.Replace([], now, mark: null, trimmed: false);
        journal.Append(Chunk("after-empty"));
        Assert.AreEqual(3L, SessionJournal.PositionOf(Rows(primary).Single()));
        Assert.AreEqual(3L, SessionJournal.PositionOf(Rows(shadow).Single()));
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primary, shadow));
    }

    [TestMethod]
    public void ReplaceRetainsItsOwnBackupAndMirrorsTrimAndDeletion()
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.EnableShadow(shadow);
        journal.MarkTrimmed();
        Assert.IsTrue(new SessionJournal(shadow, 100).Trimmed);
        journal.Append(Chunk("before"));

        journal.Replace([Chunk("import")], DateTimeOffset.UtcNow, "native", trimmed: false);
        var mirror = new SessionJournal(shadow, 100);
        Assert.AreEqual(2L, mirror.LastPosition);
        Assert.IsFalse(mirror.Trimmed);
        Assert.IsFalse(journal.Trimmed);
        Assert.AreEqual("native", journal.NativeMark);
        Assert.IsNotNull(Rows(mirror.KeptHistories().Single()).Single()[JournalUpdateFormat.Marker]);

        // A consumer with shadow writing disabled can still purge its retained transcript.
        File.Copy(shadow, shadow + ".tmp");
        var interrupted = $"{shadow}.{Guid.NewGuid():N}.tmp";
        File.Copy(shadow, interrupted);
        new SessionJournal(primary, 100, writeV2Records: false).Delete(shadow);
        Assert.IsFalse(File.Exists(primary));
        Assert.IsFalse(File.Exists(shadow));
        Assert.IsFalse(File.Exists(shadow + ".tmp"));
        Assert.IsFalse(File.Exists(interrupted));
        Assert.IsEmpty(mirror.KeptHistories());
        Assert.AreEqual(Status.Uninitialized, SessionJournal.CheckShadow(primary, shadow));
    }

    [TestMethod]
    public void FailedShadowReplaceLeavesPrimaryCommittedAndStopsAcrossRestart()
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.EnableShadow(shadow);
        journal.Append(Chunk("before"));
        var originalShadow = File.ReadAllBytes(shadow);
        Directory.CreateDirectory(shadow + ".tmp");

        journal.Replace([Chunk("import")], DateTimeOffset.UtcNow, "native", trimmed: true);
        Assert.AreEqual("native", journal.NativeMark);
        Assert.IsTrue(journal.Trimmed);
        Assert.AreEqual(2L, SessionJournal.PositionOf(Rows(primary).Single()));
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));
        CollectionAssert.AreEqual(originalShadow, File.ReadAllBytes(shadow));
        Directory.Delete(shadow + ".tmp");

        journal.Append(Chunk("same-process"));
        var restarted = new SessionJournal(primary, 100, writeV2Records: false);
        restarted.EnableShadow(shadow);
        restarted.Append(Chunk("restarted"));
        Assert.AreEqual(4L, restarted.LastPosition);
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));
        CollectionAssert.AreEqual(originalShadow, File.ReadAllBytes(shadow));
    }

    [TestMethod]
    public void PrimaryOnlyAppendMakesAnExistingShadowLagging()
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.EnableShadow(shadow);
        journal.Append(Chunk("shadowed"));
        new SessionJournal(primary, 100, writeV2Records: false).Append(Chunk("primary-only"));
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));

        var restarted = new SessionJournal(primary, 100, writeV2Records: false);
        restarted.EnableShadow(shadow);
        restarted.Append(Chunk("after-gap"));
        Assert.AreEqual(3L, restarted.LastPosition);
        Assert.AreEqual(1L, SessionJournal.PositionOf(Rows(shadow).Single()));
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));
    }

    [TestMethod]
    public void LegacyWriterInterleavedWithPrimaryAppendLeavesShadowLagging()
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.EnableShadow(shadow);
        journal.Append(Chunk("seed"));
        journal.BeforeWrite = _ => File.AppendAllText(primary, Chunk("from-legacy-writer").ToJsonString() + "\n");

        journal.Append(Chunk("accepted"));
        Assert.AreEqual(3, Rows(primary).Length);
        Assert.AreEqual(1, Rows(shadow).Length);
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primary, shadow));
    }

    [TestMethod]
    public void CopiedCheckpointChecksLengthsTrimAndRetainedOriginalRevisions()
    {
        var (primary, shadow) = Paths();
        var journal = new SessionJournal(primary, 100, writeV2Records: false);
        journal.EnableShadow(shadow);
        journal.Append(Chunk("first"));
        journal.MarkTrimmed();

        var (primaryCopy, shadowCopy) = Paths();
        Directory.CreateDirectory(Path.GetDirectoryName(shadowCopy)!);
        File.Copy(primary, primaryCopy);
        File.Copy(shadow, shadowCopy);
        File.Copy(primary + ".trimmed", primaryCopy + ".trimmed");
        File.Copy(shadow + ".trimmed", shadowCopy + ".trimmed");
        File.Copy(shadow + ".shadow-state", shadowCopy + ".shadow-state");
        File.SetLastWriteTimeUtc(primaryCopy, DateTime.UnixEpoch);
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadow(primaryCopy, shadowCopy));
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadowCopy(primaryCopy, shadowCopy));

        var sourceRevisionDirectory = Path.Combine(Path.GetDirectoryName(primary)!, ".journal-revisions");
        var sourceRevision = Directory.GetFiles(sourceRevisionDirectory).Single();
        var copyRevisionDirectory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(primaryCopy)!, ".journal-revisions"));
        var copyRevision = Path.Combine(copyRevisionDirectory.FullName, Path.GetFileName(sourceRevision));
        File.Copy(sourceRevision, copyRevision);
        Assert.AreEqual(Status.Current, SessionJournal.CheckShadowCopy(primaryCopy, shadowCopy));
        File.WriteAllBytes(copyRevision, new byte[24]);
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadowCopy(primaryCopy, shadowCopy));
        File.Delete(copyRevision);

        File.Delete(shadowCopy + ".trimmed");
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadowCopy(primaryCopy, shadowCopy));
        File.Copy(shadow + ".trimmed", shadowCopy + ".trimmed");
        File.AppendAllText(shadowCopy, "\n");
        Assert.AreEqual(Status.Lagging, SessionJournal.CheckShadowCopy(primaryCopy, shadowCopy));
    }

    [TestMethod]
    public void ConcurrentWritersSharePrimaryThenShadowLockOrder()
    {
        var (primary, shadow) = Paths();
        var primaryDirectory = Path.GetDirectoryName(primary)!;
        var shadowDirectory = Path.GetDirectoryName(shadow)!;
        Parallel.For(0, 64, i =>
        {
            // Pairs of writers share a journal; all pairs share the striped lock directories.
            var file = $"session-{i % 32}.jsonl";
            var primaryPath = Path.Combine(primaryDirectory, file);
            var shadowPath = Path.Combine(shadowDirectory, file);
            var journal = new SessionJournal(primaryPath, 100, writeV2Records: false);
            journal.EnableShadow(shadowPath);
            journal.Append(Chunk($"input-{i}"));
        });
        for (var i = 0; i < 32; i++)
        {
            var file = $"session-{i}.jsonl";
            var primaryPath = Path.Combine(primaryDirectory, file);
            var shadowPath = Path.Combine(shadowDirectory, file);
            Assert.AreEqual(Status.Current, SessionJournal.CheckShadow(primaryPath, shadowPath));
            CollectionAssert.AreEqual(new long[] { 1, 2 }, Rows(shadowPath).Select(SessionJournal.PositionOf).ToArray());
        }
    }
}
