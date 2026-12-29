"""Offline verification of an isolated editor run and its two adapter traces."""

import copy
import json
from pathlib import Path
import re
import tempfile

from native_peer_trace import check_guards, conversation, read, require, transcript, tool_events, verify


TESTS = Path(tempfile.gettempdir()).resolve() / "gorynych-tests"
AGENTS = ("codex-acp", "claude-acp")
ROLES = ("parent", "child")


def run_folder(key):
    require(re.fullmatch("[a-f0-9]{32}", key), "Expected a test run ID.")
    home = TESTS / key
    require(home.resolve() == home, "Unexpected test folder.")
    return home


def endpoint(home, stage, role):
    require(stage in ("new", "read") and role in ROLES, "Unknown phase or role.")
    target = json.loads((home / f"{stage}-{role}.json").read_text(encoding="utf-8-sig"))
    workspace = Path(target["workspace"]).resolve()
    fixture = run_folder(target["fixture"])
    require(workspace == home / "workspace" and workspace.is_dir() and fixture != home and
            fixture.is_dir(), "Not an isolated workspace.")
    require(target["agent"] in AGENTS and re.fullmatch("gyn207-[0-9a-f]{32}", target["pipe"]) and
            target["root"] and isinstance(target["root"], str), "Unexpected endpoint.")
    return target


def check_boundary(home, stage, role, guards=False):
    info = endpoint(home, stage, role)
    with (home / f"{stage}-{role}.jsonl").open(encoding="utf-8-sig") as file:
        frames = [json.loads(line) for line in file]
    result = verify_boundary(info, stage, frames)
    if guards:
        test_boundary(info, stage, frames)
    return result


def verify_boundary(info, stage, frames):
    root = info["root"]
    requests, answers, rows = {}, {}, []
    for index, item in enumerate(frames):
        frame = item["rpc"]
        require(frame.get("jsonrpc") == "2.0", "Malformed or blocked editor request.")
        if item["direction"] == "request":
            key, method, params = frame["id"], frame["method"], frame["params"]
            require(key not in requests and method in ("initialize", "session/list", "session/resume"),
                    "Unexpected input or duplicate request.")
            requests[key] = (index, method, params)
        else:
            require(item["direction"] == "response" and "error" not in frame, "Bridge error.")
            if "id" in frame:
                key = frame["id"]
                require(key in requests and key not in answers, "Duplicate or unknown response.")
                answers[key] = (index, frame["result"])
            else:
                require(frame["params"].get("sessionId") == root, "Wrong session address.")
                if frame["method"] == "session/update":
                    rows.append((index, frame["params"]["update"]))
                else:
                    require(frame["method"] == "_gorynych/sessions_changed", "Unexpected notification.")
    require(answers.keys() == requests.keys(), "Missing response.")

    def calls(method):
        return [(index, params, *answers[key]) for key, (index, name, params) in requests.items() if name == method]

    (start, init, ready, accepted), = calls("initialize")
    require(start == 0 and init["protocolVersion"] == accepted["protocolVersion"] == 2 and
            init["_meta"]["gorynych/requests"] is False, "Expected passive ACP v2 client.")
    pages = calls("session/list")
    workspace = Path(info["workspace"])
    for _, _, _, page in pages:
        (listed,) = page["sessions"]
        require(listed["sessionId"] == root and Path(listed["cwd"]) == workspace and not page.get("nextCursor"),
                "Unexpected discovery.")
    (opened, request, ack, reply), = calls("session/resume")
    require(pages and ready < pages[0][0] < pages[0][2] < opened < ack
            and reply["sessionId"] == request["sessionId"] == root
            and Path(request["cwd"]) == workspace and request["replayFrom"] == {"type": "start"}
            and not request.get("mcpServers"), "Wrong opening.")
    if stage == "read":
        require(reply["_meta"]["gorynych/interactivity"] == "read-only", "Writable cold client.")
    marker, = [idx for idx, row in rows if row["sessionUpdate"] == "replay_complete"]
    require(opened < marker < ack and all(i > opened for i, _ in rows), "Misplaced boundary.")
    history = [row for i, row in rows if i < marker]
    updates = [row for i, row in rows if i > marker]
    controls = [row for i, row in rows if marker < i < ack]
    require(any(row["sessionUpdate"] == "state_update" for row in controls), "Missing initial state.")
    require(not list(patches(controls)), "Work before editor attachment.")
    if stage == "new":
        require(sum(r.get("stopReason") == "end_turn" for i, r in rows if i > ack) == 1, "Missing live end.")
    else:
        require(not list(patches(updates)), "New work on cold reader.")
    return init["info"]["name"], history, updates


def test_boundary(info, stage, frames):
    # Reject independent corruptions of each reader in memory.
    def rejects(broken):
        try:
            verify_boundary(info, stage, broken)
        except ValueError:
            return
        raise AssertionError("Corrupt editor trace passed.")

    marker = next(i for i, f in enumerate(frames) if
                  f["rpc"].get("params", {}).get("update", {}).get("sessionUpdate") == "replay_complete")
    rejects(frames[:marker] + frames[marker + 1:])
    rejects(frames[:marker] + [frames[marker]] + frames[marker:])
    rejects(frames[:marker] + frames[marker + 1:] + [frames[marker]])
    rejects([f for f in frames if
             f["rpc"].get("params", {}).get("update", {}).get("sessionUpdate") != "state_update"])
    broken = copy.deepcopy(frames)
    page = next(f["rpc"]["result"] for f in broken if "sessions" in f["rpc"].get("result", {}))
    page["sessions"][0]["cwd"] = str(Path(info["workspace"]) / "other")
    rejects(broken)
    for method in ("session/prompt", "session/cancel", "session/new", "session/close"):
        rejects(frames + [
            {"direction": "request", "rpc": {"id": "extra-input", "jsonrpc": "2.0", "method": method,
                                             "params": {"sessionId": info["root"]}}},
            {"direction": "response", "rpc": {"id": "extra-input", "jsonrpc": "2.0", "result": {}}},
        ])
    for method, change in (("initialize", {"_meta": {"gorynych/requests": True}}),
                           ("session/resume", {"sessionId": "other"}),
                           ("session/resume", {"mcpServers": [{"name": "other"}]})):
        broken = copy.deepcopy(frames)
        next(f["rpc"]["params"] for f in broken if f["rpc"].get("method") == method).update(change)
        rejects(broken)


