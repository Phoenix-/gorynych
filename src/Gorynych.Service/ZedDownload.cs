using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gorynych.Service;

internal static class ZedDownload
{
    internal const string ReleaseUrl = "https://api.github.com/repos/Phoenix-/zed/releases/tags/nightly";
    internal const string AssetUrl = "https://github.com/Phoenix-/zed/releases/download/nightly/";
    const long MaxInstaller = 512L * 1024 * 1024;
    internal sealed record Result(int Code, string? Error);
    internal sealed record Asset(string Name, long Size, byte[] Digest);

    internal static Asset SelectAsset(JsonNode? root)
    {
        var candidates = new List<(JsonObject Asset, string Name, ulong Run, ulong Attempt)>();
        foreach (var asset in (root?["assets"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var name = (string?)asset["name"] ?? "";
            var match = Regex.Match(name, @"^zed-gorynych-setup-([0-9]+)-([0-9]+)\.exe$", RegexOptions.CultureInvariant);
            if (!match.Success || (string?)asset["state"] != "uploaded") continue;
            if (!ulong.TryParse(match.Groups[1].Value, out var run) || !ulong.TryParse(match.Groups[2].Value, out var attempt))
                throw new InvalidDataException("Invalid installer build number");
            candidates.Add((asset, name, run, attempt));
        }
        var items = candidates.OrderByDescending(x => x.Run).ThenByDescending(x => x.Attempt).ToArray();
        if (items.Length == 0 || items.Length > 1 && items[0].Run == items[1].Run && items[0].Attempt == items[1].Attempt)
            throw new InvalidDataException("Release has no unique newest installer");
        var selected = items[0];
        if ((string?)selected.Asset["digest"] is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71 ||
            (long?)selected.Asset["size"] is not { } size || size <= 0 || size > MaxInstaller)
            throw new InvalidDataException("Installer metadata lacks a bounded size or SHA-256 digest");
        return new(selected.Name, size, Convert.FromHexString(digest[7..]));
    }

    internal static async Task<Result> InstallAsync(bool migrate, TextWriter output, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Gorynych-setup");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local)) return new(1, "Local application data directory is unavailable.");
        var target = Path.Combine(local, "Programs", "Zed Gorynych");
        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Zed Gorynych", "Zed Gorynych.lnk");
        return await InstallAsync(http, target, shortcut, output, ct, migrate: migrate);
    }

    internal static async Task<Result> InstallAsync(HttpClient http, string target, string shortcut, TextWriter output, CancellationToken caller,
        TimeSpan? deadline = null, Func<string, Task<int>>? run = null, Func<bool>? isRunning = null, Func<string, bool>? exists = null, bool migrate = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(deadline ?? TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        var archive = Path.Combine(Path.GetTempPath(), "gorynych-zed-" + Guid.NewGuid().ToString("N") + ".exe");
        var created = false;
        try
        {
            bool DestinationValid() => migrate
                ? Directory.Exists(target) && File.Exists(Path.Combine(target, "zed.exe")) && !File.Exists(Path.Combine(target, "gorynych-installed"))
                : !Directory.Exists(target) && !File.Exists(target);
            if (!DestinationValid()) return new(1, "The destination is not in the expected state; it was not changed.");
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
            var asset = SelectAsset(await JsonNode.ParseAsync(metadataBuffer, cancellationToken: ct));
            output.WriteLine($"Downloading Zed installer ({asset.Size:N0} bytes)...");
            using var response = await http.GetAsync(AssetUrl + asset.Name, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != asset.Size) throw new InvalidDataException("Installer length differs from release metadata");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                created = true;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[81920]; long received = 0;
                for (int n; (n = await source.ReadAsync(buffer, ct)) > 0;)
                {
                    received += n; if (received > asset.Size) throw new InvalidDataException("Installer exceeds the advertised size");
                    hash.AppendData(buffer, 0, n); await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                if (received != asset.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), asset.Digest))
                    throw new InvalidDataException("Installer SHA-256 or size does not match the release");
            }
            ct.ThrowIfCancellationRequested();
            if (!DestinationValid())
                return new(1, "The destination changed during download; run setup again.");
            if ((isRunning ?? ZedIsRunning)()) return new(1, "Zed is running. Close Zed and run setup again.");
            var code = await (run ?? (path => RunInstallerAsync(path, target)))(archive);
            if (code != 0) return new(code, $"Zed installer exited with code {code}. Close Zed and run setup again if it was running.");
            exists ??= File.Exists;
            var exe = Path.Combine(target, "zed.exe");
            if (!exists(exe) || !exists(Path.Combine(target, "gorynych-installed")) || !exists(shortcut))
                return new(1, "Zed installer completed but the executable, installation marker, or Start menu shortcut is missing.");
            output.WriteLine("Zed executable: " + exe);
            output.WriteLine("Start menu shortcut: " + shortcut);
            return new(0, null);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { return new(1, "Zed download timed out before it finished."); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or FormatException or System.Text.Json.JsonException or HttpRequestException or OverflowException or System.ComponentModel.Win32Exception)
        { return new(1, "Zed download or installation failed: " + e.Message); }
        finally
        {
            try { if (created && File.Exists(archive)) File.Delete(archive); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool ZedIsRunning()
    {
        try { using var mutex = Mutex.OpenExisting("Zed-Editor-Dev-Instance-Mutex"); return true; }
        catch (WaitHandleCannotBeOpenedException) { return false; }
    }

    internal static ProcessStartInfo InstallerStartInfo(string path, string target)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (var arg in new[] { "/SP-", "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART" }) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("/DIR=" + target);
        info.ArgumentList.Add("/GROUP=Zed Gorynych");
        return info;
    }

    internal static async Task<int> RunInstallerAsync(string path, string target)
    {
        using var process = Process.Start(InstallerStartInfo(path, target)) ?? throw new InvalidOperationException("Installer did not start");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}
