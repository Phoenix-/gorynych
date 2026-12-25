using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

internal sealed partial class SqliteInputQueue
{
    static void InitializeDrain(SqliteConnection db) => StorageDatabase.Execute(db, """
        CREATE TABLE IF NOT EXISTS hosted_input_drains(
            root TEXT NOT NULL, session TEXT NOT NULL, incarnation TEXT NOT NULL,
            drained INTEGER NOT NULL CHECK(drained IN (0,1)),
            PRIMARY KEY(root,session,incarnation)
        );
        CREATE TRIGGER IF NOT EXISTS hosted_block_closing BEFORE INSERT ON hosted_inputs
        WHEN EXISTS(SELECT 1 FROM hosted_input_drains WHERE root=NEW.root
            AND session=NEW.session AND incarnation=NEW.incarnation) BEGIN
            SELECT RAISE(ABORT,'Closing hosted input chat');
        END;
        CREATE TRIGGER IF NOT EXISTS hosted_block_closing_claim BEFORE UPDATE OF attempt ON hosted_inputs
        WHEN NEW.attempt IS NOT NULL AND OLD.attempt IS NULL AND EXISTS(
            SELECT 1 FROM hosted_input_drains WHERE root=NEW.root
            AND session=NEW.session AND incarnation=NEW.incarnation) BEGIN
            SELECT RAISE(ABORT,'Closing hosted input chat');
        END;
        """);

    static bool Closing(SqliteCommand cmd)
    {
        cmd.CommandText = $"""
            SELECT 1 FROM hosted_input_drains WHERE {Scope}
            UNION ALL SELECT 1 FROM hosted_retired_chats WHERE {Scope}
            """;
        return cmd.ExecuteScalar() != null;
    }

    internal bool IsClosing(InputChat chat) => Transaction(chat, false, Closing);

    // Monotone even if the caller is cancelled or dies before waiting.
    internal bool BeginDrain(InputChat chat) => Transaction(chat, true, cmd =>
    {
        if (Closing(cmd)) return false;
        cmd.CommandText = """
            INSERT INTO hosted_input_drains(root,session,incarnation,drained)
            VALUES($root,$session,$incarnation,0)
            """;
        return cmd.ExecuteNonQuery() == 1;
    });

    // Includes drained incarnations until the owner commits retirement.
    internal IReadOnlyList<InputChat> ClosingChats(string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(prefix);
        using var db = StorageDatabase.OpenReadOnly(path);
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$prefix", prefix);
        cmd.CommandText = """
            SELECT root,session,incarnation FROM hosted_input_drains
            WHERE instr(incarnation,$prefix)=1 ORDER BY root,session,incarnation
            """;
        using var reader = cmd.ExecuteReader();
        List<InputChat> chats = [];
        while (reader.Read()) chats.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return chats;
    }

    // Per-incarnation identity. Keep the empty file stable across processes.
    // OS handles disappear on process death, unlike a persisted active counter.
    FileStream Lease(InputChat chat, FileShare share)
    {
        var key = Key(chat.Root) + "\0" + Key(chat.Session) + "\0" + Key(chat.Incarnation);
        var name = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(key)));
        var directory = path + ".hosted-dispatch";
        Directory.CreateDirectory(directory);
        return new FileStream(Path.Combine(directory, name), FileMode.OpenOrCreate, FileAccess.Read, share);
    }

    static bool Busy(IOException e) => OperatingSystem.IsWindows()
        ? e.HResult == unchecked((int)0x80070020)
        : e.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);

    // The final admission decision is TryClaim, inside the write transaction.
    // Hold this handle through all external I/O and settlement, never a DB lock.
    internal IDisposable? EnterDispatch(InputChat chat)
    {
        FileStream held;
        try { held = Lease(chat, FileShare.Read); }
        catch (IOException e) when (Busy(e) && IsClosing(chat)) { return null; }
        try
        {
            if (!IsClosing(chat)) return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
        held.Dispose();
        return null;
    }

    internal async Task DrainAsync(InputChat chat, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeginDrain(chat);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            FileStream exclusive;
            try { exclusive = Lease(chat, FileShare.None); }
            catch (IOException e) when (Busy(e))
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                continue;
            }
            using (exclusive)
            {
                ct.ThrowIfCancellationRequested();
                Transaction(chat, true, cmd =>
                {
                    cmd.CommandText = $"UPDATE hosted_input_drains SET drained=1 WHERE {Scope}";
                    return cmd.ExecuteNonQuery();
                });
            }
            return;
        }
    }
}
