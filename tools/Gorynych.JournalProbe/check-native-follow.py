"""Audit one quiescent single-root NativeFollowLive directory without the service reader."""
import argparse
import json
import sqlite3
import sys
from contextlib import closing
from pathlib import Path


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines()]


def same(label, expected, actual):
    for i, (a, b) in enumerate(zip(expected, actual)):
        if json.dumps(a, sort_keys=True) != json.dumps(b, sort_keys=True):
            left, right = a.get("sessionUpdate"), b.get("sessionUpdate")
            if left == right:
                fields = sorted(k for k in a.keys() | b.keys() if k not in a or k not in b
                                or json.dumps(a[k], sort_keys=True) != json.dumps(b[k], sort_keys=True))
                raise ValueError(f"{label} at {i}: {left} differs in {', '.join(fields)}")
            raise ValueError(f"{label} at {i}: {left} vs {right}")
    require(len(expected) == len(actual), f"{label} length: {len(expected)} vs {len(actual)}")


def one(db, sql):
    rows = db.execute(sql).fetchall()
    require(len(rows) == 1, "expected one row in " + sql.split(" FROM ")[1])
    return rows[0]


def updates(batch, root, connection):
    require(batch["connection"] == connection and batch["root"] == root and batch["gap"] is False,
            "wrong range or gap")
    rows = batch["rows"]
    require(all(r["sessionId"] == root and r["history"] is False for r in rows), "unexpected route or history")
    return [r["update"] for r in rows]


def execution(rows):
    """Extract evidence for one Codex shell invocation. Ignore transient permissions."""
    tools = [p for p in rows if p["sessionUpdate"] == "tool_call_update"]
    terminals = [p for p in rows if p["sessionUpdate"] == "terminal_update"]
    require(tools and terminals, "missing execution evidence")
    tool = tools[0]
    tool_id = tool["toolCallId"]
    require(tool_id and all(p["toolCallId"] == tool_id for p in tools), "ambiguous tool")
    require(tool["name"] == "exec_command" and tool["kind"] == "execute", "unsupported tool")
    raw = tool["rawInput"]
    require(raw["command"] and raw["cwd"], "missing launch details")
    link = tool["content"]
    require(len(link) == 1 and link[0]["type"] == "terminal", "missing terminal link")
    terminal_id = link[0]["terminalId"]
    require(terminal_id and all(p["terminalId"] == terminal_id for p in terminals), "unbound terminal")
    for patch in tools:
        for field in ("name", "kind", "rawInput", "content"):
            require(field not in patch or patch[field] == tool[field], "changed execution identity")
    statuses = [p["status"] for p in tools if "status" in p]
    require(statuses and statuses[-1] in ("completed", "failed") and
            statuses[:-1] in ([], ["in_progress"]), "missing or ambiguous tool result")
    exits = [p["exitStatus"] for p in terminals if "exitStatus" in p]
    require(exits and isinstance(exits[-1], dict) and type(exits[-1].get("exitCode")) is int and
            all(isinstance(e, dict) and e.get("exitCode") is None and e.get("signal") is None
                for e in exits[:-1]), "missing or ambiguous terminal result")
    display = {k: p[k] for p in terminals for k in ("command", "cwd") if k in p}
    require(all(display.get(k) for k in ("command", "cwd")), "missing terminal details")
    return (tool_id, terminal_id, raw, statuses[-1], exits[-1]), display


def compare_execution(source, history, resume):
    # This narrow verdict cannot authorize replay or replace the ordered comparison.
    try:
        original, display = execution(source)
        require(execution(history) == (original, display), "source and history differ")
        restored, after = execution(resume)
    except (ValueError, KeyError, TypeError, IndexError, AttributeError):
        return "unknown", "unknown"
    changed = [key for key in ("command", "cwd") if display[key] != after[key]]
    return ("matched" if original == restored else "different",
            "different:" + ",".join(changed) if changed else "matched")


