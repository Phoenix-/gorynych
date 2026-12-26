"""Offline inventory of retained JSONL facts. Never write into a service directory."""
import argparse
from collections import Counter
import json
from pathlib import Path
import sqlite3


def facts(rows):
    # Ordered sparse observations only. No bodies, arguments, paths or retry keys.
    statuses = {}
    seen = set()
    for pos, row in enumerate(rows, 1):
        marker = row.get("_gorynychJournal", {})
        if "_gorynychJournal" in row and marker.get("version") != 2:
            raise ValueError("unsupported format")
        meta = row.get("_meta") or {}
        kind = row["sessionUpdate"]
        msg = row.get("messageId")
        tool = row.get("toolCallId")
        state = marker.get("turnState") or row
        prompt = meta.get("gorynych/promptId")
        if kind in ("user_message", "user_message_chunk", "session_message"):
            names = ("origin", "mailboxMessage", "fromSessionId", "assignmentId",
                     "parentSessionId", "steered", "promptId")
            # Whitelist ID-like strings and flags. Never persist free-form sender labels.
            data = {k: meta["gorynych/" + k] for k in names
                    if isinstance(meta.get("gorynych/" + k), (bool, str))}
            key = (kind, msg, json.dumps(data, sort_keys=True))
            if msg is None or key not in seen:
                yield pos, "input", msg, data
                seen.add(key)
        if meta.get("gorynych/agentTurn") and "turnState" not in marker and kind != "state_update":
            yield pos, "boundary", prompt, {"state": meta["gorynych/agentTurn"],
                                            "stopReason": meta.get("gorynych/stopReason")}
        elif state.get("stopReason") or state.get("sessionUpdate") == "state_update":
            yield pos, "boundary", prompt, {k: state[k] for k in ("state", "stopReason") if state.get(k)}
        if tool:
            status = row.get("status")
            if status and statuses.get(tool) != status:
                yield pos, "tool", tool, status
                statuses[tool] = status
            child = meta.get("gorynych/subagentSessionId")
            if child and ("child", tool, child) not in seen:
                yield pos, "child", tool, child
                seen.add(("child", tool, child))
        if kind in ("agent_message", "agent_message_chunk") and msg and ("answer", msg) not in seen:
            yield pos, "answer", msg, None
            seen.add(("answer", msg))


def inventory(directory):
    output = directory / "observations.db"
    output.touch(exist_ok=False)
    db = sqlite3.connect(output)
    try:
        db.executescript("""
            CREATE TABLE sessions(id INTEGER PRIMARY KEY, source TEXT UNIQUE);
            CREATE TABLE facts(session INTEGER, pos INTEGER, kind TEXT, anchor TEXT, detail TEXT,
                               PRIMARY KEY(session,pos,kind)) WITHOUT ROWID;
            CREATE INDEX by_anchor ON facts(session,anchor);
        """)
        count, totals = Counter(), Counter()
        for path in sorted(directory.glob("*.jsonl")):
            try:
                with path.open(encoding="utf-8-sig") as file:
                    observations = list(facts(json.loads(line) for line in file))
            except (ValueError, KeyError, TypeError, AttributeError):
                totals["rejected"] += 1
                continue
            sid = db.execute("INSERT INTO sessions(source) VALUES (?)", (path.name,)).lastrowid
            db.executemany("INSERT INTO facts VALUES (?,?,?,?,?)",
                           ((sid, pos, kind, anchor, json.dumps(data, separators=(",", ":")) if data else None)
                            for pos, kind, anchor, data in observations))
            count.update(row[1] for row in observations)
            totals["journals"] += 1
            totals["bytes"] += path.stat().st_size
            totals["trimmed"] += int(Path(str(path) + ".trimmed").exists())
            totals["max_facts"] = max(totals["max_facts"], len(observations))
        db.commit()
        totals["sqlite_bytes"] = (directory / "observations.db").stat().st_size
        totals["no_anchor"] = db.execute("SELECT count(*) FROM facts WHERE anchor IS NULL").fetchone()[0]
        return dict(totals), dict(count)
    finally:
        db.close()


