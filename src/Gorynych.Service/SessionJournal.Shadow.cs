using System.Globalization;
using System.Security;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

public sealed partial class SessionJournal
{
    SessionJournal? shadow;
    bool shadowStopped;
    bool shadowDirectoryChecked;
    (long Length, DateTime WriteTime, string Text)? publishedCheckpoint;

    internal enum ShadowStatus { Uninitialized, Current, Lagging }

    /// <summary>
    /// Registers a dedicated journal file before use. The first mirrored mutation seeds
    /// it with the current primary bytes. Callers must reserve distinct primary and shadow
    /// directories across all journals, so locks always nest from primary to shadow.
    /// </summary>
    internal void EnableShadow(string path)
    {
        lock (gate)
        {
            if (shadow is not null) throw new InvalidOperationException("Journal shadow is already configured");
            shadow = CreateShadow(path);
        }
    }

    SessionJournal CreateShadow(string shadowPath)
    {
        var fullPath = Path.GetFullPath(shadowPath);
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetDirectoryName(fullPath), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Primary and shadow journals require separate directories", nameof(shadowPath));
        return new SessionJournal(fullPath, maxEntries, writeV2Records: true, maxBytes, maxJournalBytes);
    }

    static string ResolveJournalDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent) return directory.FullName;
        var candidate = new DirectoryInfo(Path.Combine(ResolveJournalDirectory(parent), directory.Name));
        return candidate.LinkTarget is null ? candidate.FullName : candidate.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
    }

    void CheckShadowDirectory(SessionJournal journal)
    {
        // A junction or symlink can make otherwise distinct path strings share journal files and locks.
        var primary = ResolveJournalDirectory(new(Path.GetDirectoryName(Path.GetFullPath(path))!));
        var secondary = ResolveJournalDirectory(new(Path.GetDirectoryName(journal.path)!));
        if (string.Equals(primary, secondary, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Primary and shadow journal directories resolve to the same location");
    }

    string ShadowStatePath => path + ".shadow-state";

    // Both sides are compared so an old writer, a failed publish, or a replaced/deleted
    // shadow cannot silently resume the stream. This is a local checkpoint, not a content digest.
    string ShadowStamp()
    {
        var (length, writeTime) = FileVersion();
        var revision = ReadShadowRevision(revisionPath) ?? "";
        return FormattableString.Invariant($"{Path.GetFileName(revisionPath)} {length} {writeTime.Ticks} {revision} {File.Exists(TrimmedPath)}");
    }

    static string? ReadShadowRevision(string path)
    {
        try
        {
            using var stream = new FileStream(path + ".lock", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return "";
            Span<byte> bytes = stackalloc byte[24];
            if (stream.Length != bytes.Length) throw new IOException("Invalid journal revision length");
            stream.ReadExactly(bytes);
            return Convert.ToHexString(bytes);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    static string ShadowCheckpoint(string primary, string shadow) => $"1\n{primary}\n{shadow}\n";

    ShadowStatus CheckShadow(SessionJournal journal, bool copied = false)
    {
        // Avoid reopening a freshly published file for every streamed chunk.
        // Our only non-final state ("pending") has a distinct length. A different
        // process may finish a full checkpoint within the same timestamp tick:
        // still validate both journal stamps, and reload on any discrepancy.
        if (!copied && publishedCheckpoint is { } cached)
        {
            var info = new FileInfo(journal.ShadowStatePath);
            if (info.Exists && info.Length == cached.Length && info.LastWriteTimeUtc == cached.WriteTime &&
                cached.Text == ShadowCheckpoint(ShadowStamp(), journal.ShadowStamp()))
                return ShadowStatus.Current;
        }
        publishedCheckpoint = null;
        var state = SharedFile.ReadText(journal.ShadowStatePath);
        if (state is null)
            return File.Exists(journal.path) || Directory.Exists(journal.path) || File.Exists(journal.TrimmedPath)
                || File.Exists(journal.ShadowStatePath + ".tmp") || Directory.Exists(journal.ShadowStatePath + ".tmp")
                ? ShadowStatus.Lagging : ShadowStatus.Uninitialized;
        var matches = copied
            ? state.Split('\n') is ["1", var primaryStamp, var shadowStamp, ""] &&
                MatchesCopiedStamp(primaryStamp) && journal.MatchesCopiedStamp(shadowStamp)
            : state.StartsWith("1\n", StringComparison.Ordinal) && state == ShadowCheckpoint(ShadowStamp(), journal.ShadowStamp());
        return matches ? ShadowStatus.Current : ShadowStatus.Lagging;
    }

    bool MatchesCopiedStamp(string stamp)
    {
        if (stamp.Split(' ') is not [var id, var length, var ticks, var revision, var trimmed] ||
            id.Length != 64 || !id.All(char.IsAsciiHexDigit) ||
            !long.TryParse(length, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var expectedLength) ||
            !long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            (revision.Length != 0 && (revision.Length != 48 || !revision.All(char.IsAsciiHexDigit))) ||
            !bool.TryParse(trimmed, out var expectedTrimmed) ||
            FileVersion().Length != expectedLength || File.Exists(TrimmedPath) != expectedTrimmed)
            return false;
        var copiedRevision = ReadShadowRevision(Path.Combine(Path.GetDirectoryName(revisionPath)!, id));
        return copiedRevision is null || copiedRevision == revision;
    }

    /// <summary>Checks an in-place, quiescent pair without opening either journal for writes or repair.</summary>
    internal static ShadowStatus CheckShadow(string primaryPath, string shadowPath) =>
        CheckShadowAt(primaryPath, shadowPath, copied: false);

    /// <summary>
    /// Checks a quiescent capture and its copied .shadow-state. Length, trim and any copied
    /// original revision files must agree. Paths and file times can change during the copy.
    /// Without the original revisions this is a length/trim check, not content validation.
    /// </summary>
    internal static ShadowStatus CheckShadowCopy(string primaryPath, string shadowPath) =>
        CheckShadowAt(primaryPath, shadowPath, copied: true);

    static ShadowStatus CheckShadowAt(string primaryPath, string shadowPath, bool copied)
    {
        try
        {
            var primary = new SessionJournal(primaryPath, 16);
            return primary.CheckShadow(primary.CreateShadow(shadowPath), copied);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            return ShadowStatus.Lagging;
        }
    }

    SessionJournal? BeginShadow()
    {
        if (shadow is not { } journal || shadowStopped) return null;
        try
        {
            if (!shadowDirectoryChecked)
            {
                CheckShadowDirectory(journal);
                shadowDirectoryChecked = true;
            }
            var status = CheckShadow(journal);
            if (status == ShadowStatus.Lagging)
                throw new IOException("Checkpoint is incomplete or does not match the journal pair");
            Directory.CreateDirectory(Path.GetDirectoryName(journal.path)!);
            // Write the intent before touching either journal. An interrupted mutation
            // remains visible even if a partial publish leaves the last position unchanged.
            AtomicFile.WriteAllText(journal.ShadowStatePath, "pending\n", retry: false);
            if (status == ShadowStatus.Uninitialized)
            {
                if (File.Exists(path)) File.Copy(path, journal.path);
                if (Trimmed) journal.EnsureShadowTrimmed();
            }
            journal.WriteTerminalDeltas = WriteTerminalDeltas;
            return journal;
        }
        catch (Exception e)
        {
            StopShadow(e);
            return null;
        }
    }

    void FinishShadow(SessionJournal? journal, Action<SessionJournal> write, (long Length, DateTime WriteTime)? primaryVersion = null)
    {
        if (journal is null) return;
        try
        {
            if (primaryVersion is { } expected && FileVersion() != expected)
                throw new IOException("Primary changed before shadow publication");
            var primaryStamp = ShadowStamp();
            write(journal);
            if (primaryStamp != ShadowStamp()) throw new IOException("Primary changed during shadow publication");
            var checkpoint = ShadowCheckpoint(primaryStamp, journal.ShadowStamp());
            AtomicFile.WriteAllText(journal.ShadowStatePath, checkpoint, retry: false);
            var info = new FileInfo(journal.ShadowStatePath);
            publishedCheckpoint = (info.Length, info.LastWriteTimeUtc, checkpoint);
        }
        catch (Exception e) { StopShadow(e); }
    }

    void EnsureShadowTrimmed(bool gap = false)
    {
        if (gap) WriteTrimmedMarker(true);
        else if (!File.Exists(TrimmedPath)) File.WriteAllText(TrimmedPath, "");
    }

    void AbortShadow(SessionJournal? journal)
    {
        if (journal is not null)
            StopShadow(new IOException("Primary mutation failed after the shadow intent was recorded"));
    }

    void StopShadow(Exception e, string reason = "stopped")
    {
        shadowStopped = true;
        try { ServiceLog.Warn($"Journal shadow {reason} for {Path.GetFileName(path)}: {ServiceLog.ExceptionText(e)}"); }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException or SecurityException) { }
    }

    // A caller can purge a retained shadow even when shadow writing is disabled.
    // Deletion ends the incarnation and permits lazy seeding of a fresh one.
    void DeleteShadow(string? disabledShadowPath)
    {
        if (shadow is null && disabledShadowPath is null) return;
        try
        {
            var journal = shadow ?? CreateShadow(disabledShadowPath!);
            CheckShadowDirectory(journal);
            var directory = Path.GetDirectoryName(journal.path)!;
            if (Directory.Exists(directory))
            {
                journal.Delete();
                File.Delete(journal.path + ".tmp");
                var name = Path.GetFileName(journal.path);
                foreach (var temporary in Directory.EnumerateFiles(directory, name + ".*.tmp"))
                {
                    var temporaryName = Path.GetFileName(temporary);
                    if (Guid.TryParseExact(temporaryName.AsSpan(name.Length + 1, temporaryName.Length - name.Length - 5), "N", out _))
                        File.Delete(temporary);
                }
                File.Delete(journal.ShadowStatePath + ".tmp");
                File.Delete(journal.ShadowStatePath);
            }
            publishedCheckpoint = null;
            shadowStopped = false;
        }
        catch (Exception e) { StopShadow(e, "cleanup failed"); }
    }
}