def check_source(db, directory, scope, connection, end, history, resume):
    source = lines(directory / "source.jsonl")
    live = lines(directory / "live.jsonl")
    require(len(source) == end, "source position mismatch")
    a, r, c, cut, snapshot = one(db, "SELECT adapter,root,connection,position,snapshot FROM native_bases")
    require((a, r) == scope and c == connection and 0 < cut <= end, "base identity")
    base = json.loads(snapshot)["_meta"]["gorynych/nativeBase"]
    require(base["position"] == cut, "base position")
    states = [p for p in source[:cut] if p["sessionUpdate"] == "state_update"]
    require(states, "no base state")
    opening = [p for p in source[:cut] if p["sessionUpdate"] != "state_update"] + states[-1:]
    same("base", opening, updates(base, r, c))
    tail = []
    for adapter, root, conn, session, owner, historical, patch in db.execute(
            "SELECT adapter,root,connection,session_id,owner,history,patch "
            "FROM native_patches ORDER BY next_position,ordinal"):
        require((adapter, root, conn, session, owner, historical) == (a, r, c, r, None, 0), "tail identity")
        tail.append(json.loads(patch))
    same("tail", source[cut:], tail)
    kinds = {"user_message_chunk", "agent_message_chunk", "agent_thought_chunk",
             "tool_call_update", "tool_call_content_chunk"}
    same("client patches", [p for p in live if p["sessionUpdate"] in kinds],
         [p for p in history if p["sessionUpdate"] in kinds])
    tools = [(i, p) for i, p in enumerate(history) if p["sessionUpdate"] == "tool_call_update"]
    users = [i for i, p in enumerate(history) if p["sessionUpdate"] == "user_message_chunk"]
    require(len(users) == 2 and tools and users[0] < tools[0][0] < users[1], "unexpected insertion order")
    ids = {p["toolCallId"] for _, p in tools}
    require(len(ids) == 1, "expected one tool")
    tool = next(iter(ids))
    terminals = {block["terminalId"] for _, patch in tools for block in patch.get("content") or []
                 if block.get("type") == "terminal"}
    require(len(terminals) == 1, "expected one terminal linked from the tool")
    terminal = next(iter(terminals))
    statuses = [(i, p["status"]) for i, p in tools if "status" in p]
    require(statuses and statuses[0][1] == "in_progress", "missing tool start")
    final = [p for p in source if p["sessionUpdate"] == "state_update"][-1]
    require(final["state"] == "idle", "root not idle")
    resumed = [p["status"] for p in resume if p.get("toolCallId") == tool and "status" in p]
    exits = [p["exitStatus"]["exitCode"] for p in resume if p.get("terminalId") == terminal and p.get("exitStatus")]
    print(f"source={end} cut={cut} tail={len(tail)} tool={statuses[-1][1]} "
          f"background={len(final['background'])} resumed={resumed} exit={exits}")
    print("work order:", order(history), "vs", order(resume))
    result, display = compare_execution(source, history, resume)
    print(f"execution_result={result} terminal_display={display}")
    require(result == "matched", "execution result " + result)
    require(len(statuses) >= 2 and statuses[-1][1] == "completed" and users[1] < statuses[-1][0],
            "tool completion after Steer unproven")
    require(not final["background"], "background work still present")
    require(any(p.get("terminalId") == terminal and (p.get("exitStatus") or {}).get("exitCode") == 0
                for p in source), "missing successful terminal exit")


def order(rows):
    return [p.get("status", p["sessionUpdate"]) for p in rows
            if p["sessionUpdate"] in ("user_message", "agent_message", "tool_call_update")]


def messages(rows):
    # A diagnostic only. Never let joined text turn a failed trace into a match.
    result = []
    for p in rows:
        kind = p["sessionUpdate"]
        if kind in ("user_message", "agent_message"):
            require(p["content"] == [], "expected empty message header")
            result.append([kind, p["messageId"], ""])
        elif kind in ("user_message_chunk", "agent_message_chunk"):
            require(result and result[-1][:2] == [kind[:-6], p["messageId"]], "orphan chunk")
            require(p["content"]["type"] == "text", "non-text chunk")
            result[-1][2] += p["content"]["text"]
    return result


def header(row):
    # Only empty metadata on initial message headers can differ in these fixtures.
    if row["sessionUpdate"] in ("agent_message", "user_message") and row.get("_meta") is None:
        return {k: v for k, v in row.items() if k != "_meta"}
    return row