def rows(path):
    with path.open(encoding="utf-8-sig") as file:
        for line in file:
            yield json.loads(line)


def identifiers(path, native=False):
    # Candidate intersections measure spelling only, never prove a binding.
    result = {k: set() for k in ("user", "agent", "tool")}
    for row in rows(path):
        if not native:
            kind = row["sessionUpdate"]
            for role in ("user", "agent"):
                if kind in (role + "_message", role + "_message_chunk"):
                    result[role].add(row.get("messageId"))
            if kind in ("tool_call", "tool_call_update"):
                result["tool"].add(row.get("toolCallId"))
        elif row["type"] in ("assistant", "user"):
            message = row.get("message") or {}
            blocks = message.get("content")
            if isinstance(blocks, list):
                for block in blocks:
                    if block.get("type") == "tool_use":
                        result["tool"].add(block.get("id"))
                if not any(block.get("type") == "text" for block in blocks):
                    continue
            if row["type"] == "assistant":
                result["agent"].add(message.get("id"))
            else:
                result["user"].add(row.get("uuid"))
        elif row["type"] == "event_msg":
            data = row["payload"]
            item = data.get("item") or {}
            if data.get("type") == "item_completed":
                if item.get("type") == "UserMessage":
                    result["user"].add(item.get("client_id") or item.get("id"))
                if item.get("type") == "AgentMessage":
                    result["agent"].add(item.get("id"))
                if item.get("type") in ("CommandExecution", "McpToolCall", "FileChange",
                                       "Extension", "CollabAgentToolCall"):
                    result["tool"].add(item.get("id"))
    for ids in result.values():
        ids.discard(None)
    return result


def compare(native, replay, journal):
    a, b, c = identifiers(native, True), identifiers(replay), identifiers(journal)
    return {k: [len(x) for x in (a[k], b[k], c[k], a[k] & b[k], b[k] & c[k])] for k in a}


def assemble(scope, replay, bindings):
    # Preserve the native stream, annotating only unique user headers.
    headers = Counter(r.get("messageId") for r in replay
                      if r["sessionUpdate"] in ("user_message", "agent_message"))
    pairs = {(service, native) for owner, service, native in bindings
             if owner == scope and service and native}
    services = Counter(service for service, _ in pairs)
    targets = Counter(native for _, native in pairs)
    links = {native: service for service, native in pairs
             if services[service] == targets[native] == headers[native] == 1
             and (service == native or service not in headers)}
    return [(row, links.get(row.get("messageId")) if row["sessionUpdate"] == "user_message" else None)
            for row in replay]


