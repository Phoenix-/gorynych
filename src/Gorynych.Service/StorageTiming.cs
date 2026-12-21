using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// One instance per operation. The connection is closed here so last-close WAL work is timed.
internal sealed class StorageTiming(string operation) : IDisposable
{
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly double[] times = new double[6];
    static readonly string[] Names = ["open", "setup", "begin", "work", "commit", "dispose"];
    SqliteConnection? db;
    int phase;
    int? sqliteError;
    bool failureMarked;

    internal void Own(SqliteConnection connection) => db = connection;

    internal void Mark(string name)
    {
        var index = Array.IndexOf(Names, name);
        if (index < 0) throw new ArgumentException("Unknown SQLite timing phase", nameof(name));
        times[index] += clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        phase = Math.Min(index + 1, 5);
    }

    internal void Failed(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
            if (e is SqliteException { SqliteErrorCode: 5 or 6 } sqlite) { sqliteError = sqlite.SqliteErrorCode; break; }
        if (!failureMarked)
        {
            times[phase] += clock.Elapsed.TotalMilliseconds;
            clock.Restart();
            failureMarked = true;
        }
    }

    internal void Close()
    {
        if (db is not { } connection) return;
        db = null;
        clock.Restart();
        try { connection.Dispose(); }
        finally { Mark("dispose"); }
    }

    public void Dispose()
    {
        Close();
        if (sqliteError is null && !times.Any(ms => ms >= 250) && times[3] + times[4] < 250) return;
        ServiceLog.Warn($"sqlite {operation} pid={Environment.ProcessId}: open {times[0]:0} ms, setup {times[1]:0} ms, begin {times[2]:0} ms, work {times[3]:0} ms, commit {times[4]:0} ms, hold {times[3] + times[4]:0} ms, dispose {times[5]:0} ms" +
            (sqliteError is { } code ? $", error SQLite {code}" : ""));
    }
}
