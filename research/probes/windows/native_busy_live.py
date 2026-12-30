"""Verify NativeProcessPilotBusyReconnectLive captures without a service or model."""

import argparse
import copy
from datetime import datetime
from pathlib import Path
import re

from native_peer_trace import messages, read, require, transcript
from native_pilot_check import rows


def lifecycle(folder, profile):
    def logs(name):
        return "\n".join(p.read_text(encoding="utf-8-sig")
                         for p in sorted((folder / "logs").glob(name + "-*.log")))

    service = logs("service")
    host = logs("host-" + profile)
    starts = re.findall(r" INF service (\S+) starting, pid (\d+), pipe ([^,]+),", service)
    hosts = re.findall(rf" INF host {re.escape(profile)} (\S+) starting, pid (\d+), pipe ([^,]+),", host)
    require(len(starts) == 3 and len(hosts) == 2, "unexpected service or host count")
    (identity, pid, pipe), (again, replacement, route), (last, _, cold) = starts
    (first_host, first_pid, address), (last_host, last_pid, other) = hosts
    require(identity == again == last and pid != replacement and pipe == route == address
            and cold == other != pipe and first_host != last_host and first_pid != last_pid,
            "wrong host or service replacement")
    require("exiting; 1 turns go on in their hosts" in service and
            re.findall(rf" INF {re.escape(profile)}: host (\S+) takeover phases", service)
            == [first_host, first_host, last_host], "active host did not survive service restart")
    require(re.findall(rf" INF host {re.escape(profile)} (\S+) exits \(0\)", host)
            == [first_host, last_host], "incomplete host shutdown")
    require(not list(folder.rglob("*.jsonl")) and not list(folder.glob("gorynych.db*")),
            "unexpected service storage")


def capture(home):
    info = (home / "root.txt").read_text(encoding="utf-8-sig").splitlines()
    lifecycle(home / "service", info[2])
    calls, acks, source = read(home)
    through = int((home / "busy-through.txt").read_text())
    return dict(info=info, calls=calls, acks=acks, source=source, through=through,
                **{name: rows(home / (name + ".jsonl"))
                   for name in ("steers", "stale", "reload", "continued", "cold")})


def markers(rows):
    return [i for i, row in enumerate(rows) if row["sessionUpdate"] == "replay_complete"]


def states(rows):
    return [r for r in rows if r["sessionUpdate"] == "state_update"]


