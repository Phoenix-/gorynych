using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SetupCleanupTests
{
    static string FileAt(string root, string name)
    {
        var path = Path.GetFullPath(Path.Combine(root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, name); return path;
    }

    [TestMethod]
    public void KeepsNewestSetAndSkipsLockedAndRunningFiles()
    {
        var root = TestDirs.New();
        var old = FileAt(root, "outside/tool.exe.20261201010203.old");
        var held = FileAt(root, "locked.20261201010203.old");
        var running = FileAt(root, "Gorynych.Service.20261201010203.old.exe");
        var legacy = FileAt(root, "legacy.old");
        var newest = FileAt(root, "Gorynych.Service.20261210010203.old.exe");
        var newestOther = FileAt(root, "outside/tool.exe.20261210010203.old");
        var untouched = FileAt(root, "not-old.txt");
        var oldStage = Path.Combine(root, ".gorynych-update-20261201010203");
        var newStage = Path.Combine(root, ".gorynych-update-20261210010203");
        FileAt(oldStage, "new/data.txt"); FileAt(oldStage, "plan.txt"); FileAt(newStage, "plan.txt");
        var plan = SetupCleanup.Prepare(root);
        Assert.AreEqual("20261210010203", plan.NewestStamp);
        CollectionAssert.AreEquivalent(new[] { old, held, running, legacy }, plan.Files.ToArray());
        CollectionAssert.AreEquivalent(new[] { oldStage }, plan.Directories.ToArray());
        Assert.AreEqual(3, plan.Kept);
        using var locked = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = SetupCleanup.Apply(plan, () => [new ProcessSnapshot(1, 0, "service", running, null)]);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 3 : 5, result.Deleted);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 2 : 0, result.Skipped);
        Assert.IsFalse(File.Exists(old)); Assert.IsFalse(File.Exists(legacy)); Assert.IsFalse(Directory.Exists(oldStage));
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(held)); Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(running));
        Assert.IsTrue(locked.ReadByte() >= 0, "An open holder can still read its file.");
        Assert.IsTrue(File.Exists(newest)); Assert.IsTrue(File.Exists(newestOther)); Assert.IsTrue(Directory.Exists(newStage));
        Assert.IsTrue(File.Exists(untouched));
    }

    [TestMethod]
    public void DoesNotGuessNewestWithoutStampsOrDeleteNewlyProtectedSet()
    {
        var root = TestDirs.New(); var plain = FileAt(root, "legacy.old");
        var unknown = Path.Combine(root, ".gorynych-update-unknown"); FileAt(unknown, "plan.txt");
        var noStamp = SetupCleanup.Prepare(root);
        Assert.IsNull(noStamp.NewestStamp); Assert.AreEqual(0, noStamp.Files.Count); Assert.AreEqual(2, noStamp.Kept);
        var formerOld = FileAt(root, "service.20261201010101.old");
        var middle = FileAt(root, "service.20261202010101.old");
        var approved = SetupCleanup.Prepare(root);
        Assert.IsTrue(approved.Files.Contains(formerOld)); Assert.IsFalse(approved.Files.Contains(middle));
        // Simulate a changed inventory after confirmation: the old artifact disappears.
        File.Delete(formerOld);
        var result = SetupCleanup.Apply(approved, () => []);
        Assert.AreEqual(2, result.Deleted); Assert.AreEqual(1, result.Skipped);
        Assert.IsTrue(File.Exists(middle)); Assert.IsFalse(File.Exists(plain)); Assert.IsFalse(Directory.Exists(unknown));
    }

    [TestMethod]
    public void DoctorAndCleanupUseSameOldCopyRule()
    {
        var root = TestDirs.New();
        var a = FileAt(root, "plain.old"); var b = FileAt(root, "Gorynych.Service.20261210010203.old.exe");
        FileAt(root, "other.old.exe");
        CollectionAssert.AreEquivalent(new[] { a, b }, SetupCleanup.FindOldCopies(root));
        Assert.IsTrue(DoctorEnvironment.IsOldCopy(a)); Assert.IsTrue(DoctorEnvironment.IsOldCopy(b));
    }

    [TestMethod]
    public void DoesNotCleanWhileNewestUpdateIsIncomplete()
    {
        var root = TestDirs.New(); var old = FileAt(root, "file.20261201010101.old");
        var stage = Path.Combine(root, ".gorynych-update-20261202010101");
        FileAt(stage, "new/file");
        Assert.ThrowsExactly<IOException>(() => SetupCleanup.Prepare(root));
        Assert.IsTrue(File.Exists(old)); Assert.IsTrue(Directory.Exists(stage));
    }

    [TestMethod]
    public void RetainsOlderIncompleteStagingFolder()
    {
        var root = TestDirs.New();
        var incomplete = Path.Combine(root, ".gorynych-update-20261201010101"); FileAt(incomplete, "new/file");
        var latest = Path.Combine(root, ".gorynych-update-20261202010101"); FileAt(latest, "plan.txt");
        var plan = SetupCleanup.Prepare(root);
        Assert.AreEqual(0, plan.Directories.Count); Assert.AreEqual(2, plan.Kept);
    }

    [TestMethod]
    public void HandlesAStagingFolderWithAnOpenFile()
    {
        var root = TestDirs.New();
        var stage = Path.Combine(root, ".gorynych-update-20261201010101");
        var lockedFile = FileAt(stage, "new/locked.dat");
        FileAt(stage, "plan.txt");
        FileAt(Path.Combine(root, ".gorynych-update-20261202010101"), "plan.txt");
        var plan = SetupCleanup.Prepare(root);
        using var locked = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = SetupCleanup.Apply(plan, () => []);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 0 : 1, result.Deleted);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 1 : 0, result.Skipped);
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(lockedFile));
        Assert.IsTrue(locked.ReadByte() >= 0);
    }

    [TestMethod]
    public void HandlesAFileAlreadyOpenWithDeleteSharing()
    {
        var root = TestDirs.New(); var old = FileAt(root, "file.20261201010101.old");
        FileAt(root, "file.20261202010101.old");
        var plan = SetupCleanup.Prepare(root);
        using var held = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var result = SetupCleanup.Apply(plan, () => []);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 0 : 1, result.Deleted);
        Assert.AreEqual(OperatingSystem.IsWindows() ? 1 : 0, result.Skipped);
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(old)); Assert.IsTrue(held.ReadByte() >= 0);
    }

    [TestMethod]
    public void DoesNotFollowLinksInsideStagingFolders()
    {
        var root = TestDirs.New(); var outside = TestDirs.New(); var protectedFile = FileAt(outside, "keep.old");
        var stage = Path.Combine(root, ".gorynych-update-20261201010101"); FileAt(stage, "plan.txt");
        try { Directory.CreateSymbolicLink(Path.Combine(stage, "link"), outside); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        { Assert.Inconclusive("Creating a directory symlink is unavailable: " + e.Message); return; }
        FileAt(Path.Combine(root, ".gorynych-update-20261202010101"), "plan.txt");
        var plan = SetupCleanup.Prepare(root);
        var result = SetupCleanup.Apply(plan, () => []);
        Assert.AreEqual(0, result.Deleted); Assert.AreEqual(1, result.Skipped);
        Assert.IsTrue(File.Exists(protectedFile)); Assert.IsTrue(Directory.Exists(stage));
    }
}