def patches(rows, *, source=False, joining=False):
    # A late subscriber needs an empty header before the first live append.
    # Preserve patch order and multiplicity, including intermediate tool states.
    started = set()
    for row in rows:
        kind = row["sessionUpdate"]
        if kind not in ("user_message", "agent_message", "user_message_chunk", "agent_message_chunk",
                        "tool_call_update", "tool_call_content_chunk"):
            continue
        header = "tool_call_update" if kind.startswith("tool_") else kind.removesuffix("_chunk")
        field = "toolCallId" if kind.startswith("tool_") else "messageId"
        key = row[field]
        if "content" in row:
            if joining and header != kind and (header, key) not in started:
                yield {"sessionUpdate": header, field: key, "content": []}
            started.add((header, key))
        # V2ClientProjection.NativeUpdate drops unsupported controls on
        # the source side. Keep the actual output intact to detect a leak.
        if source and kind == "tool_call_update" and "capabilities" in row:
            row = {name: value for name, value in row.items() if name != "capabilities"}
        yield row


def verify_patches(received, expected, joining):
    actual = list(patches(received))
    wanted = list(patches(expected, source=True, joining=joining))
    require(actual == wanted, "Incorrect editor patch sequence or payload.")


def test_patches(received, expected, joining):
    # Text, IDs, order and the reduced tool results all stay the same.
    broken = copy.deepcopy(received)
    row = next(r for r in broken if r["sessionUpdate"] in (
        "user_message", "user_message_chunk", "agent_message", "agent_message_chunk") and r.get("content"))
    block = row["content"][0] if isinstance(row["content"], list) else row["content"]
    block["_meta"] = {"probe/change": True}
    try:
        verify_patches(broken, expected, joining)
    except ValueError:
        return
    raise AssertionError("Corrupt text block passed.")


def check(home, guards=False):
    endpoints, fixtures, agents, clients = set(), set(), set(), set()
    traces = []
    summary = {}
    for role in ROLES:
        live = endpoint(home, "new", role)
        cold = endpoint(home, "read", role)
        require(live | {"pipe": cold["pipe"]} == cold, "Different session on cold reader.")
        folder = run_folder(live["fixture"])
        endpoints.update([live["pipe"], cold["pipe"]])
        fixtures.add(folder)
        agents.add(live["agent"])
        if (folder / "acks.jsonl").exists():
            data = read(folder)
            calls = data[0]
            traces.append(data)
            root, _, turns, replay, _ = conversation(data, role == "parent")
            before = [row for turn in turns[:-1] for row in turn]
            last = turns[-1]
            prompts = len(turns)
        else:
            require((folder / "pair.json").is_file(), "Missing live evidence.")
            root = (folder / "root.txt").read_text(encoding="utf-8-sig")
            replay = [json.loads(row) for row in (folder / "source.jsonl").read_text(encoding="utf-8-sig").splitlines()]
            before, last = replay[:-2], replay[-2:]
            calls = [json.loads(row) for row in (folder / "calls.jsonl").read_text(encoding="utf-8-sig").splitlines()]
            prompts = 2 if role == "parent" else 1
        require([c["method"] for c in calls if c["method"] != "session/list"] ==
                ["initialize", "session/new"] + ["session/prompt"] * prompts
                + ["initialize", "session/resume"], "Unexpected adapter calls.")
        require(root == live["root"], "Wrong source for this reader.")
        for stage in ("new", "read"):
            name, snapshot, tail = check_boundary(home, stage, role, guards)
            clients.add(name)
            prefix, suffix = (before, last) if stage == "new" else (replay, [])
            for received, expected in ((snapshot, prefix), (tail, suffix)):
                require(transcript(received) == transcript(expected), f"Incorrect {stage} {role} messages.")
                require(tool_events(received) == tool_events(expected), f"Incorrect {stage} {role} tools.")
                verify_patches(received, expected, joining=received is snapshot)
            if guards:
                # A scripted worker has an empty snapshot before its first input.
                if stage == "new":
                    test_patches(tail, suffix, joining=False)
                else:
                    test_patches(snapshot, prefix, joining=True)
        summary[role] = {"agent": live["agent"], "messages": len(transcript(replay)), "tools": len(tool_events(replay))}
    require(agents == set(AGENTS) and len(endpoints) == 4 and len(fixtures) == 2 and
            clients in ({"zed"}, {"pair-check"}) and len(traces) in (0, 2), "Mixed evidence.")
    summary["client"] = clients.pop()
    if traces:
        summary["native"] = verify(*traces)
        if guards:
            summary["native"]["rejectedCorruptions"] = check_guards(*traces)
    if guards:
        summary["checkedEditorStreams"] = 4
    print(json.dumps(summary), flush=True)