def identity(directory, transcript):
    """Check the isolated Codex prompt/Steer/prompt fixture before any journal replacement."""
    pairs = list(rows(directory / "pairs.jsonl"))
    if [p["kind"] for p in pairs] != ["prompt", "steer", "prompt"]:
        raise ValueError("unexpected input kinds")
    scope, = {(p["adapter"], p["root"]) for p in pairs}
    service = [p["service"] for p in pairs]
    native = [p["native"] for p in pairs]
    if scope[0] != "codex-acp" or any(not v for v in service + native) or any(
            len(set(ids)) != 3 for ids in (service, native)):
        raise ValueError("expected three distinct Codex IDs per side")

    def chunks(stream):
        return [(r["messageId"], r["content"]["text"]) for r in stream
                if r["sessionUpdate"] == "user_message_chunk"]

    live = chunks(rows(directory / "live.jsonl"))
    texts = [text for _, text in live]
    if [key for key, _ in live] != service or not texts[1] or texts[1] != texts[2]:
        raise ValueError("expected identical Steer and prompt with distinct service IDs")
    expected = list(zip(native, texts))
    if chunks(rows(directory / "source.jsonl")) != expected:
        raise ValueError("live native inputs disagree")
    completed = []
    roots = set()
    for row in rows(transcript):
        data = row.get("payload") or {}
        if row["type"] == "session_meta":
            roots.add(data["id"])
        if row["type"] == "event_msg" and data.get("type") == "item_completed":
            item = data["item"]
            if item["type"] == "UserMessage":
                completed.append(item.get("client_id"))
    if roots != {scope[1]} or completed != native:
        raise ValueError("unexpected Codex session or completed client IDs")

    receipt_file, = (directory / "journal").glob("*.prompt-receipts.json")
    receipt, = json.loads(receipt_file.read_text(encoding="utf-8-sig")).values()
    target = receipt["native"]
    partial = [((target["adapter"], target["sessionId"]), receipt["messageId"], target["messageId"])]
    full = [(scope, s, n) for s, n in zip(service, native)]
    if receipt["state"] != "Handed" or partial != full[1:2]:
        raise ValueError("unexpected Steer receipt")
    counts = {}
    for i in (1, 2):
        history = list(rows(directory / f"cold-{i}.jsonl"))
        if chunks(history) != expected or chunks(rows(directory / f"client-{i}.jsonl")) != expected:
            raise ValueError("cold inputs disagree")
        for label, evidence, want in [
                ("full", full, service), ("receipt", partial, [None, service[1], None]),
                ("empty", [], [None] * 3),
                ("ambiguous", full + [(scope, service[1], native[2])], [service[0], None, None])]:
            view = assemble(scope, history, evidence)
            actual = [link for row, link in view if row["sessionUpdate"] == "user_message"]
            if actual != want or [row for row, _ in view] != history:
                raise ValueError(f"invalid {label} overlay on pass {i}")
            counts[label] = sum(map(bool, actual))
            # Explicit links and preserved public IDs are different measurements.
            # A matching adapter ID needs no separate overlay entry.
            if label in ("receipt", "empty"):
                public = [link or key for link, key in zip(actual, native)]
                counts[f"public_{label}"] = sum(a == b for a, b in zip(public, service))
    return counts


def experiment(directory):
    # Offline, quiescent copy of the Codex three-turn experiment.
    from contextlib import closing
    with closing(sqlite3.connect((directory / "capture.db").resolve().as_uri() + "?mode=ro", uri=True)) as db:
        (adapter, root, inputs), = db.execute("SELECT adapter,root,inputs FROM native_dialogue_v1")
        scope = adapter, root
        saved = [(scope, i["Id"], i["NativeId"]) for i in json.loads(inputs)]
        for a, r, payload in db.execute("SELECT adapter,root,payload FROM native_hybrid_turns ORDER BY ordinal"):
            binding = json.loads(payload)["Turn"]["Binding"]
            saved.append(((a, r), binding["Item2"], binding["Item3"]))
    receipt_file, = (directory / "journal").glob("*.prompt-receipts.json")
    partial = []
    for value in json.loads(receipt_file.read_text(encoding="utf-8-sig")).values():
        if value["state"] == "Handed" and value.get("native"):
            n = value["native"]
            partial.append(((n["adapter"], n["sessionId"]), value["messageId"], n["messageId"]))
    stream = list(rows(directory / "restart-3-history.jsonl"))
    expected = [r["messageId"] for r in rows(directory / "journal-after-3.jsonl")
                if r["sessionUpdate"] == "user_message_chunk"]
    counts = {}
    for name, evidence in [("full", saved), ("receipt", partial), ("empty", [])]:
        view = assemble(scope, stream, evidence)
        links = [link for row, link in view if row["sessionUpdate"] == "user_message"]
        if ([row for row, _ in view] != stream or len(links) != 5 or len(expected) != 5
                or any(link and link != target for link, target in zip(links, expected))):
            raise ValueError("unexpected replay or identity")
        counts[name] = sum(map(bool, links))
    if counts != {"full": 5, "receipt": 1, "empty": 0}:
        raise ValueError(counts)
    return counts


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True)
    for method, paths in [(inventory, ["directory"]), (compare, ["native", "replay", "journal"]),
                          (experiment, ["directory"]), (identity, ["directory", "transcript"])]:
        cmd = commands.add_parser(method.__name__)
        cmd.set_defaults(run=method)
        for path in paths:
            cmd.add_argument(path, type=Path)
    args = vars(parser.parse_args())
    print(args.pop("run")(**args))
