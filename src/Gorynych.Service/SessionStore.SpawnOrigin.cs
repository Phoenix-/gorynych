using Microsoft.Data.Sqlite;

namespace Gorynych.Service;

// Immutable creation identity. The optional fields require independent Runtime evidence.
internal sealed record SpawnOrigin(string ChildId, string ParentId, string AssignmentId, string Generation,
    string? ParentRoute, string? ParentExecutionId, string? NativeToolCallId, string? ToolEvidenceSource);

internal enum SpawnOriginResult { Recorded, AlreadyRecorded, Conflict, Unknown }

public sealed partial class SessionStore
{
    // Never use historical evidence to authorize access or route messages.
    internal SpawnOrigin? ReadSpawnOrigin(string childId) => ReadSpawnOrigin(childId, null);

    internal SpawnOrigin? ReadSpawnOrigin(string childId, string? generation)
    {
        lock (gate)
        {
            sqlite.EnsureCertain();
            return sqlite.ReadOrigin(childId, generation);
        }
    }

    internal SpawnOriginResult TryRecordSpawnOrigin(SpawnOrigin origin)
    {
        static bool Invalid(string? value) => value is not null && string.IsNullOrWhiteSpace(value);
        static bool Conflicts(string? known, string? supplied) =>
            known is not null && supplied is not null && known != supplied;

        if (string.IsNullOrWhiteSpace(origin.ChildId) || string.IsNullOrWhiteSpace(origin.ParentId) ||
            string.IsNullOrWhiteSpace(origin.AssignmentId) || string.IsNullOrWhiteSpace(origin.Generation) ||
            Invalid(origin.ParentRoute) || Invalid(origin.ParentExecutionId) || Invalid(origin.NativeToolCallId) ||
            Invalid(origin.ToolEvidenceSource) || (origin.NativeToolCallId is null) != (origin.ToolEvidenceSource is null))
            return SpawnOriginResult.Unknown;

        lock (writeGate)
        lock (gate)
        {
            sqlite.EnsureCertain();
            // Only CommitSpawnAssignment can establish creation. Never guess a legacy generation.
            var known = sqlite.ReadOrigin(origin.ChildId, origin.Generation);
            if (known is null)
                return sqlite.ReadOrigin(origin.ChildId, null) is null ? SpawnOriginResult.Unknown : SpawnOriginResult.Conflict;
            if (known.ParentId != origin.ParentId || known.AssignmentId != origin.AssignmentId ||
                Conflicts(known.ParentRoute, origin.ParentRoute) || Conflicts(known.ParentExecutionId, origin.ParentExecutionId) ||
                Conflicts(known.NativeToolCallId, origin.NativeToolCallId) || Conflicts(known.ToolEvidenceSource, origin.ToolEvidenceSource))
                return SpawnOriginResult.Conflict;
            var merged = known with
            {
                ParentRoute = known.ParentRoute ?? origin.ParentRoute,
                ParentExecutionId = known.ParentExecutionId ?? origin.ParentExecutionId,
                NativeToolCallId = known.NativeToolCallId ?? origin.NativeToolCallId,
                ToolEvidenceSource = known.ToolEvidenceSource ?? origin.ToolEvidenceSource,
            };
            if (merged == known) return SpawnOriginResult.AlreadyRecorded;
            sqlite.Write([], [], merged, enrich: true);
            return SpawnOriginResult.Recorded;
        }
    }
}

internal sealed partial class SqliteSessionBackend
{
    internal SpawnOrigin? ReadOrigin(string child, string? generation)
    {
        try
        {
            using var db = StorageDatabase.OpenReadOnly(path);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT child_id,parent_id,assignment_id,generation,parent_route,execution_id,tool_id,tool_source
                FROM spawn_origins WHERE
                """ + (generation is null ? " current_child=$child" : " child_id=$child AND generation=$generation");
            cmd.Parameters.AddWithValue("$child", child);
            if (generation is not null) cmd.Parameters.AddWithValue("$generation", generation);
            using var row = cmd.ExecuteReader();
            string? Optional(int i) => row.IsDBNull(i) ? null : row.GetString(i);
            return row.Read() ? new SpawnOrigin(row.GetString(0), row.GetString(1), row.GetString(2),
                row.GetString(3), Optional(4), Optional(5), Optional(6), Optional(7)) : null;
        }
        catch (SqliteException e) { throw new IOException("Cannot read spawn origin", e); }
    }

    static void PutOrigin(SqliteConnection db, SqliteTransaction tx, SpawnOrigin origin, bool enrich)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = enrich ? """
            UPDATE spawn_origins SET parent_route=$route,execution_id=$execution,tool_id=$tool,tool_source=$source
            WHERE child_id=$child AND generation=$generation AND parent_id=$parent AND assignment_id=$assignment
                AND (parent_route IS NULL OR parent_route=$route) AND (execution_id IS NULL OR execution_id=$execution)
                AND (tool_id IS NULL OR tool_id=$tool) AND (tool_source IS NULL OR tool_source=$source)
            """ : """
            INSERT INTO spawn_origins(child_id,generation,parent_id,assignment_id,current_child,retained_parent)
            VALUES($child,$generation,$parent,$assignment,$child,(SELECT session_id FROM sessions WHERE session_id=$parent))
            """;
        cmd.Parameters.AddWithValue("$child", origin.ChildId);
        cmd.Parameters.AddWithValue("$generation", origin.Generation);
        cmd.Parameters.AddWithValue("$parent", origin.ParentId);
        cmd.Parameters.AddWithValue("$assignment", origin.AssignmentId);
        if (enrich)
        {
            cmd.Parameters.AddWithValue("$route", (object?)origin.ParentRoute ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$execution", (object?)origin.ParentExecutionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tool", (object?)origin.NativeToolCallId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", (object?)origin.ToolEvidenceSource ?? DBNull.Value);
        }
        if (cmd.ExecuteNonQuery() != 1) throw new IOException("Spawn origin changed during commit");
    }
}
