using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Gorynych.Adapters.Omp;

/// <summary>Queries omp's advisory lease inventory without changing the session.</summary>
internal static class OmpLease
{
    public static async Task<IReadOnlySet<string>> FindAsync(string executable, string cwd, IReadOnlyList<string> ids, CancellationToken ct)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        } };
        process.StartInfo.ArgumentList.Add("session");
        process.StartInfo.ArgumentList.Add("lease");
        foreach (var id in ids) process.StartInfo.ArgumentList.Add(id);
        process.StartInfo.ArgumentList.Add("--json");
        if (!process.Start()) throw new InvalidOperationException("omp session lease did not start");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var output = await stdout;
            var error = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException($"omp session lease failed: {error}");
            if (JsonNode.Parse(output)?["held"] is not JsonArray held) throw new InvalidOperationException("omp session lease returned invalid JSON");
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in held)
                if (item is JsonValue value && value.TryGetValue<string>(out var id)) result.Add(id);
                else throw new InvalidOperationException("omp session lease returned an invalid ID");
            return result;
        }
        finally
        {
            if (!process.HasExited) try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }
}
