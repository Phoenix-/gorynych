"""Verify the pilot fixture after a bridge or editor run. Reads local test files only."""

from collections import Counter
import json
from pathlib import Path
import re


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def rows(path):
    with path.open(encoding="utf-8-sig") as file:
        return [json.loads(line) for line in file]


def check_restart(service, original, selected):
    # The adapter survives the replacement. Its own PID alone cannot show
    # that the service actually changed or that all tabs were reopened.
    starts = []
    opened = []
    profiles = set()
    for path in sorted((service / "logs").glob("service-*.log")):
        with path.open(encoding="utf-8-sig") as log:
            for line in log:
                start = re.search(r" INF service (\S+) starting, pid (\d+), pipe (\S+), data ", line)
                if start:
                    starts.append(start.groups())
                    opened.append([])
                event = re.search(r" INF (\S+) (\S+): opened in ", line)
                if event:
                    require(opened, "Opening before service startup.")
                    profiles.add(event[1])
                    opened[-1].append(event[2])
    require(profiles in ({"codex-acp"}, {"claude-acp"}), "Expected one adapter profile.")
    require(len(starts) == 2, "Expected two service starts.")
    (identity, pid, pipe), (other, replacement, route) = starts
    require(identity == other and pid != replacement and pipe == route
            and re.fullmatch(r"gui-test-207-[a-f0-9]{32}", pipe), "Wrong service replacement.")
    require([Counter(group) for group in opened] == [Counter(original), Counter(selected)],
            "Unexpected service openings before or after restart.")


def check_steer(home: Path):
    """Check only the isolated adapter records. Rendering requires a separate observation."""
    catalog = json.loads((home / "pilot.json").read_text(encoding="utf-8-sig"))
    require([s["title"] for s in catalog] == ["Amber", "Blue", "Locked", "Outside"], "Unexpected catalog.")
    ids = [s["sessionId"] for s in catalog]
    require(all(isinstance(i, str) and i for i in ids) and len(set(ids)) == len(ids), "Invalid fixture addresses.")
    root = ids[0]
    require(all((home / path).read_text(encoding="utf-8-sig") == root for path in ("await-cancel", "root.txt")),
            "Wrong active root.")
    calls = rows(home / "calls.jsonl")
    require(calls and len({c["pid"] for c in calls}) == 1 and calls[0]["method"] == "initialize" and
            calls[0]["params"]["protocolVersion"] == 2, "Unexpected adapter.")
    opened, closed, operations = set(), set(), []
    for call in calls[1:]:
        method, params = call["method"], call["params"]
        if method == "session/list":
            continue
        address = params["sessionId"]
        if method == "session/resume":
            require(address in ids[:3] and address not in opened and params["replayFrom"] == {"type": "start"}
                    and params["cwd"] == catalog[0]["cwd"] and not params.get("mcpServers")
                    and not params.get("additionalDirectories"), "Unexpected resume.")
            opened.add(address)
        else:
            require(address in opened and address not in closed, "Operation outside the active opening.")
            if method == "session/close":
                closed.add(address)
            else:
                operations.append(call)
    require([c["method"] for c in operations] == ["session/prompt", "_session/steering"], "Unexpected input calls.")
    for call, text in zip(operations, ["start 207", "update 207"]):
        params = call["params"]
        require(params["sessionId"] == root and params["prompt"] == [{"type": "text", "text": text}]
                and "idempotencyKey" not in params, "Wrong addressed input.")
    require(operations[1]["params"].get("_meta") == {"steering": {"idleBehavior": "promptRequired"}},
            "Unexpected adapter metadata.")
    history = rows(home / "pilot-events.jsonl")
    require(len(history) == 11 and all(h["sessionId"] == root for h in history[8:]), "Unexpected extra updates.")
    for index, entry in enumerate(catalog):
        question, reply = history[2 * index:2 * index + 2]
        for row, kind, key, text in (
                (question, "user_message", "input-1", "Same sample question."),
                (reply, "agent_message", "answer-1", entry["title"] + " reply 1")):
            require(row == dict(sessionId=ids[index], update=dict(sessionUpdate=kind, messageId=key,
                           content=[dict(type="text", text=text)])), "The initial history changed.")
    prompt, steer, answer = (h["update"] for h in history[8:])
    key = steer["messageId"]
    require(prompt["sessionUpdate"] == "user_message" and prompt["content"] == operations[0]["params"]["prompt"]
            and prompt["messageId"] == "input-2" and isinstance(key, str)
            and re.fullmatch(r"[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}", key), "Missing or reused input ID.")
    require((steer["sessionUpdate"], steer["content"]) in (
        ("user_message", operations[1]["params"]["prompt"]),
        ("user_message_chunk", operations[1]["params"]["prompt"][0])), "Steer did not match the stored input.")
    require(answer["sessionUpdate"] == "agent_message" and answer["messageId"] == f"answer-{key}"
            and answer["content"] == [dict(type="text", text=f"received {key}")], "Wrong answer.")
    for name in ("gorynych.db", "journal", "mailbox.json"):
        require(not (home / "service" / name).exists(), "Unexpected service persistence.")


