"""Read the scripted history, adapter calls and Zed boundary without opening a service."""

import json
from pathlib import Path
from uuid import UUID

from native_pilot_check import check_restart, require, rows

ROWS = 640
STEER = "_session/steering"
PROMPT = "session/prompt"
RESUME = "session/resume"


def message(kind, key, text):
    return dict(sessionUpdate=kind + "_message", messageId=key, content=[dict(type="text", text=text)])


def prior(i):
    return message("agent", f"prior-{i}", f"Amber history {i + 1} of {ROWS}")


def check(home: Path):
    catalog = json.loads((home / "pilot.json").read_text(encoding="utf-8-sig"))
    require([s["title"] for s in catalog] == ["Amber", "Blue", "Locked", "Outside"], "Unexpected catalog.")
    ids = [s["sessionId"] for s in catalog]
    root = ids[0]
    require(len(set(ids)) == 4 and (home / "root.txt").read_text() == root, "Wrong fixture addresses.")
    require((home / "paused").read_text() == "hold-steered-turn", "Missing pause after Steer.")
    require(all((home / name).is_file() for name in ("injected", "lost", "release", "stop")), "Incomplete run.")
    calls = rows(home / "calls.jsonl")
    after = check_calls(calls, ids, catalog[0]["cwd"])
    service = home / "service"
    check_restart(service, [root], after)
    require(not any((service / name).exists() for name in ("gorynych.db", "journal", "mailbox.json"))
            and not list(service.rglob("*.jsonl")), "Unexpected service persistence.")
    history = rows(home / "pilot-events.jsonl")
    require(len(history) == ROWS + 13, "Unexpected number of adapter messages.")
    for i, session in enumerate(catalog):
        require([r["sessionId"] for r in history[i * 2:i * 2 + 2]] == [ids[i], ids[i]], "Wrong seed route.")
    require(all(r["sessionId"] == root for r in history[8:]), "Another tab received a message.")
    source = [r["update"] for r in history if r["sessionId"] == root]
    key = source[-4]["messageId"]
    require(str(UUID(key)) == key, "Missing Steer identity.")
    # Only the native correction has fake private correlation metadata.
    source[-4].pop("_meta", None)
    expected = [message("user", "input-1", "Same sample question."), message("agent", "answer-1", "Amber reply 1")]
    expected.extend(prior(i) for i in range(ROWS))
    expected.extend([message("user", "input-2", "start 207"), message("user", key, "update 207"),
                     message("agent", "answer-" + key, "received " + key),
                     message("user", "input-4", "back 207"), message("agent", "answer-4", "Amber reply 4")])
    require(source == expected, "The native messages differ in ID, text, role or order.")
    check_editor(rows(home / "editor.jsonl"), root, expected, after)
    return f"Amber replay {len(source) - 5} then {len(source) - 2}, Steer {key}, two prompts, no cancel."


def check_calls(calls, ids, workspace):
    require(calls and len({c["pid"] for c in calls}) == 1 and calls[0]["method"] == "initialize"
            and calls[0]["params"]["protocolVersion"] == 2, "Expected one continuous ACP v2 adapter.")
    root = ids[0]
    # The operator may visit a neighbouring tab before reloading Amber.
    # Reload must still make a new upstream request for Amber itself.
    after, operations = [], []
    for call in calls[1:]:
        method, p = call["method"], call["params"]
        if method == "session/list":
            continue
        if method == RESUME:
            require(p["replayFrom"] == {"type": "start"} and p["cwd"] == workspace
                    and not p.get("mcpServers"), "Unexpected resume.")
            if operations:
                after.append(p["sessionId"])
                if p["sessionId"] in ids[1:3]:
                    require(len(operations) == 3, "Unexpected neighbour opening.")
                    continue
        require(p["sessionId"] == root and method in (RESUME, PROMPT, STEER), "Unexpected adapter call.")
        operations.append((method, p))
    require([m for m, _ in operations] == [RESUME, PROMPT, STEER, RESUME, PROMPT], "Unexpected input or replay.")
    for index, text in [(1, "start 207"), (2, "update 207"), (4, "back 207")]:
        p = operations[index][1]
        require(p["prompt"] == [dict(type="text", text=text)] and "idempotencyKey" not in p, "Wrong input.")
    require(operations[2][1]["_meta"] == {"steering": {"idleBehavior": "promptRequired"}}, "Unexpected Steer.")
    return after


def check_editor(frames, root, source, after):
    """Match both replays and all live messages, including raw duplicate rows."""
    events, pending, opened, prompts = [], {}, [], []
    for entry in frames:
        rpc = entry["rpc"]
        method, key = rpc.get("method"), rpc.get("id")
        if entry["direction"] == "request":
            require(key is not None and key not in pending, "Missing or duplicate request ID.")
            pending[key] = method
            if method == RESUME:
                opened.append(rpc["root"])
                if rpc["root"] != root:
                    pending[key] = "neighbour"
                    continue
            if method in (PROMPT, STEER):
                require(rpc["root"] == root, "Unexpected input route.")
            if method == STEER:
                require(prompts == ["input-2"], "Steer before the initial prompt response.")
            if method != "session/list":
                events.append(method)
        elif method == "session/update":
            p = rpc["params"]
            if p["sessionId"] != root:
                require(p["sessionId"] in after, "Unexpected editor route.")
                continue
            update = p["update"]
            if update["sessionUpdate"] == "session_info_update":
                meta = update["_meta"]
                require(meta["gorynych/interactivity"] == "read-only" and
                        "reopen" in meta["gorynych/interactivityReason"], "Missing recovery instruction.")
                events.append("locked")
            else:
                events.append(update)
        elif key is not None:
            require(key in pending and "error" not in rpc, "Unexpected RPC response.")
            answer = rpc["result"]
            action = pending.pop(key)
            if action == RESUME:
                require(answer["sessionId"] == root, "Wrong resume answer.")
                events.append("opened")
            elif action == STEER:
                require(answer == {"outcome": "injected"}, "Missing Steer confirmation or leaked metadata.")
                events.append("injected")
            elif action == PROMPT:
                # The ordinary prompt receipt can race the native echo.
                prompts.append(answer["messageId"])
            elif action == "initialize":
                require(answer["protocolVersion"] == 2, "Wrong protocol version.")
    require(prompts == ["input-2", "input-4"], "Missing or wrong prompt receipt.")
    require(not pending and opened == [root, *after], "Incomplete or different editor openings.")
    marker = dict(sessionUpdate="replay_complete")
    idle = dict(sessionUpdate="state_update", state="idle", background=[])
    running = dict(idle, state="running")
    unknown = dict(sessionUpdate="state_update", state="unknown")
    expected = ["initialize", RESUME, *source[:-5], marker, idle, "opened",
                PROMPT, source[-5], running, STEER, source[-4], "injected", "locked", unknown,
                "initialize", RESUME, *source[:-2], marker, idle, "opened",
                PROMPT, source[-2], running, source[-1], dict(idle, stopReason="end_turn")]
    require(events == expected, "Editor order, content, activity or replay boundaries differ.")