def hybrid_preview(history, translated, resume, live, suffix):
    """Build a disposable transcript only. No route, cursor or publication authority."""
    def transcript(rows):
        seen = set()
        current = None
        for row in rows:
            kind = row["sessionUpdate"]
            if kind in ("agent_message", "user_message"):
                require(set(header(row)) == {"sessionUpdate", "messageId", "content"}
                        and row["content"] == [] and row["messageId"] and row["messageId"] not in seen,
                        "unexpected message header")
                current = row["messageId"]
                seen.add(current)
            elif kind in ("agent_message_chunk", "user_message_chunk"):
                require(current and current == row["messageId"] and
                        set(row) == {"sessionUpdate", "messageId", "content"} and
                        set(row["content"]) == {"type", "text"}, "unsupported text block")
            else:
                current = None
                if kind == "terminal_update":
                    allowed = {"sessionUpdate", "terminalId", "command", "cwd", "exitStatus"}
                elif kind == "tool_call_update":
                    allowed = {"sessionUpdate", "toolCallId", "name", "kind", "status",
                               "title", "content", "rawInput"}
                else:
                    raise ValueError("unsupported history entity")
                require(all(k in allowed or (k in {"_meta", "locations", "rawOutput", "capabilities"}
                            and v is None) for k, v in row.items()), "unsupported work fields")
        result = messages(rows)
        require(len(result) == 4 and all(text for _, _, text in result), "incomplete conversation")
        return result

    require(transcript(translated) == transcript(resume), "different conversation")
    require([role for role, _, _ in messages(translated)] ==
            ["user_message", "agent_message"] * 2, "unexpected message roles")
    work = [i for i, p in enumerate(resume) if not p["sessionUpdate"].startswith(("user_message", "agent_message"))]
    require(len(work) == 3 and work == list(range(work[0], work[0] + 3)) and
            [resume[i]["sessionUpdate"] for i in work] == ["terminal_update", "tool_call_update", "terminal_update"],
            "unexpected replay work sequence")
    saved_order = order(history)
    require(order(resume) == [s for s in saved_order if s != "in_progress"], "completion order changed")
    require(compare_execution(translated, translated, resume)[0] == "matched", "unverified execution")
    terminal = execution(history)[0][1]
    # A capabilities-only patch also projects to an ID-only update. Only the
    # introduction immediately preceding a matching background state is synthetic.
    synthetic = set()
    for i, state in enumerate(live):
        if state["sessionUpdate"] != "state_update":
            continue
        refs = [b["terminalId"] for b in state.get("background") or [] if b["type"] == "terminal"]
        if refs:
            require(refs == [terminal] and i > 0 and live[i - 1] ==
                    {"sessionUpdate": "terminal_update", "terminalId": terminal},
                    "missing or unexpected background terminal header")
            synthetic.add(i - 1)
    patches = {"user_message_chunk", "agent_message_chunk", "tool_call_update", "terminal_update"}
    require(all(p["sessionUpdate"] in patches | {"state_update", "usage_update", "session_info_update"}
                for p in live), "unsupported client event")
    same("published work", [p for p in history if p["sessionUpdate"] in patches],
         [p for i, p in enumerate(live) if p["sessionUpdate"] in patches and i not in synthetic])
    require(suffix and suffix[-1] == {"sessionUpdate": "state_update", "state": "idle", "background": []}
            and all(p["sessionUpdate"] in ("session_info_update", "usage_update") for p in suffix[:-1]),
            "unverified successor work or state")
    return history + [{"sessionUpdate": "replay_complete"}] + suffix


def verify_wire(db, frames, wire):
    same("isolated hybrid wire", frames, wire)
    exists = db.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='native_continuations'")
    if exists.fetchone():
        require(db.execute("SELECT 1 FROM native_continuations LIMIT 1").fetchone() is None,
                "unexpected durable continuation")


def verify_next(before, after, source, live, history, prior=()):
    same("journal prefix", before, after[:len(before)])
    def message_rows(rows):
        return [r for r in rows if r["sessionUpdate"] in ("user_message_chunk", "agent_message_chunk")]

    # One explicit later prompt. Neither the empty observer nor the sealed
    # preview is a witness for delivery of this turn.
    old_ids = {p["messageId"] for rows in (history, prior) for p in rows if "messageId" in p}
    for rows in (source, live):
        require(not any("toolCallId" in p or p["sessionUpdate"] == "replay_complete" for p in rows),
                "unexpected work or repeated history")
        require([p["stopReason"] for p in rows if "stopReason" in p] == ["end_turn"], "turn end")
    chunks = [message_rows(rows) for rows in (source, live, after[len(before):])]
    for seq in chunks:
        require(len(seq) >= 2 and seq[0]["sessionUpdate"] == "user_message_chunk"
                and all(p["sessionUpdate"] == "agent_message_chunk" for p in seq[1:]), "next turn order")
        ids = {p["messageId"] for p in seq}
        require(len(ids) == 2 and all(ids) and not ids.intersection(old_ids) and
                all(p["messageId"] != seq[0]["messageId"] for p in seq[1:]), "next message identity")
    native, client, journal = chunks
    require(client[0]["messageId"] == journal[0]["messageId"], "journal prompt ID")
    same("assistant chunks", native[1:], client[1:])
    require(len({seq[1]["messageId"] for seq in chunks}) == 1, "reply ID")
    require(all(seq[0]["content"] == client[0]["content"] for seq in chunks), "new prompt")
    steer = [p for p in history if p["sessionUpdate"] == "user_message_chunk"][-1]
    word = steer["content"]["text"].split("Remember the test word ")[1].split(" ")[0]
    require(len(word) == 10 and word not in client[0]["content"]["text"], "invalid recall challenge")
    prior_reply = "".join(p["content"]["text"] for p in history if p["sessionUpdate"] == "agent_message_chunk")
    require(word not in prior_reply, "challenge already appeared in an assistant answer")
    for seq in chunks:
        require("".join(p["content"]["text"] for p in seq[1:]).strip() == word, "recall mismatch")
    return client[0]["content"]


