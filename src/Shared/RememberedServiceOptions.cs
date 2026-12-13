using System.Text.Json;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

/// <summary>Explicit service arguments of the last start that acquired the service mutex.</summary>
internal static class RememberedServiceOptions
{
    const string FileName = "service-options.json";
    public static string PathIn(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static void Write(string dataDirectory, IReadOnlyList<string> arguments)
    {
        var path = PathIn(dataDirectory);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(dataDirectory);
            using var held = SharedFileLock.Acquire(path);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 1);
                writer.WriteStartArray("arguments");
                foreach (var argument in arguments) writer.WriteStringValue(argument);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"gorynych: could not remember service options: {e.Message}");
        }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Returns valid v1 options, or an empty list for any damaged or unsupported file.</summary>
    public static IReadOnlyList<string> Read(string dataDirectory)
    {
        var path = dataDirectory;
        try
        {
            path = PathIn(dataDirectory);
            if (!File.Exists(path)) return [];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var version) ||
                !version.TryGetInt32(out var schema) || schema != 1 || !root.TryGetProperty("arguments", out var arguments) ||
                arguments.ValueKind != JsonValueKind.Array) throw new FormatException("expected version 1 arguments");
            var list = new List<string>();
            foreach (var item in arguments.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text) throw new FormatException("expected string arguments");
                list.Add(text);
            }
            // Earlier services persisted options that are no longer public. Filter only
            // those exact tokens, keeping unrelated options subject to normal validation.
            var retained = new List<string>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var argument = list[i];
                if (!ServiceSettings.RetiredServiceOptions.TryGetValue(argument, out var takesValue))
                {
                    retained.Add(argument);
                    continue;
                }
                if (takesValue && (++i >= list.Count || string.IsNullOrEmpty(list[i]) || list[i].StartsWith("--", StringComparison.Ordinal)))
                    throw new FormatException($"{argument} requires a value");
            }
            var parsed = CommandLine.Parse(["serve", .. retained]);
            if (parsed.Command is not null || parsed.Flag("--pipe") || parsed.Flag("--data") || parsed.Flag("--console"))
                throw new FormatException("expected only service options");
            return retained;
        }
        catch (Exception e)
        {
            // Reading remembered convenience flags must never prevent an update rollback.
            try { Console.Error.WriteLine($"gorynych: ignoring remembered service options {path}: {e.Message}"); }
            catch (Exception) { }
            return [];
        }
    }
}
