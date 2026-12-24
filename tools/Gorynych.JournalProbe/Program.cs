using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Service;
using Microsoft.Data.Sqlite;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args is ["memory", ..])
{
    Environment.ExitCode = JournalMemory.Run(args);
    return;
}
if (args is ["replay" or "compare", ..])
{
    Environment.ExitCode = OfflineJournals.Run(args);
    return;
}
if (args is ["--exit-probe", var stage])
{
    AbruptExit(stage);
    return;
}
var rollbackOnly = args is [_, "--rollback"];
var readsOnly = args is [_, "--reads-only"];
var stagger = args is [_, "--stagger"];
if ((!rollbackOnly && !stagger && !readsOnly && args.Length != 1) || !Directory.Exists(args[0]))
    throw new ArgumentException("Supply a directory of offline JSONL copies.");
var output = Directory.CreateTempSubdirectory("journal-probe-").FullName;
Console.WriteLine($"scratch {output}");
if (!rollbackOnly && !readsOnly && !stagger) CheckRecovery();
var samples = new List<string>();
using (var version = StorageDatabase.Open(Path.Combine(output, "version.db")))
    Console.WriteLine($"sqlite {StorageDatabase.Scalar(version, "SELECT sqlite_version()")}");
var inputs = Directory.GetFiles(args[0], "*.jsonl");
if (inputs.Length == 0) throw new InvalidDataException("No journals");
foreach (var input in inputs.Order(StringComparer.Ordinal))
{
    var label = Path.GetFileNameWithoutExtension(input);
    var file = Path.Combine(output, label + ".jsonl");
    File.Copy(input, file);
    if (rollbackOnly) { Rollback(file, label); continue; }
    var journal = new SessionJournal(file, 1000000);
    // A bare copy lacks its revision sidecar. A normal append initializes it
    // and lets the production JSONL reader reuse its snapshot on warm runs.
    journal.Append(new JsonObject { ["sessionUpdate"] = "session_info_update" });
    var last = journal.LastPosition;
    var rows = File.ReadAllLines(file);
    long Pos(string line) => SessionJournal.PositionOf(JsonNode.Parse(line));
    var positions = rows.Select(Pos).ToArray();
    if (positions.Length == 0 || !positions.SequenceEqual(positions.Distinct().Order()) ||
        positions[0] <= 0 || positions[^1] != last) throw new InvalidDataException("Invalid positions");
    if (stagger) { samples.AddRange(rows.Take(rows.Length - 1)); continue; }
    var dbPath = Path.Combine(output, label + ".db");
    using var db = StorageDatabase.Open(dbPath);
    Create(db);
    using (var tx = db.BeginTransaction())
    {
        using var put = Insert(db);
        put.Transaction = tx;
        for (var i = 0; i < rows.Length; i++) Add(put, positions[i], rows[i]);
        tx.Commit();
    }
    StorageDatabase.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
    var tail = Math.Min(64, rows.Length);
    var after = tail == rows.Length ? 0 : positions[^(tail + 1)];
    var size = new FileInfo(file).Length;
    Console.WriteLine($"sample {label} {rows.Length} {size} {new FileInfo(dbPath).Length} {tail}");
    var expected = Digest(new SessionJournal.ReplaySnapshot(last, rows).Model());
    if (Digest(journal.CaptureReplay().Model()) != expected || Digest(Snapshot(db, last).Model()) != expected ||
        Digest(StreamModel(db)) != expected)
        throw new InvalidDataException("Full replay mismatch");
    if (!Read(db, after).SequenceEqual(rows.TakeLast(tail))) throw new InvalidDataException("Suffix mismatch");
    for (var round = 0; round < 7; round++)
    {
        foreach (var mode in round % 2 == 0 ? new[] { "file", "sql", "stream" } : new[] { "stream", "sql", "file" })
        {
            bool sql = mode != "file";
            // Independent cold reader objects, then warm reads. Do not evict the machine's file cache.
            var fresh = round == 0 ? new SessionJournal(file, 1000000) : journal;
            var io = Io();
            var alloc = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            using var opened = sql && round == 0 ? StorageDatabase.OpenReadOnly(dbPath) : null;
            using var model = (mode switch
            {
                "stream" => StreamModel(opened ?? db),
                "sql" => Snapshot(opened ?? db, last).Model(),
                _ => fresh.CaptureReplay().Model()
            }).GetEnumerator();
            if (!model.MoveNext()) throw new InvalidDataException();
            var first = timer.Elapsed.TotalMilliseconds;
            int count = 1;
            while (model.MoveNext()) count++;
            var full = timer.Elapsed.TotalMilliseconds;
            var heap = GC.GetAllocatedBytesForCurrentThread() - alloc;
            var bytes = Io().Read - io.Read;
            if (count != rows.Length) throw new InvalidDataException();
            timer.Restart();
            // Optimistic raw suffix access only. Terminal deltas and patches still need a base.
            var suffix = sql ? Read(db, after) : File.ReadLines(file).Where(line => Pos(line) > after).ToArray();
            var ms = timer.Elapsed.TotalMilliseconds;
            if (!suffix.SequenceEqual(rows.TakeLast(tail))) throw new InvalidDataException();
            Console.WriteLine($"read {label} {mode} {round} {first:F3} {full:F3} {heap} {bytes} {ms:F3}");
        }
    }

    // Same retention cut, independent of production media/terminal transformations.
    var drop = rows.Length / 4;
    var keep = rows.Skip(drop).ToArray();
    var watch = Stopwatch.StartNew();
    var path = file + ".next";
    using (var stream = File.Create(path))
    {
        using (var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true))
            foreach (var row in keep) writer.Write(row + "\n");
        stream.Flush(true);
    }
    var peakFile = size + new FileInfo(path).Length;
    File.Move(path, file, true);
    var rewrite = watch.Elapsed.TotalMilliseconds;
    watch.Restart();
    StorageDatabase.Execute(db, $"DELETE FROM journal WHERE pos < {positions[drop]}");
    var cut = watch.Elapsed.TotalMilliseconds;
    var peakSql = Space(dbPath);
    StorageDatabase.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
    var checkpointed = watch.Elapsed.TotalMilliseconds;
    if (!File.ReadLines(file).SequenceEqual(keep) || !Read(db, 0).SequenceEqual(keep)) throw new InvalidDataException();
    Console.WriteLine($"cut {label} {rewrite:F3} {cut:F3} {checkpointed:F3} {peakFile} {peakSql} {Space(dbPath)}");
    samples.AddRange(rows.Take(rows.Length - 1));
}
if (rollbackOnly) return;
if (samples.Count == 0) throw new InvalidDataException("No journals");
if (readsOnly) return;
var streamRows = Enumerable.Range(0, 400).Select(i => samples[i * samples.Count / 400]).ToArray();
Console.WriteLine($"traffic {streamRows.Length} {streamRows.Sum(Encoding.UTF8.GetByteCount)}");
string[] modes = stagger ? ["shared", "separate"] : ["buffered", "flush", "shared", "separate"];
for (var round = 0; round < 4; round++)
    for (var index = 0; index < modes.Length; index++)
        Traffic(modes[(index + round) % modes.Length], round, streamRows, output, stagger);

