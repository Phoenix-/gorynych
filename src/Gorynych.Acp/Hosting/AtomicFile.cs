namespace Gorynych.Acp.Hosting;

/// <summary>
/// Replaces a small file atomically: writes a temporary file next to it, then moves it over
/// the old one. On Windows the move fails while another process (an antivirus scanner, the
/// search indexer) has the target open without delete sharing, usually for a few
/// milliseconds, so the move is retried briefly before the error is thrown.
/// </summary>
public static class AtomicFile
{
    static readonly int[] RetryDelaysMs = [10, 25, 50, 100, 200];

    /// <param name="retry">False makes one attempt: for a write whose content the next one carries anyway,
    /// whose caller must not wait out the retries (about 400 ms) when the file is held for long.</param>
    public static void WriteAllText(string path, string contents, System.Text.Encoding? encoding = null, bool retry = true) =>
        Write(path, contents, encoding, retry, replaceExisting: false);

    /// <summary>Atomically replaces an existing file while a delete-sharing read handle protects it.</summary>
    public static void ReplaceExistingText(string path, string contents, System.Text.Encoding? encoding = null) =>
        Write(path, contents, encoding, retry: true, replaceExisting: true);

    /// <summary>Writes joined lines with one trailing newline without building the whole file as a string.</summary>
    public static void WriteLines(string path, IEnumerable<string> lines, System.Text.Encoding? encoding = null, bool retry = true) =>
        WriteLinesCore(path, lines, encoding, retry, replaceExisting: false);

    /// <summary>Atomically replaces an existing file with joined lines while a delete-sharing read handle protects it.</summary>
    public static void ReplaceExistingLines(string path, IEnumerable<string> lines, System.Text.Encoding? encoding = null) =>
        WriteLinesCore(path, lines, encoding, retry: true, replaceExisting: true);

    static void Write(string path, string contents, System.Text.Encoding? encoding, bool retry, bool replaceExisting)
    {
        var tmp = path + ".tmp";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (encoding is null) File.WriteAllText(tmp, contents);
                else File.WriteAllText(tmp, contents, encoding);
                if (replaceExisting) File.Replace(tmp, path, null);
                else File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && retry && attempt < RetryDelaysMs.Length)
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }

    static void WriteLinesCore(string path, IEnumerable<string> lines, System.Text.Encoding? encoding, bool retry, bool replaceExisting)
    {
        var tmp = path + ".tmp";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using (var writer = new StreamWriter(tmp, append: false, encoding ?? new System.Text.UTF8Encoding(false), 8192))
                {
                    var any = false;
                    foreach (var line in lines)
                    {
                        if (any) writer.Write('\n');
                        writer.Write(line);
                        any = true;
                    }
                    writer.Write('\n');
                }
                if (replaceExisting) File.Replace(tmp, path, null);
                else File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && retry && attempt < RetryDelaysMs.Length)
            {
                Thread.Sleep(RetryDelaysMs[attempt]);
            }
        }
    }
}