def verify_text_flow(source, wire):
    # The conductor publishes its own running state and input before the
    # native echo. Keep every other position. State metadata and usage
    # snapshots are projected separately and are outside this comparison.
    def kind(row):
        return row["sessionUpdate"]

    def state(row, phase):
        require(kind(row) == "state_update" and row["state"] == phase
                and row.get("background") == [] and row.get("error") is None
                and row.get("stopReason") == ("end_turn" if phase == "idle" else None),
                "unexpected foreground boundary")

    require(len(wire) == len(source) + 1 and len(source) >= 4, "unexpected turn length")
    state(wire[0], "running")
    require(kind(wire[1]) == "user_message_chunk", "missing service input")
    for rows in (source, wire[2:]):
        state(rows[0], "running")
        state(rows[-1], "idle")
    echoed = False
    expected = []
    for row in source[1:-1]:
        if kind(row) == "user_message_chunk":
            require(not echoed and row["content"] == wire[1]["content"], "unexpected native input")
            echoed = True
        else:
            require(kind(row) in ("session_info_update", "usage_update") or
                    (echoed and kind(row) == "agent_message_chunk"), "unaccounted native work")
            expected.append(row)
    require(echoed, "missing native input")
    same("native updates", expected, wire[3:-1])


def verify_joined_turns(before, middle, after, history, resume, source, live, concurrent,
                        final_source, final_live):
    # Compare every projected frame, including states. Native and service user
    # IDs may differ, but neither identity may reappear in the subsequent turn.
    same("concurrent delivery", concurrent, live)
    verify_text_flow(source, live)
    verify_text_flow(final_source, final_live)
    first = verify_next(before, middle, source, live, history, resume)
    second = verify_next(middle, after, final_source, final_live, history, resume + source + live)
    require(first != second, "expected two distinct questions")