static IEnumerable<JsonObject> StreamModel(SqliteConnection db)
{
    var model = new JournalUpdateFormat.ModelReader();
    var terminal = new JournalTerminalDelta();
    using var command = db.CreateCommand();
    command.CommandText = "SELECT body FROM journal WHERE session=1 ORDER BY pos";
    using var reader = command.ExecuteReader();
    while (reader.Read())
        yield return model.Read((JsonObject)terminal.Read(JsonNode.Parse(reader.GetString(0))!));
}

static void Rollback(string file, string label)
{
    // Isolate writer compatibility from retention. The inputs may already exceed
    // today's entry limit. Let both copies perform normal legacy position repair.
    const int limit = 1000000;
    var control = file + ".control";
    File.Copy(file, control);
    var baseline = new SessionJournal(control, limit, writeV2Records: false);
    var rollback = new SessionJournal(file, limit, writeV2Records: false);
    var start = rollback.CaptureReplay().Position;
    var prefix = File.ReadAllLines(file);
    if (start != baseline.CaptureReplay().Position || !prefix.SequenceEqual(File.ReadLines(control)))
        throw new InvalidDataException("Initial repair mismatch");

    static JsonObject Message(int i) => new()
    {
        ["sessionUpdate"] = "user_message_chunk",
        ["messageId"] = $"probe-{i}",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = "repeated probe input" }
    };
    for (int i = 1; i <= 3; i++)
    {
        baseline.Append(Message(i));
        if (i == 2)
        {
            File.AppendAllText(file, "{\"sessionUpdate\":");
            rollback.Append(Message(i));
        }
        else new SessionJournal(file, limit, writeV2Records: true).Append(Message(i));

        var snapshot = new SessionJournal(file, limit).CaptureReplay();
        var expected = baseline.CaptureReplay();
        var rows = File.ReadAllLines(file);
        if (snapshot.Position != start + i || rows.Length != prefix.Length + i ||
            !prefix.SequenceEqual(rows.Take(prefix.Length)) ||
            JsonNode.Parse(rows[^1])!.AsObject().ContainsKey(JournalUpdateFormat.Marker) != (i != 2) ||
            Digest(snapshot.V1()) != Digest(expected.V1()) ||
            Digest(snapshot.Model()) != Digest(expected.Model()))
            throw new InvalidDataException($"Rollback mismatch at step {i}");
    }
    Console.WriteLine($"rollback {label} {prefix.Length} ok");
}