def check(data):
    root, cwd, profile, initial, seed, edit, back = data["info"]
    calls, source, through = data["calls"], data["source"], data["through"]
    require(profile in ("codex-acp", "claude-acp") and root, "unrecognized fixture")
    require([c["method"] for c in calls if c["method"] != "session/list"] ==
            ["initialize", "session/resume", "session/prompt", "_session/steering",
             "session/resume", "session/prompt", "initialize", "session/resume"], "adapter calls")
    cold = next(i for i, c in enumerate(calls) if i and c["method"] == "initialize")
    require(len({c["pid"] for c in calls[:cold]}) == len({c["pid"] for c in calls[cold:]}) == 1
            and calls[0]["pid"] != calls[-1]["pid"], "wrong adapter replaced")
    for call in calls:
        if call["method"] == "session/resume":
            params = call["params"]
            require(params["cwd"] == cwd and params["sessionId"] == root
                    and params["replayFrom"] == {"type": "start"} and not params["mcpServers"],
                    "resume target or cursor")
    ack, follow = data["acks"]
    steer, = data["steers"]
    require(steer["outcome"] == "injected" and not steer.get("error"), "steer refused")
    keys = [ack["messageId"], steer["id"], follow["messageId"]]
    require(all(keys) and initial and len(set([initial] + keys)) == 4, "ambiguous receipt")
    sends = [c["params"] for c in calls if c["method"] in ("session/prompt", "_session/steering")]
    require(sends[1]["_meta"] == {"steering": {"idleBehavior": "promptRequired"}}, "unsafe steer")
    expected = []
    for key, params in zip(keys, sends, strict=True):
        text, = params["prompt"]
        require(text["type"] == "text" and params["sessionId"] == root and "idempotencyKey" not in params,
                "unexpected input or target")
        expected.append((key, text["text"]))
    require(re.fullmatch(r"EDIT[0-9a-f]{10}", edit) and re.fullmatch(r"BACK[0-9a-f]{10}", back)
            and edit in expected[1][1] and edit not in expected[0][1] and back in expected[2][1],
            "wrong correction or follow-up")

    a, b, c = markers(source)
    e, f = [i for i, row in enumerate(source) if row.get("stopReason") is not None]
    require(a < through <= e < b < f < c, "lost coverage outside the open turn")
    for i in (e, f):
        require(source[i]["state"] == "idle" and source[i]["stopReason"] == "end_turn"
                and source[i]["background"] == [], "turn failed or still busy")
    require(not any(r["sessionUpdate"].startswith(("tool_call", "terminal_", "subagent_"))
                    for r in source), "unexpected tool or subagent")
    original, = messages(source[:a], "user_message")
    require(original[0] == initial and "+" * (90 * 1024) in original[1]
            and messages(source[:a], "agent_message")[-1][1].strip() == seed, "missing long opening")
    require(messages(source[a + 1:through], "user_message") == expected[:2]
            and states(source[:through])[-1]["state"] == "running", "missing echo on the active turn")
    require(messages(source[b + 1:f + 1], "user_message") == expected[2:]
            and not transcript(source[c + 1:]), "unexpected live input")
    first = transcript(source[:e + 1])
    final = transcript(source[e + 1:f + 1])
    require(messages(source[:e + 1], "user_message") == [original] + expected[:2]
            and messages(source[e + 1:f + 1], "user_message") == [original] + expected
            and first == transcript(source[e + 1:b]) and final == transcript(source[f + 1:c]),
            "native ID, order or text changed on replay")
    require(first[-1][0] == final[-1][0] == "agent_message" and first[-1][2].strip().endswith(edit)
            and final[-1][2].strip() == back, "response did not follow correction or next input")

    stale = data["stale"]
    locked, unknown = stale[-2:]
    require(locked["sessionUpdate"] == "session_info_update"
            and locked["_meta"]["gorynych/interactivity"] == "read-only"
            and "Reload Agent" in locked["_meta"]["gorynych/interactivityReason"]
            and unknown == dict(sessionUpdate="state_update", state="unknown")
            and not any("stopReason" in state for state in states(stale)), "stale view or fake idle")
    require(messages(stale, "user_message") == [original] + expected[:2], "lost or extra editor input")
    # Agent output can continue at the source while the bridge is disconnected.
    seen, sent = transcript(stale), transcript(source[:through])
    prefix = sent[:len(seen)]
    require(len(prefix) == len(seen) and seen[:-1] == prefix[:-1] and seen[-1][:2] == prefix[-1][:2]
            and prefix[-1][2].startswith(seen[-1][2]), "stale connection differs from the native prefix")
    for name, history, latest in (("stale", transcript(source[:a]), seen), ("reload", first, first),
                                  ("continued", first, final), ("cold", final, final)):
        view = data[name]
        marker, = markers(view)
        require(transcript(view[:marker]) == history and transcript(view) == latest,
                "bridge transcript or boundary changed in " + name)
        current = states(view[marker + 1:])[0]
        require(current["state"] == "idle" and current["background"] == [], "uncertain opening in " + name)
    return len(final)


def check_reads(source, bounds, views, history):
    require([b["method"] for b in bounds] == ["session/resume", "session/close", "session/resume"]
            and all(b["ok"] is True for b in bounds), "missing or failed native reply")
    first, second = markers(source)
    opened, closed, reopened = (b["through"] for b in bounds)
    require(first < opened <= closed <= second < reopened <= len(source), "wrong reply boundaries")
    require(transcript(source[:first]) == history == transcript(source[closed:second])
            and not transcript(source[first + 1:closed]) and not transcript(source[second + 1:]),
            "changed messages on reopen")

    def snapshots(window):
        return [(s["state"], s.get("background")) for s in states(window)]

    for view, marker, end in zip(views, (first, second), (opened, reopened), strict=True):
        expected = snapshots(source[marker + 1:end])
        require(expected and expected[-1] == ("idle", []), "no confirmed idle at native reply")
        boundary, = markers(view)
        require(not states(view[:boundary]) and transcript(view[:boundary]) == history
                and not transcript(view[boundary + 1:]), "wrong client replay")
        actual = snapshots(view[boundary + 1:])
        require(actual[:len(expected)] == expected and actual[-1] == ("idle", []),
                "different state at the client")
    return [s["state"] for s in states(source[second + 1:reopened])]