def audit(directory, db, tool_steer, preview=False, wire=False, next_turn=False, race=False, *, initial_journal=None):
    history, resume, suffix, observer = [lines(directory / (name + ".jsonl"))
                                        for name in ("history", "resume", "suffix", "observer")]
    require(history and resume and suffix, "missing history, resume or suffix")
    a, root, conn, pos = one(db, "SELECT adapter,root,connection,position FROM native_checkpoints")
    adapter, session, raw, digest = one(db, "SELECT adapter,root,inputs,digest FROM native_dialogue_v1")
    require((a, root) == (adapter, session), "input scope")
    inputs = json.loads(raw)
    require([i["Steer"] for i in inputs] == ([False, True] if tool_steer else [False]), "input roles")
    mapping = {i["Id"]: i["NativeId"] for i in inputs}
    require(len(mapping) == len(set(mapping.values())) == len(inputs) and all(mapping) and all(mapping.values()),
            "missing or ambiguous input binding")
    journal = list((directory / "journal").glob("*.jsonl"))
    require(len(journal) == 1, "expected one journal")
    def chunks(rows):
        return [{k: row[k] for k in ("sessionUpdate", "messageId", "content")}
                for row in rows if row["sessionUpdate"] in ("user_message_chunk", "agent_message_chunk")]
    entries = lines(initial_journal or (directory / "journal-before.jsonl" if next_turn else journal[0]))
    same("journal", chunks(history), chunks(entries))
    user_rows = [p for p in entries if p["sessionUpdate"] == "user_message_chunk"]
    require([bool((p.get("_meta") or {}).get("gorynych/steered")) for p in user_rows] ==
            [i["Steer"] for i in inputs], "journal Steer mismatch")
    same("input blocks", [json.loads(block) for i in inputs for block in i["Blocks"]],
         [p for p in history if p["sessionUpdate"] == "user_message_chunk"])
    translated = []
    for p in history:
        if p["sessionUpdate"] in ("user_message", "user_message_chunk"):
            p = dict(p, messageId=mapping[p["messageId"]])
        translated.append(header(p))
    if tool_steer:
        require(messages(translated) == messages(resume), "message roles, IDs or joined text differ")
        print(f"observer_frames={len(observer)} message_roles_ids_text=matched")
        check_source(db, directory, (a, root), conn, pos, history, resume)
        if preview:
            require(a == "codex-acp" and not observer, "expected isolated Codex refusal")
            source = lines(directory / "source.jsonl")
            require(all(p["sessionUpdate"] in {"state_update", "usage_update", "session_info_update",
                        "terminal_update", "tool_call_update", "agent_message_chunk", "user_message_chunk"}
                        for p in source), "unsupported source event")
            same("native message chunks", [p for p in source if p["sessionUpdate"].endswith("_chunk")],
                 [p for p in translated if p["sessionUpdate"].endswith("_chunk")])
            frames = hybrid_preview(history, translated, resume, lines(directory / "live.jsonl"), suffix)
            if wire:
                verify_wire(db, frames, lines(directory / "hybrid.jsonl"))
            if next_turn:
                joined = directory / "joined.jsonl"
                if race or joined.exists():
                    same("joined subscriber", frames, lines(joined))
                source = lines(directory / "next-source.jsonl")
                live = lines(directory / "next-live.jsonl")
                if race:
                    verify_joined_turns(entries, lines(directory / "journal-after.jsonl"), lines(journal[0]),
                                        history, resume, source, live, lines(directory / "concurrent.jsonl"),
                                        lines(directory / "final-source.jsonl"), lines(directory / "final-live.jsonl"))
                    print(f"joined race matched: prefix={len(frames)} concurrent={len(live)} final turn verified")
                else:
                    verify_next(entries, lines(journal[0]), source, live, history, resume)
                    print("next turn matched across adapter, client and journal")
            verdict = "matched isolated hybrid wire" if wire else "offline preview only"
            print(f"{verdict}: history={len(history)} marker=1 suffix={len(suffix)} "
                  f"total={len(frames)}")
            return frames
        require(order(history) == order(resume), "message and tool transition order differs")
    same("native resume", translated, [header(p) for p in resume])
    require(suffix and suffix[-1].get("state") == "idle", "missing final idle")
    require(not any(p["sessionUpdate"] == "replay_complete" for p in history + suffix), "unexpected marker")
    same("observer", history + [{"sessionUpdate": "replay_complete"}] + suffix, observer)
    aa, rr, prev, n, d, new, marker, payload = one(db,
        "SELECT adapter,root,predecessor,position,digest,connection,marker,suffix FROM native_continuations")
    require((aa, rr, prev, n, d) == (a, root, conn, pos, digest) and new != conn, "predecessor mismatch")
    batch = json.loads(payload)["_meta"]["gorynych/nativeReplaySuffix"]
    require(batch["rangeV1"]["after"] == marker and batch["position"] == marker + len(suffix), "suffix bounds")
    same("stored suffix", suffix, updates(batch, root, new))
    print(f"matched {a}: history={len(history)} marker=1 suffix={len(suffix)} observer={len(observer)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--tool-steer", action="store_true", help="require the combined live fixture")
    parser.add_argument("--hybrid-preview", action="store_true",
                        help="simulate saved history plus an idle suffix after strict refusal (offline only)")
    parser.add_argument("--hybrid-wire", action="store_true",
                        help="also require the isolated hybrid.jsonl output and no saved continuation")
    parser.add_argument("--next-turn", action="store_true",
                        help="also verify recall on the ordinary client after the isolated preview")
    parser.add_argument("--follow", action="store_true",
                        help="also verify one continuous history and live subscription in following.jsonl")
    parser.add_argument("--joined-race", action="store_true",
                        help="require concurrent delivery and a second turn from the joined client")
    args = parser.parse_args()
    try:
        uri = (args.directory / "capture.db").resolve().as_uri() + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True)) as connection:
            connection.execute("BEGIN")
            next_turn = args.next_turn or args.follow or args.joined_race
            wire = args.hybrid_wire or next_turn
            preview = args.hybrid_preview or wire
            frames = audit(args.directory, connection, args.tool_steer or preview, preview, wire, next_turn, args.joined_race)
            if args.follow:
                live = lines(args.directory / "next-live.jsonl")
                following = lines(args.directory / "following.jsonl")
                same("continuous observer", frames + live, following)
                print(f"continuous observer matched: prefix={len(frames)} live={len(live)} total={len(following)}")
    except (OSError, sqlite3.Error, ValueError, KeyError, TypeError, IndexError, AttributeError) as error:
        sys.exit(f"not verified: {error}")
