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
    public async Task UnixCompactionWaitsForAnExistingSnapshotReader()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 16);
        for (var i = 0; i < 16; i++) writer.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var contention = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        writer.SharingContentionForTests = () => contention.TrySetResult();
        using var snapshot = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var append = Task.Run(() => writer.Append(new JsonObject { ["sessionUpdate"] = "plan" }));
        try { await contention.Task.WaitAsync(TimeSpan.FromSeconds(10)); Assert.IsFalse(append.IsCompleted); }
        finally { snapshot.Dispose(); }
        await append.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(17, new SessionJournal(path, 16).LastPosition);
    }

    [TestMethod]
    public async Task UnixSnapshotWaitsForAnExclusiveJournalGuard()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        new SessionJournal(path, 100).Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var reader = new SessionJournal(path, 100);
        var contention = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.SharingContentionForTests = () => contention.TrySetResult();
        using var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var read = Task.Run(reader.ReadAll);
        try { await contention.Task.WaitAsync(TimeSpan.FromSeconds(10)); Assert.IsFalse(read.IsCompleted); }
        finally { guard.Dispose(); }
        Assert.AreEqual(1, (await read.WaitAsync(TimeSpan.FromSeconds(10))).Count);
    }

    static JsonObject Media(string id, string type = "image") => new()
    {
        ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
        ["content"] = new JsonObject { ["type"] = type, ["mimeType"] = type == "image" ? "image/png" : "audio/wav",
            ["data"] = Convert.ToBase64String(new byte[768]) },
    };

    [TestMethod]
    public void ByteBudgetEvictsOldestMediaAndReplaysPlaceholders()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 2600);
        var text = new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "text",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "keep this" } };
        var first = Media("first");
        journal.AppendMany([text, first, Media("second"), Media("sound", "audio"), Media("newest")]);
        Assert.AreEqual("image", (string?)first["content"]?["type"], "live input must remain unchanged");
        Assert.IsTrue(new FileInfo(path).Length <= 2600, "the journal must fit the byte budget");
        var replay = new SessionJournal(path, 100, maxBytes: 2600).ReadAll();
        Assert.AreEqual(5, replay.Count);
        Assert.AreEqual("keep this", (string?)replay[0]["content"]?["text"]);
        Assert.AreEqual("text", (string?)replay[1]["content"]?["type"]);
        StringAssert.Contains((string)replay[1]["content"]!["text"]!, "[image image/png,");
        StringAssert.Contains((string)replay[1]["content"]!["text"]!, "removed from history");
        Assert.AreEqual("image", (string?)replay[^1]["content"]?["type"], "newest media stays");
        var types = replay.Skip(1).Select(x => (string?)x["content"]?["type"]).ToArray();
        var firstKept = Array.FindIndex(types, x => x is "image" or "audio");
        Assert.IsTrue(firstKept > 0);
        Assert.IsTrue(types.Take(firstKept).All(x => x == "text"));
        Assert.IsTrue(types.Skip(firstKept).All(x => x is "image" or "audio"));
        CollectionAssert.AreEqual(new long[] { 1, 2, 3, 4, 5 }, replay.Select(SessionJournal.PositionOf).ToArray());
        var resumed = new SessionJournal(path, 100).ReadAfter(0);
        Assert.AreEqual("text", (string?)resumed[1]["content"]?["type"]);
        StringAssert.Contains((string)resumed[1]["content"]!["text"]!, "removed from history");
    }

    [TestMethod]
    [DataRow(false, 1500)]
    [DataRow(true, 1600)]
    public void ByteBudgetEvictsOldAudioAsATextPlaceholder(bool writeV2Records, int budget)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records, maxBytes: budget);
        journal.AppendMany([Media("old-audio", "audio"), Media("new-image")]);
        var replay = journal.ReadAll();
        Assert.AreEqual("text", (string?)replay[0]["content"]?["type"]);
        StringAssert.Contains((string)replay[0]["content"]!["text"]!, "[audio audio/wav,");
        Assert.AreEqual("image", (string?)replay[1]["content"]?["type"]);
        Assert.IsTrue(new FileInfo(path).Length <= budget);
    }

    [TestMethod]
    [DataRow(false, 512)]
    [DataRow(true, 600)]
    public void ByteBudgetEvictsEvenATinyOlderImageBeforeANewerOne(bool writeV2Records, int budget)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records, maxBytes: budget);
        var tiny = Media("tiny"); tiny["content"]!["data"] = "AA==";
        journal.AppendMany([tiny, Media("new")]);
        var replay = journal.ReadAll();
        Assert.AreEqual("text", (string?)replay[0]["content"]?["type"]);
        Assert.AreEqual("text", (string?)replay[1]["content"]?["type"]);
        Assert.IsTrue(new FileInfo(path).Length <= budget);
    }

    [TestMethod]
    public void ByteBudgetEvictsNestedToolMediaWithoutChangingRawInput()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 1200);
        var media = Media("media")["content"]!.DeepClone();
        journal.Append(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "tool", ["title"] = "example",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = media }),
            ["rawInput"] = new JsonObject { ["type"] = "image", ["data"] = "leave this" } });
        journal.Append(Media("newest"));
        var replay = journal.ReadAll();
        Assert.AreEqual("text", (string?)replay[0]["content"]?[0]?["content"]?["type"]);
        Assert.AreEqual("leave this", (string?)replay[0]["rawInput"]?["data"]);
    }

    [TestMethod]
    public void ByteBudgetPreservesTextAndNonContentMetadataEvenWhenTooLarge()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 512);
        var longText = new string('x', 1000);
        journal.Append(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = longText,
            ["content"] = new JsonObject { ["type"] = "image", ["data"] = new string('A', 1000) } },
            ["_meta"] = new JsonObject { ["value"] = "keep" } });
        journal.Append(new JsonObject { ["sessionUpdate"] = "tool_call", ["rawInput"] = new JsonObject { ["type"] = "image", ["data"] = "not content" } });
        var replay = journal.ReadAll();
        Assert.AreEqual(longText, (string?)replay[0]["content"]?["text"]);
        Assert.AreEqual("image", (string?)replay[0]["content"]?["content"]?["type"], "unknown fields on text are not ACP media");
        Assert.AreEqual("not content", (string?)replay[1]["rawInput"]?["data"]);
        Assert.IsTrue(new FileInfo(path).Length > 512, "non-media data is not dropped to enforce the target");
    }

    [TestMethod]
    public void ReplacedHistoryAlsoEvictsMedia()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 1500);
        journal.Replace([Media("old"), Media("new")], DateTimeOffset.UtcNow, null, false);
        var replay = new SessionJournal(path, 100).ReadAll();
        Assert.AreEqual("text", (string?)replay[0]["content"]?["type"]);
        Assert.AreEqual("image", (string?)replay[1]["content"]?["type"]);
        Assert.IsTrue(new FileInfo(path).Length <= 1500);
    }

    [TestMethod]
    public void MediaEvictionDoesNotOverwriteAnOlderWritersAppend()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100, maxBytes: 1400);
        writer.Append(Media("first"));
        writer.BeforeWrite = _ => File.AppendAllText(path,
            "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"}}\n", new UTF8Encoding(false));
        Assert.ThrowsExactly<IOException>(() => writer.Append(Media("next")));
        CollectionAssert.AreEqual(new long[] { 1, 2 }, new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    [DataRow(false, 10000)]
    [DataRow(true, 11500)]
    public async Task ReaderSurvivesConcurrentMediaEviction(bool writeV2Records, int budget)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100, writeV2Records, maxBytes: budget);
        var reader = new SessionJournal(path, 100, writeV2Records, maxBytes: budget);
        var writing = Task.Run(() => { for (var i = 0; i < 35; i++) writer.Append(Media($"m{i}")); });
        while (!writing.IsCompleted)
        {
            var positions = reader.ReadAll().Select(SessionJournal.PositionOf).ToArray();
            Assert.IsTrue(positions.SequenceEqual(positions.Order()));
            Assert.AreEqual(positions.Length, positions.Distinct().Count());
            await Task.Yield();
        }
        await writing.WaitAsync(TimeSpan.FromSeconds(30));
        var final = reader.ReadAll();
        Assert.AreEqual(35, final.Count);
        Assert.AreEqual("text", (string?)final[0]["content"]?["type"]);
        Assert.AreEqual("image", (string?)final[^1]["content"]?["type"]);
        Assert.IsTrue(new FileInfo(path).Length <= budget);
    }

    [TestMethod]
    public void FirstBatchOverTheLimitIsCompacted()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 16);
        var entries = Enumerable.Range(1, 17).Select(_ => (JsonNode)new JsonObject { ["sessionUpdate"] = "plan" }).ToArray();
        journal.AppendMany(entries);
        Assert.IsTrue(journal.Trimmed);
        Assert.AreEqual(12, journal.ReadAll().Count);
        CollectionAssert.AreEqual(Enumerable.Range(6, 12).Select(i => (long)i).ToArray(),
            new SessionJournal(path, 16).ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void CompactionDoesNotOverwriteAnOlderWritersCompletedAppend()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 1);
        for (var i = 0; i < 16; i++) journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        journal.BeforeWrite = _ => File.AppendAllText(path,
            "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"17\"}}\n", new UTF8Encoding(false));
        Assert.ThrowsExactly<IOException>(() => journal.Append(new JsonObject { ["sessionUpdate"] = "plan" }));
        CollectionAssert.AreEqual(Enumerable.Range(1, 17).Select(i => (long)i).ToArray(), new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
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
        JsonObject Entry(int seq) => new() { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m",
            ["_meta"] = new JsonObject { [Gorynych.Acp.Hosting.GorynychProtocol.MetaHostSeq] = $"host/{seq}" } };
        writer.Append(Entry(1));
        Assert.AreEqual(1, reader.LastHostSeq("host"));
        var before = new FileInfo(path); var length = before.Length; var timestamp = before.LastWriteTimeUtc;
        writer.Replace([Entry(2)], DateTimeOffset.UtcNow, null, false);
        Assert.AreEqual(length, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.AreEqual(timestamp, File.GetLastWriteTimeUtc(path));
        Assert.AreEqual(2, reader.LastHostSeq("host"));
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
            Assert.AreEqual(2, reader.LastPosition, "guarded recovery must re-read after the old writer completes");
            var result = reader.ReadAll();
            CollectionAssert.AreEqual(new long[] { 1, 2 }, result.Select(SessionJournal.PositionOf).ToArray());
            CollectionAssert.AreEqual(new long[] { 1, 2 }, new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
        }
        finally { writer.Dispose(); }
    }

    [TestMethod]
    public void CollidingJournalDoesNotInvalidateAnUnchangedCachedJournal()
    {
        var dir = TestDirs.New();
        var first = new SessionJournal(Path.Combine(dir, "first.jsonl"), 100);
        var lockField = typeof(SessionJournal).GetField("lockPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var lockPath = (string)lockField.GetValue(first)!;
        SessionJournal? second = null;
        for (var i = 0; i < 10000; i++)
        {
            var candidate = new SessionJournal(Path.Combine(dir, $"other-{i}.jsonl"), 100);
            if ((string)lockField.GetValue(candidate)! == lockPath) { second = candidate; break; }
        }
        Assert.IsNotNull(second);
        first.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var reads = 0; first.AfterReadForTests = () => reads++;
        second.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        first.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        Assert.AreEqual(0, reads, "another journal in the same lock slot must not invalidate this cache");
        Assert.AreEqual(2, first.ReadAll().Count);
    }

    [TestMethod]
    public void LegacyGlobalRevisionAndAppendAreObserved()
    {
        var dir = TestDirs.New(); var path = Path.Combine(dir, "journal.jsonl");
        var writer = new SessionJournal(path, 100); var reader = new SessionJournal(path, 100);
        writer.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        Assert.AreEqual(1, reader.ReadAll().Count);
        var lockField = typeof(SessionJournal).GetField("lockPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var lockFile = (string)lockField.GetValue(writer)! + ".lock";
        // The earlier build increments only the stripe and appends without a per-journal revision.
        using (var legacy = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            legacy.SetLength(8);
            File.AppendAllText(path, "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"}}\n", new UTF8Encoding(false));
        }
        var reads = 0; reader.AfterReadForTests = () => reads++;
        Assert.AreEqual(2, reader.ReadAll().Count);
        Assert.AreEqual(1, reads, "a legacy append changes file metadata and invalidates the cached snapshot");
        writer.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, reader.ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void DeletedAndRecreatedJournalInvalidatesCachedReader()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100); var reader = new SessionJournal(path, 100);
        JsonObject Entry(int seq) => new() { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m",
            ["_meta"] = new JsonObject { [Gorynych.Acp.Hosting.GorynychProtocol.MetaHostSeq] = $"host/{seq}" } };
        writer.Append(Entry(1));
        Assert.AreEqual(1, reader.LastHostSeq("host"));
        var original = new FileInfo(path); var length = original.Length; var timestamp = original.LastWriteTimeUtc;
        writer.Delete();
        new SessionJournal(path, 100).Append(Entry(2));
        Assert.AreEqual(length, new FileInfo(path).Length);
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.AreEqual(2, reader.LastHostSeq("host"));
    }

    [TestMethod]
    public async Task WindowsSnapshotRetriesSharingWithoutWaitingForJournalLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100);
        writer.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var field = typeof(SessionJournal).GetField("lockPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        using var stripe = Gorynych.Acp.Hosting.SharedFileLock.Acquire((string)field.GetValue(writer)!);
        var reader = new SessionJournal(path, 100);
        var contention = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.SharingContentionForTests = () => contention.TrySetResult();

        Task<List<JsonNode>> reading;
        using (var replacement = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            reading = Task.Run(reader.ReadAll);
            await contention.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // The replacement released its file handle, but a writer still owns the stripe.
        Assert.AreEqual(1, (await reading.WaitAsync(TimeSpan.FromSeconds(10))).Count);
    }

    [TestMethod]
    public async Task OrdinaryReplayDoesNotWaitForJournalLock()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100);
        writer.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var field = typeof(SessionJournal).GetField("lockPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        using var held = Gorynych.Acp.Hosting.SharedFileLock.Acquire((string)field.GetValue(writer)!);
        var reader = new SessionJournal(path, 100);
        var rows = await Task.Run(reader.ReadAll).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(1, rows.Count);
    }

    [TestMethod]
    public void EvictionOnlyTouchesKnownContentBlocksAndToleratesMalformedTypes()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 512);
        var extension = new JsonObject { ["sessionUpdate"] = "custom_extension", ["content"] = new JsonObject { ["type"] = "image", ["data"] = new string('A', 1000) } };
        var malformed = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = 123, ["data"] = "preserve" } };
        var tool = new JsonObject { ["sessionUpdate"] = "tool_call_update", ["content"] = new JsonArray(
            new JsonObject { ["type"] = 7, ["content"] = Media("x")["content"]!.DeepClone() },
            new JsonObject { ["type"] = "content", ["content"] = Media("y")["content"]!.DeepClone() }) };
        journal.AppendMany([extension, malformed, tool]);
        var rows = journal.ReadAll();
        Assert.AreEqual("image", (string?)rows[0]["content"]?["type"]);
        Assert.AreEqual(123, (int?)rows[1]["content"]?["type"]);
        Assert.AreEqual("image", (string?)rows[2]["content"]?[0]?["content"]?["type"]);
        Assert.AreEqual("text", (string?)rows[2]["content"]?[1]?["content"]?["type"]);
        Assert.AreEqual(3, journal.LastPosition);
    }

    [TestMethod]
    public void FailedAppendInvalidatesTheMutatedCache()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100);
        journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        journal.BeforeWrite = _ => throw new InvalidOperationException("injected");
        Assert.ThrowsExactly<InvalidOperationException>(() => journal.Append(new JsonObject { ["sessionUpdate"] = "plan" }));
        journal.BeforeWrite = null;
        Assert.AreEqual(1, journal.LastPosition);
        journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        CollectionAssert.AreEqual(new long[] { 1, 2 }, journal.ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void OversizedNonMediaJournalDoesNotRescanOnEachAppend()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 1000, maxBytes: 512);
        journal.Append(new JsonObject { ["sessionUpdate"] = "tool_call", ["rawInput"] = new string('x', 2000) });
        var scans = 0; journal.MediaScanForTests = () => scans++;
        for (var i = 0; i < 20; i++) journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        Assert.AreEqual(0, scans);
        new SessionJournal(path, 1000, maxBytes: long.MaxValue).Append(Media("external"));
        journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        Assert.AreEqual(1, scans, "media introduced by another writer must be detected");
        Assert.AreEqual("text", (string?)journal.ReadAll().Single(x => (string?)x["messageId"] == "external")["content"]?["type"]);
    }

    [TestMethod]
    public void PlaceholderPreservesUriAndIsNotMergedDuringCountCompaction()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 16, maxBytes: 1600);
        for (var i = 0; i < 6; i++) journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        JsonObject Text(string text) => new() { ["sessionUpdate"] = "user_message_chunk", ["messageId"] = "same", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } };
        journal.Append(Text("before"));
        var image = Media("same"); image["content"]!["uri"] = "file:///attachment.png";
        journal.Append(image); journal.Append(Text("after")); journal.Append(Media("newest"));
        for (var i = 0; i < 7; i++) journal.Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var same = journal.ReadAll().Where(x => (string?)x["messageId"] == "same").ToArray();
        Assert.AreEqual(3, same.Length);
        Assert.AreEqual("before", (string?)same[0]["content"]?["text"]);
        Assert.AreEqual("file:///attachment.png", (string?)same[1]["content"]?["_meta"]?["gorynych/originalUri"]);
        Assert.AreEqual("after", (string?)same[2]["content"]?["text"]);
    }

    [TestMethod]
    public void ReplaceDoesNotLoseAnOldWriterAfterItsSnapshot()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        new SessionJournal(path, 100).Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var replacer = new SessionJournal(path, 100);
        replacer.AfterReadForTests = () => { replacer.AfterReadForTests = null; File.AppendAllText(path, "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"2\"}}\n", new UTF8Encoding(false)); };
        Assert.ThrowsExactly<IOException>(() => replacer.Replace([new JsonObject { ["sessionUpdate"] = "plan" }], DateTimeOffset.UtcNow, null, false));
        CollectionAssert.AreEqual(new long[] { 1, 2 }, new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    public void ReplaceHoldsTheGuardAcrossBackupAndRewrite()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        new SessionJournal(path, 100).Append(new JsonObject { ["sessionUpdate"] = "plan" });
        var replacer = new SessionJournal(path, 100);
        var blocked = false;
        replacer.AfterReplaceBackupForTests = () => { try { File.AppendAllText(path, "old writer\n", new UTF8Encoding(false)); } catch (IOException) { blocked = true; } };
        replacer.Replace([new JsonObject { ["sessionUpdate"] = "plan" }], DateTimeOffset.UtcNow, null, false);
        Assert.IsTrue(blocked, "an old-style writer must not append between backup and replacement");
        Assert.AreEqual(1, new SessionJournal(path, 100).ReadAll().Count);
    }

    [TestMethod]
    [DataRow("session_message")]
    [DataRow("session_message_chunk")]
    [DataRow("compaction_update")]
    [DataRow("compaction_summary_chunk")]
    public void ByteBudgetIncludesChildMessagesAndCompactionSummaries(string kind)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, maxBytes: 800);
        var image = Media("image")["content"]!.DeepClone();
        var update = new JsonObject { ["sessionUpdate"] = kind, ["messageId"] = "child-message" };
        if (kind is "session_message" or "compaction_update")
        {
            var field = kind == "session_message" ? "content" : "summary";
            update[field] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "before" }, image,
                new JsonObject { ["type"] = "text", ["text"] = "after" });
        }
        else update["content"] = image;
        journal.Append(update);
        var row = new SessionJournal(path, 100).ReadAll().Single();
        var media = kind switch { "session_message" => row["content"]?[1], "compaction_update" => row["summary"]?[1], _ => row["content"] };
        Assert.AreEqual("text", (string?)media?["type"]);
        StringAssert.Contains((string)media!["text"]!, "removed from history");
        if (kind is "session_message" or "compaction_update")
        {
            var blocks = row[kind == "session_message" ? "content" : "summary"]!;
            Assert.AreEqual("before", (string?)blocks[0]?["text"]);
            Assert.AreEqual("after", (string?)blocks[2]?["text"]);
        }
        Assert.IsTrue(new FileInfo(path).Length <= 800);
    }

    [TestMethod]
    public void ReplacePublishesANewJournalOnlyAfterTheWholeFileIsReady()
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100);
        var observed = false;
        writer.BeforeReplacePublishForTests = () =>
        {
            Assert.IsFalse(File.Exists(path));
            Assert.AreEqual(0, new SessionJournal(path, 100).ReadAll().Count);
            observed = true;
        };
        writer.Replace([new JsonObject { ["sessionUpdate"] = "plan" }, new JsonObject { ["sessionUpdate"] = "plan" }], DateTimeOffset.UtcNow, null, false);
        Assert.IsTrue(observed);
        CollectionAssert.AreEqual(new long[] { 1, 2 }, new SessionJournal(path, 100).ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ReplaceDoesNotOverwriteAnOldWriterThatCreatesTheJournalBeforePublication(bool hadTrimmed)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 16) { NativeMark = "old-mark" };
        if (hadTrimmed) File.WriteAllText(path + ".trimmed", "old-trimmed");
        writer.BeforeReplacePublishForTests = () => File.WriteAllText(path, "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"1\"}}\n", new UTF8Encoding(false));
        var entries = Enumerable.Range(0, 17).Select(_ => (JsonNode)new JsonObject { ["sessionUpdate"] = "plan" }).ToArray();
        Assert.ThrowsExactly<IOException>(() => writer.Replace(entries, DateTimeOffset.UtcNow, "new-mark", !hadTrimmed));
        Assert.AreEqual(1, new SessionJournal(path, 100).ReadAll().Count);
        Assert.AreEqual("old-mark", writer.NativeMark);
        Assert.AreEqual("old-mark", new SessionJournal(path, 100).NativeMark);
        Assert.AreEqual(hadTrimmed, File.Exists(path + ".trimmed"));
        if (hadTrimmed) Assert.AreEqual("old-trimmed", File.ReadAllText(path + ".trimmed"));
        Assert.AreEqual(0, Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Length);
    }

    static JsonObject ToolUpdate(string id, string? content, string? rawOutput, string status) 
    {
        var update = new JsonObject { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["status"] = status };
        if (content is not null)
            update["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "content",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = content },
            });
        if (rawOutput is not null)
            update["rawOutput"] = new JsonObject { ["details"] = new JsonObject { ["trace"] = rawOutput } };
        return update;
    }

    static Dictionary<string, JsonObject> ToolFinalState(IEnumerable<JsonNode> rows)
    {
        var state = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (row["toolCallId"] is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
            if (!state.TryGetValue(id, out var fields)) state[id] = fields = [];
            if (row.ContainsKey("content")) fields["content"] = row["content"]!.DeepClone();
            if (row.ContainsKey("rawOutput")) fields["rawOutput"] = row["rawOutput"]!.DeepClone();
        }
        return state;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void FirstAppendCollapsesSupersededToolSnapshotsAndKeepsPositions(bool writeV2Records)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000);
        var updates = new List<JsonObject>
        {
            new() { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t1", ["title"] = "Bash", ["status"] = "in_progress",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "start" } }),
                ["rawOutput"] = new JsonObject { ["details"] = new JsonObject { ["trace"] = "start" } } },
        };
        for (var i = 0; i < 6; i++)
            updates.Add(ToolUpdate("t1", "out-" + i, new string((char)('a' + i), 900), "in_progress"));
        updates.Add(new JsonObject { ["sessionUpdate"] = "tool_call", ["toolCallId"] = "t2", ["title"] = "Read", ["status"] = "in_progress",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "t2 content" } }) });
        updates.Add(ToolUpdate("t2", null, null, "completed"));
        writer.AppendMany(updates.ToArray());
        Assert.IsGreaterThan(5000, new FileInfo(path).Length);

        var journal = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 5000);
        var final = ToolUpdate("t1", null, null, "completed");
        journal.Append(final); // the first append on this instance compacts the oversized journal

        var rows = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 5000).ReadAll();
        Assert.AreEqual(updates.Count + 1, rows.Count);
        CollectionAssert.AreEqual(Enumerable.Range(1, rows.Count).Select(i => (long)i).ToArray(),
            rows.Select(SessionJournal.PositionOf).ToArray());
        Assert.IsLessThanOrEqualTo(5000, new FileInfo(path).Length);
        for (var i = 0; i < 6; i++)
        {
            Assert.IsFalse(rows[i].AsObject().ContainsKey("content"), $"superseded content remains on row {i}");
            Assert.IsFalse(rows[i].AsObject().ContainsKey("rawOutput"), $"superseded rawOutput remains on row {i}");
        }
        Assert.AreEqual("out-5", (string?)rows[6]["content"]?[0]?["content"]?["text"]);
        Assert.AreEqual(new string('f', 900), (string?)rows[6]["rawOutput"]?["details"]?["trace"]);
        Assert.IsTrue(rows[7].AsObject().ContainsKey("content"), "a later update that omits content does not supersede it");
        Assert.IsFalse(rows[8].AsObject().ContainsKey("content"));
        Assert.AreEqual(10, SessionJournal.PositionOf(rows[9]));
        Assert.IsFalse(rows[9].AsObject().ContainsKey("content"));
        Assert.IsFalse(rows[9].AsObject().ContainsKey("rawOutput"));

        var expected = ToolFinalState(updates.Append(final));
        var actual = ToolFinalState(rows);
        CollectionAssert.AreEquivalent(expected.Keys.ToArray(), actual.Keys.ToArray());
        foreach (var (id, fields) in expected)
        {
            Assert.IsTrue(JsonNode.DeepEquals(fields["content"], actual[id]["content"]), $"content state of {id}");
            Assert.IsTrue(JsonNode.DeepEquals(fields["rawOutput"], actual[id]["rawOutput"]), $"rawOutput state of {id}");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TotalByteCapTrimsOldestNonMediaEntriesOnFirstAppend(bool writeV2Records)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var writer = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000);
        for (var i = 0; i < 7; i++)
            writer.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "old" + i,
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = new string('x', 200) } });
        Assert.IsGreaterThan(1200, new FileInfo(path).Length);

        var journal = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 1200);
        var newest = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "newest",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "newest" } };
        journal.Append(newest); // the first append compacts the over-cap journal even without media

        var rows = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 1200).ReadAll();
        Assert.IsLessThanOrEqualTo(1200, new FileInfo(path).Length);
        Assert.IsTrue(journal.Trimmed);
        Assert.IsTrue(rows.Count >= 1 && rows.Count < 8);
        Assert.AreEqual("newest", (string?)rows[^1]["content"]?["text"]);
        Assert.AreEqual(8, SessionJournal.PositionOf(rows[^1]));
        CollectionAssert.AreEqual(rows.Select(SessionJournal.PositionOf).Order().ToArray(),
            rows.Select(SessionJournal.PositionOf).ToArray());
        var positions = rows.Select(SessionJournal.PositionOf).ToArray();
        Assert.AreEqual(positions.Length, positions.Distinct().Count());
        var after = journal.ReadAfter(1);
        CollectionAssert.AreEqual(rows.Where(row => SessionJournal.PositionOf(row) > 1).Select(SessionJournal.PositionOf).ToArray(),
            after.Select(SessionJournal.PositionOf).ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TotalByteCapKeepsTheNewestEntryEvenWhenItAloneExceedsTheLimit(bool writeV2Records)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 200);
        journal.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "big",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = new string('x', 1000) } });
        Assert.IsGreaterThan(200, new FileInfo(path).Length);
        Assert.AreEqual(1, journal.ReadAll().Count);
        Assert.IsFalse(journal.Trimmed, "keeping the newest entry drops no history");

        journal.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "small",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "ok" } });
        var rows = new SessionJournal(path, 100, writeV2Records, maxBytes: 1_000_000, maxJournalBytes: 200).ReadAll();
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual("ok", (string?)rows[0]["content"]?["text"]);
        Assert.AreEqual(2, SessionJournal.PositionOf(rows[0]));
        Assert.IsTrue(journal.Trimmed);
        Assert.IsLessThanOrEqualTo(200, new FileInfo(path).Length);
    }

    [TestMethod]
    public async Task ConcurrentLegacyAppendNeverSplitsALargeAppend()
    {
        // Windows writes one buffer in one call; .NET on Unix may split a large write, so this holds there only.
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("a single large write is atomic only on Windows");
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var journal = new SessionJournal(path, 100);
        var running = new ManualResetEventSlim();
        var legacyLines = 0;
        Task? legacy = null;
        const int size = 32 * 1024 * 1024;
        journal.BeforeWrite = updates =>
        {
            if (!updates.Any(u => (string?)u["messageId"] == "large")) return;
            legacy = Task.Run(() =>
            {
                running.Set();
                // An older writer does not take our lock; it appends once the append is underway.
                while (!File.Exists(path) || new FileInfo(path).Length < 32768) Thread.Yield();
                using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                output.Write(Encoding.UTF8.GetBytes("{\"sessionUpdate\":\"plan\",\"oldwriter\":true}\n"));
                Interlocked.Increment(ref legacyLines);
            });
            Assert.IsTrue(running.Wait(TimeSpan.FromSeconds(10)), "legacy writer running");
        };
        journal.Append(new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "large",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = new string('x', size) } });
        await legacy!.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(1, Volatile.Read(ref legacyLines));
        var parsed = File.ReadAllLines(path).Where(l => l.Length > 0)
            .Select(l => JsonNode.Parse(l)?.AsObject()).ToList();
        Assert.IsTrue(parsed.Any(r => (string?)r?["messageId"] == "large" &&
            ((string?)r["content"]?["text"])?.Length == size), "the large append is one intact line");
        Assert.IsTrue(parsed.Any(r => (bool?)r?["oldwriter"] == true), "the legacy append is one intact line");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CollapseScopesToolCallIdsPerRoutedSession(bool writeV2Records)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        JsonObject RootStart() { var row = ToolUpdate("1", "root-start", "root-trace", "in_progress"); row["sessionUpdate"] = "tool_call"; return row; }
        JsonObject ChildStart()
        {
            var row = ToolUpdate("1", "child-start", "child-start-trace", "in_progress");
            row["sessionUpdate"] = "tool_call";
            SubagentRouting.SetSession(row, "child-a");
            return row;
        }
        JsonObject ChildUpdate()
        {
            var row = ToolUpdate("1", "child-final", "child-trace", "completed");
            SubagentRouting.SetSession(row, "child-a");
            return row;
        }
        var rows = new JsonNode[]
        {
            RootStart(), ToolUpdate("1", "root-final", null, "completed"),
            ChildStart(), ChildUpdate(),
        };
        var journal = new SessionJournal(path, 100, writeV2Records);
        journal.Replace(rows, DateTimeOffset.UtcNow, null, false);
        var replay = new SessionJournal(path, 100, writeV2Records).ReadAll();

        Assert.IsFalse(replay[0].AsObject().ContainsKey("content"), "root start content is superseded by the root's later update");
        Assert.AreEqual("root-trace", (string?)replay[0]["rawOutput"]?["details"]?["trace"], "the child's rawOutput must not strip the root's");
        Assert.AreEqual("root-final", (string?)replay[1]["content"]?[0]?["content"]?["text"], "the child's content must not strip the root's");
        Assert.IsFalse(replay[2].AsObject().ContainsKey("content"));
        Assert.IsFalse(replay[2].AsObject().ContainsKey("rawOutput"));
        Assert.AreEqual("child-final", (string?)replay[3]["content"]?[0]?["content"]?["text"]);
        Assert.AreEqual("child-trace", (string?)replay[3]["rawOutput"]?["details"]?["trace"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CollapseDoesNotCarryToolCallFieldsAcrossReusedIds(bool writeV2Records)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        JsonObject Start(string content, string rawOutput)
        {
            var row = ToolUpdate("1", content, rawOutput, "in_progress");
            row["sessionUpdate"] = "tool_call";
            return row;
        }
        var rows = new JsonNode[]
        {
            Start("first-start", "first-start-trace"), ToolUpdate("1", "first-final", "first-trace", "completed"),
            Start("second-start", "second-start-trace"), ToolUpdate("1", "second-final", "second-trace", "completed"),
        };
        var journal = new SessionJournal(path, 100, writeV2Records);
        journal.Replace(rows, DateTimeOffset.UtcNow, null, false);
        var replay = new SessionJournal(path, 100, writeV2Records).ReadAll();

        Assert.IsFalse(replay[0].AsObject().ContainsKey("content"));
        Assert.IsFalse(replay[0].AsObject().ContainsKey("rawOutput"));
        Assert.AreEqual("first-final", (string?)replay[1]["content"]?[0]?["content"]?["text"]);
        Assert.AreEqual("first-trace", (string?)replay[1]["rawOutput"]?["details"]?["trace"]);
        Assert.IsFalse(replay[2].AsObject().ContainsKey("content"));
        Assert.IsFalse(replay[2].AsObject().ContainsKey("rawOutput"));
        Assert.AreEqual("second-final", (string?)replay[3]["content"]?[0]?["content"]?["text"]);
        Assert.AreEqual("second-trace", (string?)replay[3]["rawOutput"]?["details"]?["trace"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ByteTrimDoesNotOverwriteAnOlderWritersAppend(bool versioned)
    {
        var path = Path.Combine(TestDirs.New(), "journal.jsonl");
        var seed = new SessionJournal(path, 100, writeV2Records: versioned);
        JsonObject Entry(int i) => new() { ["sessionUpdate"] = "agent_message_chunk", ["messageId"] = "m" + i,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = new string('x', 150) } };
        seed.Append(Entry(1));
        seed.Append(Entry(2));
        // Set the budget to exactly two records in either format. Only the third triggers trimming.
        var budget = new FileInfo(path).Length;
        var writer = new SessionJournal(path, 100, writeV2Records: versioned, maxJournalBytes: budget);
        writer.BeforeWrite = _ => File.AppendAllText(path,
            "{\"sessionUpdate\":\"plan\",\"_meta\":{\"gorynych/position\":\"3\"}}\n", new UTF8Encoding(false));
        Assert.ThrowsExactly<IOException>(() => writer.Append(Entry(3)));
        CollectionAssert.AreEqual(new long[] { 1, 2, 3 },
            new SessionJournal(path, 100, maxJournalBytes: budget).ReadAll().Select(SessionJournal.PositionOf).ToArray());
    }

}
