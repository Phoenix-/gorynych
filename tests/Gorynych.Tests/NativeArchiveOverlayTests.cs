using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class NativeArchiveOverlayTests
{
    const string Codex = "codex-acp", Claude = "claude-acp";

    [TestMethod]
    public void ReadsAreLazyAndIndependentOfBothDatabases()
    {
        var dir = Path.Combine(TestDirs.New(), "native-archive");
        var overlay = new NativeArchiveOverlay(dir);
        Assert.IsFalse(overlay.IsArchived(Codex, "A"));
        Assert.IsFalse(overlay.SetArchived(Claude, "A", false));
        Assert.IsFalse(Directory.Exists(dir));
        Assert.IsTrue(overlay.SetArchived(Codex, "A", true));
        Assert.IsFalse(overlay.SetArchived(Codex, "A", true));
        Assert.IsFalse(overlay.IsArchived(Claude, "A"));
        Assert.IsFalse(overlay.IsArchived(Codex, "a"));
        Assert.IsTrue(overlay.SetArchived(Claude, "A", true));
        var reopened = new NativeArchiveOverlay(dir);
        Assert.IsTrue(reopened.IsArchived(Codex, "A"));
        Assert.IsTrue(reopened.IsArchived(Claude, "A"));
        Assert.IsTrue(reopened.SetArchived(Codex, "A", false));
        var restored = new NativeArchiveOverlay(dir);
        Assert.IsFalse(restored.IsArchived(Codex, "A"));
        Assert.IsTrue(restored.IsArchived(Claude, "A"));
        Assert.AreEqual(0, Directory.GetFiles(dir, "*.db*").Length);
    }

    [TestMethod]
    public void RefusesStaleWriterAndDoesNotPublishFailedCommit()
    {
        var dir = TestDirs.New();
        var current = new NativeArchiveOverlay(dir);
        var stale = new NativeArchiveOverlay(dir);
        current.SetArchived(Codex, "A", true);
        Assert.ThrowsExactly<IOException>(() => stale.SetArchived(Claude, "B", true));
        Assert.IsFalse(stale.IsArchived(Claude, "B"));
        using (var lease = new FileStream(Path.Combine(dir, "archive.json.lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Throws<IOException>(() => current.SetArchived(Codex, "A", false));
        Assert.IsTrue(current.IsArchived(Codex, "A"));
        Assert.IsTrue(new NativeArchiveOverlay(dir).IsArchived(Codex, "A"));
    }

    [TestMethod]
    [DataRow("""{"version":1,"roots":[["codex-acp","a"],["codex-acp","a"]]}""")]
    [DataRow("""{"version":2,"roots":[]}""")]
    [DataRow("""{"version":1,"roots":[],"roots":[]}""")]
    [DataRow("""{"version":1,"roots":[["codex","x"]]}""")]
    [DataRow("""{"version":1,"roots":[["claude-acp"," "]]}""")]
    [DataRow("""{"version":1,"roots":[["codex-acp","ok",1]]}""")]
    [DataRow("""{"version":1,"roots":["bad"]}""")]
    [DataRow("{")]
    public void APartialOrAmbiguousCopyIsNeverSilentlyCleared(string contents)
    {
        var dir = TestDirs.New();
        var path = Path.Combine(dir, "archive.json");
        File.WriteAllText(path, contents);
        Assert.ThrowsExactly<InvalidDataException>(() => new NativeArchiveOverlay(dir));
        Assert.AreEqual(contents, File.ReadAllText(path));
    }
}
