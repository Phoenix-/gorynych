namespace Gorynych.Service;

internal sealed partial class NativeIngress
{
    // One retained window. Different sessions can finish replay in either order.
    // Split the wire at the first marker, so even live rows interleaved with
    // another session's history fit in the suffix position range.
    internal (Batch Opening, Batch Later)? ReadResumeWindow(string root)
    {
        Entry[] rows;
        long floor, accepted;
        int start;
        lock (gate)
        {
            if (!resumes.TryGetValue(root, out var marker) || marker.AcceptedAt is not long at ||
                marker.ReplayEnd is not long end || end > at) return null;
            rows = retained.ToArray();
            start = Array.FindIndex(rows, entry => ReferenceEquals(entry, marker));
            if (start < 0) return null;
            floor = position - rows.Length;
            accepted = at;
        }

        var pending = new HashSet<string>(StringComparer.Ordinal) { root };
        var announced = new HashSet<string>(StringComparer.Ordinal) { root };
        var otherRoutes = new HashSet<string>(StringComparer.Ordinal);
        var atAcceptance = new Projection(root);
        var bases = new HashSet<(string Session, string Kind, string Id)>();
        var opening = new List<NativeSessionUpdate>();
        var later = new List<NativeSessionUpdate>();
        Cursor? first = null;
        for (int i = start + 1; i < rows.Length; i++)
        {
            var entry = rows[i];
            if ((entry.Owner ?? entry.Session) != root)
            {
                // A notification preceding the announcement may have been
                // attributed to its own root. Never discard such a conflict.
                if (announced.Contains(entry.Session)) return null;
                otherRoutes.Add(entry.Session);
                continue;
            }
            var id = entry.Session;
            if (entry.Json == null || !announced.Contains(id) || (entry.Owner == null) != (id == root)) return null;
            var row = entry.Decode();
            var kind = UpdateMetadata.Text(row.Update["sessionUpdate"]);
            var pos = floor + i + 1;
            (first == null ? opening : later).Add(row);
            if (kind == "replay_complete")
            {
                if (pos > accepted || row.History || !pending.Remove(id)) return null;
                first ??= new(connection, root, pos);
                continue;
            }
            if (row.History != pending.Contains(id)) return null;
            if (kind == "subagent_update")
            {
                // A new child after the matched replay needs separate provenance.
                if (!row.History || SubagentRouting.Announcement(row.Update) is not { Length: > 0 } child ||
                    otherRoutes.Contains(child) || !announced.Add(child)) return null;
                pending.Add(child);
            }
            else if (row.History)
            {
                var (entity, key, field) = ReplayFields(kind);
                if (entity == null || UpdateMetadata.Text(row.Update[key!]) is not { Length: > 0 } value) return null;
                if (kind != entity)
                {
                    if (!bases.Contains((id, entity, value))) return null;
                }
                else if (row.Update[field!] != null) bases.Add((id, entity, value));
            }
            if (pos <= accepted && !atAcceptance.Apply(entry with { History = false }, row.Update, opening: false))
                return null;
        }
        if (first == null || pending.Count != 0 || !atAcceptance.Complete) return null;
        return (new Batch(first.Value, false, opening),
            new Batch(new(connection, root, floor + rows.Length), false, later));
    }
}
