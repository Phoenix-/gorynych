using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class NativeTranscript
{
    // During a foreground turn the adapter can move work into and out of
    // background. Preserve its lists verbatim. This experiment does not own
    // detached work that survives the foreground or synthesize its outcome.
    readonly HashSet<(string, Entity)> declaredWork = [], finishedWork = [];
    readonly HashSet<string> mirrored = new(StringComparer.Ordinal);
    readonly Dictionary<(string Session, bool Mirror), IReadOnlyList<BackgroundWorkReference>> background = [];

    void ObserveWork(string session, Entity entity, JsonObject row)
    {
        declaredWork.Add((session, entity));
        if (entity.Kind == "terminal_update" ? row["exitStatus"] is not null :
            UpdateMetadata.Text(row["status"]) is "completed" or "failed" or "cancelled")
            finishedWork.Add((session, entity));
    }

    void ObserveMirror(string child, JsonObject row)
    {
        if (!row.TryGetPropertyValue("state", out var state)) return;
        if (state is null)
        {
            mirrored.Remove(child);
            background.Remove((child, true));
            return;
        }
        CheckState(child, state as JsonObject ?? throw Conductor.NativeHistoryUnavailable(), mirror: true);
        mirrored.Add(child);
    }

    void CheckState(string session, JsonObject row, bool mirror = false)
    {
        var state = UpdateMetadata.Text(row["state"]);
        var key = (session, mirror);
        if (state != "idle" && !(follow && state == "running") && !(session != root && state == "unknown") ||
            !BackgroundWorkSnapshot.TryParse(row["background"], out var list) ||
            list is null && background.ContainsKey(key))
            throw Conductor.NativeHistoryUnavailable();
        if (list is null or { Count: 0 })
        {
            background.Remove(key);
            return;
        }

        if (!includeWork || state != "running") throw Conductor.NativeHistoryUnavailable();
        var items = list.References;
        foreach (var item in items)
            if (!Listed(session, item, replay: !opened)) throw Conductor.NativeHistoryUnavailable();
        background[key] = items;
    }

    bool Listed(string session, BackgroundWorkReference item, bool replay)
    {
        var id = item.ReferenceId!;
        if (item.Type == "subagent")
            return parents.GetValueOrDefault(id) == session && (!replay || mirrored.Contains(id));
        if (item.Type is not ("terminal" or "tool_call")) return true; // Opaque work still counts.
        var key = (session, new Entity(item.Type == "terminal" ? "terminal_update" : "tool_call_update", id));
        return declaredWork.Contains(key) && !finishedWork.Contains(key);
    }

    // On a live wire a child can be listed before its first state mirror,
    // or a terminal can exit just before the list changes. Neither interval
    // is a valid resume snapshot. Only the joining client must retry.
    internal bool CanSnapshot => background.All(pair =>
        pair.Value.All(item => Listed(pair.Key.Session, item, replay: true)));
}
