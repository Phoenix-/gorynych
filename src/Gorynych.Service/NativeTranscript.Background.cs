using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Service;

internal sealed partial class NativeTranscript
{
    // A foreground idle can still list terminals, tool calls and children.
    // Only the owner can clear a list.
    internal bool HasBackground => background.Count != 0;

    readonly HashSet<(string Session, Entity Work)> declaredWork = [], finishedWork = [];
    readonly HashSet<string> backgroundMirrors = new(StringComparer.Ordinal);
    readonly Dictionary<(string Session, bool Mirror), IReadOnlyList<BackgroundWorkReference>> background = [];

    void ObserveWork(string session, Entity entity, JsonObject row)
    {
        var done = entity.Kind == "terminal_update" ? row["exitStatus"] is not null :
            UpdateMetadata.Text(row["status"]) is "completed" or "failed" or "cancelled";
        if (streaming && done)
        {
            declaredWork.Remove((session, entity));
            return;
        }
        declaredWork.Add((session, entity));
        if (done) finishedWork.Add((session, entity));
    }

    void ObserveMirror(string child, JsonObject row)
    {
        if (!row.TryGetPropertyValue("state", out var state)) return;
        if (state is null)
        {
            // Removing the mirror says nothing about work it last listed.
            if (background.ContainsKey((child, true))) throw Conductor.NativeHistoryUnavailable();
            backgroundMirrors.Remove(child);
            return;
        }
        if (state is not JsonObject snapshot) throw Conductor.NativeHistoryUnavailable();
        CheckState(child, snapshot, mirror: true);
        // Keep a quiet child's association, but its last idle cannot
        // describe a subsequent background interval for the same ID.
        if (UpdateMetadata.Text(snapshot["state"]) == "idle" && snapshot["background"] is JsonArray { Count: 0 })
            backgroundMirrors.Remove(child);
        else backgroundMirrors.Add(child);
    }

    void CheckState(string session, JsonObject row, bool mirror = false, bool peerReset = false)
    {
        var state = UpdateMetadata.Text(row["state"]);
        var key = (session, mirror);
        bool valid = state switch
        {
            "idle" => true,
            "running" => follow,
            "requires_action" => includeWork && session == root,
            "unknown" => session != root || streaming && includeWork && !mirror && peerReset,
            _ => false,
        };
        if (!valid || !BackgroundWorkSnapshot.TryParse(row["background"], out var list) ||
            list is null && background.ContainsKey(key))
            throw Conductor.NativeHistoryUnavailable();
        if (list is null or { Count: 0 })
        {
            background.Remove(key);
            // ACP permits dropping unfinished declarations on an explicit
            // quiet snapshot. The owner can still be waiting on foreground
            // work during running or have a tool tied to a listed terminal.
            if (streaming && !mirror && state == "idle" && list is { Count: 0 } &&
                !background.ContainsKey((session, true)))
            {
                if (declaredWork.Count != 0) declaredWork.RemoveWhere(pair => pair.Session == session);
                declaredWork.TrimExcess();
            }
            return;
        }

        var items = list.References;
        if (!includeWork || state == "unknown" || state == "idle" &&
            (session != root || items.Any(item => item.Type is not ("subagent" or "terminal" or "tool_call"))))
            throw Conductor.NativeHistoryUnavailable();
        foreach (var item in items)
            if (!Listed(session, item, replay: !opened)) throw Conductor.NativeHistoryUnavailable();
        background[key] = items;
    }

    bool Listed(string session, BackgroundWorkReference item, bool replay)
    {
        var id = item.ReferenceId!;
        if (item.Type == "subagent")
            return parents.GetValueOrDefault(id) == session && (!replay || backgroundMirrors.Contains(id));
        if (item.Type is not ("terminal" or "tool_call")) return true; // Opaque work still counts.
        var key = (session, new Entity(item.Type == "terminal" ? "terminal_update" : "tool_call_update", id));
        return declaredWork.Contains(key) && !finishedWork.Contains(key);
    }

    // On a live wire a child can be listed before its first state mirror,
    // or a terminal can exit just before the list changes. Neither interval
    // is a valid resume snapshot. Only the joining client must retry.
    internal bool CanSnapshot => !AwaitingQuiet && background.All(pair =>
        pair.Value.All(item => Listed(pair.Key.Session, item, replay: true)));
}