def check_idle(folder, data, automatic, guards):
    root, cwd, profile = data["info"][:3]
    calls = rows(folder / "calls.jsonl")
    require([c["method"] for c in calls if c["method"] != "session/list"] ==
            ["initialize", "session/resume", "session/close", "session/resume"],
            "unexpected calls on idle reopen")
    require(len({c["pid"] for c in calls}) == 1, "idle unload replaced the adapter")
    for call in calls:
        if call["method"] in ("session/close", "session/resume"):
            params = call["params"]
            require(params["sessionId"] == root, "idle check used another session")
            if call["method"] == "session/resume":
                require(params["cwd"] == cwd and params["replayFrom"] == {"type": "start"}
                        and not params["mcpServers"], "idle replay parameters")
    source = rows(folder / "source.jsonl")
    bounds = rows(folder / "bounds.jsonl")
    views = [rows(folder / (name + ".jsonl")) for name in ("opened", "reopened")]
    history = transcript(data["cold"])
    sequence = check_reads(source, bounds, views, history)
    if guards:
        wrong = copy.deepcopy(bounds)
        wrong[-1]["through"] = markers(source)[1] + 1
        for replies, readers in ((wrong, views), (bounds, [views[0], views[1][:-1] + [
                {"sessionUpdate": "state_update", "state": "unknown"}]])):
            try:
                check_reads(source, replies, readers, history)
            except ValueError:
                continue
            raise AssertionError("an unconfirmed reopen passed")

    service = folder / "service"
    logs = "\n".join(p.read_text(encoding="utf-8-sig") for p in sorted((service / "logs").glob("service-*.log")))
    who = f" INF {profile} {root}: "
    lines = logs.splitlines()
    start, end = [i for i, line in enumerate(lines) if who + "opened in " in line]
    require(not list(service.rglob("*.jsonl")) and not list(service.glob("gorynych.db*")),
            "unexpected service storage on reopen")
    print(f"{profile} reopened with the same {len(history)} messages, states before reply {sequence}.")
    if not automatic:
        return
    close, = [i for i, line in enumerate(lines) if who + "unloaded from its agent" in line]
    require(start < close < end, "unload outside the two openings")
    left = next(line for line in reversed(lines[start:close]) if ": disconnected" in line)
    interval = datetime.fromisoformat(lines[close][:23]) - datetime.fromisoformat(left[:23])
    require(interval.total_seconds() >= 599, "early session unload")
    print(f"{profile} unloaded after {interval.total_seconds():.3f}s.")


def controls(data):
    def reject(alter):
        sample = copy.deepcopy(data)
        alter(sample)
        try:
            check(sample)
        except (ValueError, KeyError, IndexError, TypeError):
            return
        raise AssertionError("an altered reconnect trace passed")

    reject(lambda d: d["calls"].append(next(c for c in d["calls"] if c["method"] == "_session/steering")))
    reject(lambda d: d["calls"][-1]["params"].update(sessionId="other"))
    reject(lambda d: d["steers"][0].update(id="other"))
    reject(lambda d: d.update(through=len(d["source"])))
    reject(lambda d: d["stale"][-1].update(background=[]))
    reject(lambda d: d["stale"][-2]["_meta"].update({"gorynych/interactivity": "full"}))
    reject(lambda d: d["reload"].pop(markers(d["reload"])[0]))
    reject(lambda d: d["continued"].extend(d["reload"][:2]))
    reject(lambda d: next(r["content"] for r in d["cold"] if r["sessionUpdate"] == "user_message_chunk")
           .update(text="changed"))
    reject(lambda d: next(r for r in d["source"][d["through"]:] if r["sessionUpdate"] == "agent_message_chunk")
           .update(messageId="other"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("captures", nargs="+", type=Path)
    parser.add_argument("--check-guards", action="store_true")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--idle", type=Path, help="Timed unload and reopen directory for one writer capture")
    mode.add_argument("--close", type=Path, help="Explicit close and reopen directory for one writer capture")
    args = parser.parse_args()
    if (args.idle or args.close) and len(args.captures) != 1:
        parser.error("--idle and --close each need one original capture")
    for folder in args.captures:
        trace = capture(folder)
        count = check(trace)
        if args.check_guards:
            controls(trace)
        if args.idle or args.close:
            check_idle(args.idle or args.close, trace, bool(args.idle), args.check_guards)
        print(f"{trace['info'][2]} matched {count} messages across a service restart and a fresh host.")
