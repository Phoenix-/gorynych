namespace Gorynych.Service;

/// <summary>A tiny log: one file per day under the data directory, and stderr when attached.</summary>
public static class ServiceLog
{
    static readonly Lock Gate = new();
    static string? directory;
    static string prefix = "service";

    public static bool Console { get; set; }

    /// <param name="name">The files' name before the date: <c>service</c>, or <c>host-claude</c> for an adapter host.</param>
    public static void Init(string logDirectory, bool console, string name = "service")
    {
        Directory.CreateDirectory(logDirectory);
        directory = logDirectory;
        prefix = name;
        Console = console;
    }

    public static void Info(string message) => Write("INF", message);
    public static void Warn(string message) => Write("WRN", message);
    public static void Error(string message) => Write("ERR", message);

    /// <summary>A peer-supplied value made safe for one log line: control characters become spaces and
    /// it is cut to <paramref name="limit"/> characters; null is "unknown".</summary>
    internal static string Field(string? value, int limit = 80)
    {
        if (value is null) return "unknown";
        var text = new System.Text.StringBuilder(Math.Min(value.Length, limit) + 1);
        foreach (var ch in value)
        {
            if (text.Length == limit) { text.Append('…'); break; }
            text.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return text.ToString();
    }

    /// <summary>A bounded, single-line exception chain for local diagnostics.</summary>
    internal static string ExceptionText(Exception error)
    {
        const int limit = 500;
        var text = new System.Text.StringBuilder(limit);
        void Append(string value)
        {
            foreach (var ch in value)
            {
                if (text.Length == limit) break;
                text.Append(char.IsControl(ch) ? ' ' : ch);
            }
        }
        for (Exception? current = error; current is not null && text.Length < limit; current = current.InnerException)
        {
            if (text.Length > 0) Append(" -> ");
            Append(current.GetType().Name); Append(": "); Append(current.Message);
        }
        return text.ToString();
    }

    static void Write(string level, string message)
    {
        var now = DateTimeOffset.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}";
        lock (Gate)
        {
            if (directory is not null)
                try { File.AppendAllText(Path.Combine(directory, $"{prefix}-{now:yyyyMMdd}.log"), line + Environment.NewLine); }
                catch (IOException) { }
            if (Console) System.Console.Error.WriteLine(line);
        }
    }
}
