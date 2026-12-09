using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

/// <summary>Downloads one pinned-by-digest release asset and installs into a new directory only.</summary>
internal static class ZedDownload
{
    internal const string Asset = "zed-gorynych-windows-x64.zip";
    internal const string ReleaseUrl = "https://api.github.com/repos/Phoenix-/zed/releases/tags/nightly";
    internal const string AssetUrl = "https://github.com/Phoenix-/zed/releases/download/nightly/zed-gorynych-windows-x64.zip";
    const long MaxArchive = 512L * 1024 * 1024, MaxExpanded = 4L * 1024 * 1024 * 1024;
    const int MaxEntries = 10000;

    internal static async Task<string?> InstallAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Gorynych-setup");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return "Local application data directory is unavailable.";
        var target = Path.Combine(local, "Programs", "Zed Gorynych");
        return await InstallAsync(http, target, ct);
    }

    internal static async Task<string?> InstallAsync(HttpClient http, string target, CancellationToken ct, TimeSpan? deadline = null)
    {
        var caller = ct;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(deadline ?? TimeSpan.FromMinutes(10));
        ct = timeout.Token;
        var absolute = Path.GetFullPath(target);
        var parent = Path.GetDirectoryName(absolute) ?? throw new ArgumentException("Target has no parent");
        var archive = Path.Combine(Path.GetTempPath(), "gorynych-zed-" + Guid.NewGuid().ToString("N") + ".zip");
        var stage = Path.Combine(parent, ".gorynych-zed-" + Guid.NewGuid().ToString("N"));
        var stageCreated = false;
        var archiveCreated = false;
        try
        {
            if (Directory.Exists(absolute) || File.Exists(absolute)) return "The destination already exists; it was not changed.";
            using var metadata = await http.GetAsync(ReleaseUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            metadata.EnsureSuccessStatusCode();
            if (metadata.Content.Headers.ContentLength is > 1048576) throw new InvalidDataException("Release metadata is too large");
            await using var metadataStream = await metadata.Content.ReadAsStreamAsync(ct);
            using var metadataBuffer = new MemoryStream(); var metaChunk = new byte[8192];
            for (int n; (n = await metadataStream.ReadAsync(metaChunk, ct)) > 0;)
            {
                if (metadataBuffer.Length + n > 1048576) throw new InvalidDataException("Release metadata is too large");
                metadataBuffer.Write(metaChunk, 0, n);
            }
            metadataBuffer.Position = 0;
            var root = await JsonNode.ParseAsync(metadataBuffer, cancellationToken: ct);
            var items = (root?["assets"] as JsonArray)?.OfType<JsonObject>().Where(a => (string?)a["name"] == Asset).ToArray() ?? [];
            if (items.Length != 1 || (string?)items[0]["digest"] is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
                digest.Length != 71 || (long?)items[0]["size"] is not { } expectedSize || expectedSize <= 0 || expectedSize > MaxArchive)
                throw new InvalidDataException("Release does not contain one bounded asset with a SHA-256 digest");
            var expected = Convert.FromHexString(digest[7..]);
            using var response = await http.GetAsync(AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != expectedSize) throw new InvalidDataException("Archive length differs from release metadata");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                archiveCreated = true;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[81920]; long received = 0;
                for (int n; (n = await source.ReadAsync(buffer, ct)) > 0;)
                {
                    received += n; if (received > expectedSize) throw new InvalidDataException("Archive exceeds the advertised size");
                    hash.AppendData(buffer, 0, n); await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                if (received != expectedSize || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
                    throw new InvalidDataException("Archive SHA-256 or size does not match the release");
            }
            Directory.CreateDirectory(parent);
            if (Directory.Exists(stage) || File.Exists(stage)) throw new IOException("Staging path already exists");
            Directory.CreateDirectory(stage);
            stageCreated = true;
            using (var zip = ZipFile.OpenRead(archive))
            {
                if (zip.Entries.Count is 0 or > MaxEntries) throw new InvalidDataException("Archive entry count is invalid");
                long total = 0;
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = entry.FullName.Replace('\\', '/');
                    var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (name.StartsWith('/') || parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Contains(':')) ||
                        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 || (entry.ExternalAttributes & 0x400) != 0)
                        throw new InvalidDataException("Archive contains an unsafe path or link");
                    total = checked(total + entry.Length); if (total > MaxExpanded) throw new InvalidDataException("Archive expands beyond the limit");
                    var destination = Path.GetFullPath(Path.Combine(stage, Path.Combine(parts)));
                    if (!destination.StartsWith(stage + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                        throw new InvalidDataException("Archive escapes the staging directory");
                    if (name.EndsWith('/')) { Directory.CreateDirectory(destination); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await using var targetFile = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await using var content = entry.Open(); var buffer = new byte[81920]; long written = 0;
                    for (int n; (n = await content.ReadAsync(buffer, ct)) > 0;)
                    {
                        written += n; if (written > entry.Length) throw new InvalidDataException("Archive entry exceeds its declared size");
                        await targetFile.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                    if (written != entry.Length) throw new InvalidDataException("Archive entry is incomplete");
                }
            }
            var contents = File.Exists(Path.Combine(stage, "zed.exe")) ? stage : Path.Combine(stage, "zed-gorynych");
            if (!File.Exists(Path.Combine(contents, "zed.exe"))) throw new InvalidDataException("Archive has no zed.exe in the expected layout");
            if (contents != stage && Directory.EnumerateFileSystemEntries(stage).Count() != 1)
                throw new InvalidDataException("Archive has unexpected files outside its root directory");
            Directory.Move(contents, absolute); // Fails rather than overwriting a raced destination.
            return null;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { return "Zed download timed out before it finished."; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException or System.Text.Json.JsonException or HttpRequestException or OverflowException)
        { return "Zed download or verification failed: " + e.Message; }
        finally
        {
            try { if (archiveCreated && File.Exists(archive)) File.Delete(archive); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { if (stageCreated && Directory.Exists(stage)) Directory.Delete(stage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