def check(home: Path, empty: bool):
    catalog = json.loads((home / "pilot.json").read_text(encoding="utf-8-sig"))
    titles = ["Amber", "Blue", "Locked", "Outside", "New sample 5"]
    if empty:
        titles.append("New sample 6")
    require([s["title"] for s in catalog] == titles, "Unexpected fixture catalog.")
    ids = [s["sessionId"] for s in catalog]
    require(all(isinstance(s, str) and s for s in ids) and len(ids) == len(set(ids)),
            "Missing or duplicate session ID.")
    require((home / "root.txt").read_text(encoding="utf-8-sig") == ids[0], "Wrong initial session.")
    workspace = catalog[0]["cwd"]
    require(isinstance(workspace, str) and workspace and all(s["cwd"] == workspace for s in catalog),
            "Workspace changed.")
    locked = ids[2]
    original = [] if empty else ids[:3]
    created = ids[4:]
    selected = original + created
    all_tabs = set(selected)
    check_restart(home / "service", original, selected)

    calls = rows(home / "calls.jsonl")
    require(calls and calls[0]["method"] == "initialize" and calls[0]["params"]["protocolVersion"] == 2
            and sum(c["method"] == "initialize" for c in calls) == 1
            and type(calls[0]["pid"]) is int and calls[0]["pid"] > 0
            and all(c["pid"] == calls[0]["pid"] for c in calls), "Expected one continuous adapter.")
    require(len(calls) > 1 and calls[1]["method"] == "session/list", "Missing initial discovery.")
    expected = []

    def turn(root, number, text):
        title = titles[ids.index(root)]
        for kind, key, value in [("user", "input", text), ("agent", "answer", f"{title} reply {number}")]:
            expected.append({"sessionId": root, "update": {
                "sessionUpdate": kind + "_message", "messageId": f"{key}-{number}",
                "content": [{"type": "text", "text": value}]}})

    for root in ids[:4]:
        turn(root, 1, "Same sample question.")

    # Existing tabs are resumed first. New tabs appear in creation order.
    # After restart the bridge can reopen the whole selection in any order.
    active = set()
    new_count = 0
    returned = False
    before, after = {}, {}
    closed = set()
    for call in calls[1:]:
        method, params = call["method"], call["params"]
        require(isinstance(params, dict), "Missing adapter request parameters.")
        if method == "session/list":
            continue
        if method in ("session/new", "session/resume"):
            require(params["cwd"] == workspace and params.get("mcpServers", []) == []
                    and params.get("additionalDirectories", []) == [], "Unexpected opening parameters.")
        if method == "session/new":
            require(not returned and new_count < len(created), "Unexpected creation.")
            active.add(created[new_count])
            new_count += 1
            continue
        root = params["sessionId"]
        if method == "session/resume":
            if not returned and active == all_tabs:
                returned = True
                active.clear()
            allowed = selected if returned else original
            require(root in allowed and root not in active and params["replayFrom"] == {"type": "start"},
                    "Unexpected, duplicate or incomplete resume.")
            active.add(root)
        elif method == "session/prompt":
            group = after if returned else before
            require(root in active and root not in closed and root != locked and root not in group,
                    "Unexpected prompt destination or repeated send.")
            require(set(params) == {"sessionId", "prompt"}
                    and isinstance(params["prompt"], list) and len(params["prompt"]) == 1,
                    "Expected one unkeyed text block.")
            block, = params["prompt"]
            text = block["text"]
            require(isinstance(text, str) and text.strip() and block == {"type": "text", "text": text},
                    "Expected plain text.")
            group[root] = text
            turn(root, 1 if root in created and not returned else 2, text)
        elif method == "session/close":
            # The editor may disconnect directly. An explicit close is final.
            require(returned and root in active and root not in closed, "Unexpected close.")
            closed.add(root)
        else:
            raise ValueError("Unexpected adapter method, cancellation or retry.")

    require(returned and active == all_tabs, "Incomplete recovery.")
    require(set(before) == set(original[:2] + created) and set(after) == set(created),
            "Wrong addresses across restart.")
    repeated = after if empty else {root: before[root] for root in original[:2]}
    require(len(set(repeated.values())) == 1, "Expected the same sample line in both writers.")
    require(rows(home / "pilot-events.jsonl") == expected, "Stored turns differ from the addressed calls.")