static string Digest(IEnumerable<JsonNode> rows)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var row in rows) hash.AppendData(Encoding.UTF8.GetBytes(row.ToJsonString() + "\n"));
    return Convert.ToHexString(hash.GetHashAndReset());
}

static long Space(string file) => new[] { file, file + "-wal", file + "-shm" }
    .Where(File.Exists).Sum(p => new FileInfo(p).Length);

static void Create(SqliteConnection db) =>
    StorageDatabase.Execute(db, "CREATE TABLE journal(session INTEGER, pos INTEGER, body TEXT NOT NULL, PRIMARY KEY(session,pos)) WITHOUT ROWID");

static SqliteCommand Insert(SqliteConnection db)
{
    var put = db.CreateCommand();
    put.CommandText = "INSERT INTO journal VALUES(1,$pos,$body)";
    put.Parameters.Add("$pos", SqliteType.Integer);
    put.Parameters.Add("$body", SqliteType.Text);
    put.Prepare();
    return put;
}

static void Add(SqliteCommand put, long position, string body)
{
    put.Parameters[0].Value = position;
    put.Parameters[1].Value = body;
    if (put.ExecuteNonQuery() != 1) throw new InvalidDataException();
}

static string[] Read(SqliteConnection db, long after)
{
    using var command = db.CreateCommand();
    command.CommandText = "SELECT body FROM journal WHERE session=1 AND pos>$after ORDER BY pos";
    command.Parameters.AddWithValue("$after", after);
    using var reader = command.ExecuteReader();
    var lines = new List<string>();
    while (reader.Read()) lines.Add(reader.GetString(0));
    return lines.ToArray();
}

static SessionJournal.ReplaySnapshot Snapshot(SqliteConnection db, long last) => new(last, Read(db, 0));

