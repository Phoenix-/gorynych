using System.Globalization;
using System.Text.RegularExpressions;

namespace Gorynych.Service;

/// <summary>Finds rollback artifacts without traversing links and preserves the newest stamped set.</summary>
internal static class SetupCleanup
{
    internal sealed record Target(string Install, string Build);
    internal sealed record Plan(string Root, string? NewestStamp, IReadOnlyList<string> Files, IReadOnlyList<string> Directories, int Kept);
    internal sealed record Result(int Deleted, int Skipped);
    static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
    const string StagePrefix = ".gorynych-update-";

    internal static Target? VerifyTarget(string executable, string? runningPath, string? runningBuild, Func<string, string?> diskBuild)
    {
        if (string.IsNullOrEmpty(runningPath) || string.IsNullOrEmpty(runningBuild)) return null;
        var name = Path.GetFileName(executable);
        if (!string.Equals(name, "Gorynych.Service.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(name, "Gorynych.Service", StringComparison.Ordinal)) return null;
        var path = Path.GetFullPath(executable);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(path, Path.GetFullPath(runningPath), comparison) || diskBuild(path) != runningBuild) return null;
        return new(Path.GetDirectoryName(path)!, runningBuild);
    }

    internal static bool IsOldCopy(string path) => path.EndsWith(".old", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).StartsWith("Gorynych.Service.", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".old.exe", StringComparison.OrdinalIgnoreCase);
    internal static string[] FindOldCopies(string root) => Directory.EnumerateFiles(root, "*", Recursive).Where(IsOldCopy).ToArray();

    static string? Stamp(string name, bool directory)
    {
        var pattern = directory ? @"^\.gorynych-update-(\d{14})$" : @"\.(\d{14})\.old(?:\.exe)?$";
        var match = Regex.Match(name, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _) ? match.Groups[1].Value : null;
    }

    static bool Within(string root, string path) => Path.GetFullPath(path).StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static Plan Prepare(string install)
    {
        var root = Path.GetFullPath(install);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("The install folder is a link; cleanup was not attempted.");
        var directories = Directory.EnumerateDirectories(root, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(p => Path.GetFileName(p).StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase) && Within(root, p)).ToArray();
        var old = FindOldCopies(root).Where(p => Within(root, p) && !directories.Any(d => Within(d, p))).ToArray();
        var newest = old.Select(p => Stamp(Path.GetFileName(p), false)).Concat(directories.Select(p => Stamp(Path.GetFileName(p), true)))
            .OfType<string>().OrderDescending(StringComparer.Ordinal).FirstOrDefault();
        if (newest is not null && directories.Any(d => Stamp(Path.GetFileName(d), true) == newest && !File.Exists(Path.Combine(d, "plan.txt"))))
            throw new IOException("The newest update staging folder is incomplete; an update or recovery may still be in progress.");
        // Without any recognizable stamp, the newest rollback set cannot be identified safely.
        bool Keep(string path, bool directory) => newest is null || Stamp(Path.GetFileName(path), directory) == newest ||
            directory && !File.Exists(Path.Combine(path, "plan.txt"));
        return new(root, newest, old.Where(p => !Keep(p, false)).ToArray(), directories.Where(p => !Keep(p, true)).ToArray(),
            old.Count(p => Keep(p, false)) + directories.Count(p => Keep(p, true)));
    }

    internal static Result Apply(Plan approved, Func<IReadOnlyList<ProcessSnapshot>>? processes = null)
    {
        // Recompute after confirmation so a newer set is never accidentally removed.
        var current = Prepare(approved.Root);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var allowedFiles = current.Files.ToHashSet(comparer);
        var allowedDirs = current.Directories.ToHashSet(comparer);
        var running = OperatingSystem.IsWindows()
            ? (processes ?? ProcessInspector.Snapshot)().Select(p => p.Path).OfType<string>().Select(Path.GetFullPath).ToHashSet(comparer)
            : new HashSet<string>(comparer);
        var deleted = 0; var skipped = 0;
        foreach (var file in approved.Files)
        {
            if (!allowedFiles.Contains(file) || !Within(approved.Root, file) || running.Contains(Path.GetFullPath(file))) { skipped++; continue; }
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                if (OperatingSystem.IsWindows())
                {
                    // Deny new readers/writers while allowing our delete request; this closes the
                    // gap between checking sharing and deleting the same Windows file.
                    using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete)) File.Delete(file);
                }
                else File.Delete(file); // Existing Unix holders retain the unlinked inode.
                deleted++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { skipped++; }
        }
        foreach (var dir in approved.Directories)
        {
            if (!allowedDirs.Contains(dir) || !Within(approved.Root, dir) || running.Any(p => Within(dir, p))) { skipped++; continue; }
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                var pending = new Stack<string>(); pending.Push(dir); var safe = true;
                var folders = new List<string>(); var files = new List<string>(); var handles = new List<FileStream>();
                try
                {
                    while (pending.TryPop(out var folder) && safe)
                    {
                        folders.Add(folder);
                        foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                        {
                            if (!Within(dir, entry)) { safe = false; break; }
                            var attributes = File.GetAttributes(entry);
                            if ((attributes & FileAttributes.ReparsePoint) != 0) { safe = false; break; }
                            if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                            else
                            {
                                if (OperatingSystem.IsWindows()) handles.Add(new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Delete));
                                files.Add(entry);
                            }
                        }
                    }
                    if (!safe) { skipped++; continue; }
                    foreach (var entry in files) File.Delete(entry);
                }
                finally { foreach (var handle in handles) handle.Dispose(); }
                // Remove only the checked directories, deepest first, never recursively.
                foreach (var folder in folders.OrderByDescending(p => p.Length)) Directory.Delete(folder, recursive: false);
                deleted++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { skipped++; }
        }
        return new(deleted, skipped);
    }
}