static void Traffic(string mode, int round, string[] rows, string output, bool stagger)
{
    var dir = Directory.CreateDirectory(Path.Combine(output, $"{mode}-{round}")).FullName;
    var main = Path.Combine(dir, "gorynych.db");
    var file = Path.Combine(dir, "events.jsonl");
    var sql = mode is "shared" or "separate";
    var path = mode == "shared" ? main : Path.Combine(dir, "journal.db");
    using var anchor = StorageDatabase.Open(main);
    using var db = sql ? StorageDatabase.Open(path) : null;
    if (db is not null) Create(db);
    using var put = db is null ? null : Insert(db);
    var mailbox = new MailboxStore(main);
    mailbox.Accept("warm", "a", "b", "warm");
    var mail = new double[rows.Length];
    var append = new double[rows.Length];
    var wait = new double[rows.Length];
    using var sync = new Barrier(2);
    void Meet()
    {
        if (!sync.SignalAndWait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
    }
    var worker = Task.Factory.StartNew(() =>
    {
        for (int i = 0; i < rows.Length; i++)
        {
            Meet();
            if (stagger) Thread.Sleep(2);
            var start = Stopwatch.GetTimestamp();
            mailbox.Accept($"mail-{i}", "a", "b", "concurrent mailbox write");
            mail[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }, TaskCreationOptions.LongRunning);
    long peak = 0;
    var io = Io();
    for (int i = 0; i < rows.Length; i++)
    {
        Meet();
        var start = Stopwatch.GetTimestamp();
        if (db is null)
        {
            using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read, 1);
            stream.Write(Encoding.UTF8.GetBytes(rows[i] + "\n"));
            if (mode == "flush") stream.Flush(true);
        }
        else
        {
            using var tx = db.BeginTransaction(deferred: false);
            wait[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            put!.Transaction = tx;
            Add(put, i + 1, rows[i]);
            tx.Commit();
        }
        append[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        peak = Math.Max(peak, Space(main) + (db is null ? new FileInfo(file).Length : mode == "shared" ? 0 : Space(path)));
    }
    worker.GetAwaiter().GetResult();
    var written = Io().Written - io.Written;
    if (!(db is null ? File.ReadAllLines(file) : Read(db, 0)).SequenceEqual(rows) ||
        Convert.ToInt32(StorageDatabase.Scalar(anchor, "SELECT COUNT(*) FROM mailbox_entries")) != rows.Length + 1)
        throw new InvalidDataException("Concurrent writes lost");
    Console.WriteLine($"writes {mode} {round} {written} {peak}");
    for (int i = 0; i < rows.Length; i++)
        Console.WriteLine($"pair {mode} {round} {i} {append[i]:F4} {mail[i]:F4} {wait[i]:F4}");
}

static (long Read, long Written) Io()
{
    if (!OperatingSystem.IsWindows()) return default;
    var counters = new long[6];
    if (!GetProcessIoCounters(new IntPtr(-1), counters)) throw new InvalidOperationException();
    return (counters[3], counters[4]);
}

[DllImport("kernel32.dll")]
static extern bool GetProcessIoCounters(IntPtr process, [Out] long[] counters);

// Abrupt process termination exercises recovery without normal disposal, not power failure.
static void AbruptExit(string stage)
{
    var dir = Directory.CreateTempSubdirectory("journal-exit-").FullName;
    Console.WriteLine(dir);
    Console.Out.Flush();
    var path = Path.Combine(dir, "test");
    if (stage is "partial" or "complete")
    {
        var journal = new SessionJournal(path, 100);
        journal.Append(new JsonObject { ["sessionUpdate"] = "session_info_update" });
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 1);
        stream.Write(Encoding.UTF8.GetBytes(stage == "partial" ? "{\"sessionUpd" :
            "{\"sessionUpdate\":\"session_info_update\",\"_meta\":{\"gorynych/position\":\"2\"}}\n"));
        stream.Flush(true);
        Environment.Exit(42);
    }
    var db = StorageDatabase.Open(path);
    Create(db);
    StorageDatabase.Execute(db, "PRAGMA wal_autocheckpoint=0; PRAGMA cache_size=8");
    var put = Insert(db);
    Add(put, 1, "base");
    var reader = StorageDatabase.OpenReadOnly(path);
    var snapshot = reader.BeginTransaction(deferred: true);
    StorageDatabase.Scalar(reader, "SELECT COUNT(*) FROM journal", snapshot);
    var tx = db.BeginTransaction(deferred: false);
    put.Transaction = tx;
    Add(put, 2, new string('x', 500000));
    if (stage == "uncommitted") Environment.Exit(42);
    tx.Commit();
    if (stage == "committed") Environment.Exit(42);
    if (stage == "blocked")
    {
        var exit = new Thread(() => { Thread.Sleep(150); Environment.Exit(42); });
        exit.Start();
        StorageDatabase.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
        Environment.Exit(43);
    }
    snapshot.Dispose();
    reader.Dispose();
    StorageDatabase.Execute(db, "PRAGMA wal_checkpoint(TRUNCATE)");
    Environment.Exit(42);
}

static void CheckRecovery()
{
    foreach (var stage in new[] { "partial", "complete", "uncommitted", "committed", "blocked", "checkpointed" })
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName) == "dotnet")
            info.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("--exit-probe");
        info.ArgumentList.Add(stage);
        using var child = Process.Start(info)!;
        var dir = child.StandardOutput.ReadLine()!;
        if (!child.WaitForExit(20000) || child.ExitCode != 42) throw new InvalidOperationException(stage);
        var path = Path.Combine(dir, "test");
        if (stage is "partial" or "complete")
        {
            var journal = new SessionJournal(path, 100);
            if (journal.ReadAll().Count != (stage == "partial" ? 1 : 2)) throw new InvalidDataException(stage);
        }
        else
        {
            using var db = StorageDatabase.Open(path);
            var expected = stage == "uncommitted" ? new[] { "base" } : new[] { "base", new string('x', 500000) };
            if (!Read(db, 0).SequenceEqual(expected) || (string?)StorageDatabase.Scalar(db, "PRAGMA integrity_check") != "ok")
                throw new InvalidDataException(stage);
        }
        Console.WriteLine($"recovered {stage} {dir}");
    }
}
