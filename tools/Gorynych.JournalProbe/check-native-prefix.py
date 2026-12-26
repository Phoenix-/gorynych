"""Audit one stopped Codex experiment with a durable prefix of N completed text turns."""
import argparse
from contextlib import closing
import hashlib
import json
from pathlib import Path
import runpy
import sqlite3
import sys
from uuid import UUID

probe = runpy.run_path(str(Path(__file__).with_name("check-native-follow.py")))
require, same, lines, one, messages = (probe[k] for k in ("require", "same", "lines", "one", "messages"))


def patches(rows, root, history):
    require(rows and all(x["History"] is history and x["SessionId"] == root
                         and x["OwnerSessionId"] is None for x in rows), "row route")
    return [x["Update"] for x in rows]


def text_turn(rows):
    result = []
    for role in ("user_message", "agent_message"):
        chunks = [x for x in rows if x["sessionUpdate"] == role + "_chunk"]
        require(chunks and all(x["content"]["type"] == "text" and x["messageId"] == chunks[0]["messageId"]
                               for x in chunks), "invalid text identity")
        result.append([role, chunks[0]["messageId"], "".join(x["content"]["text"] for x in chunks)])
    return result


def check_replay(original, expected, rows, suffix):
    same("native overlap", original, rows[:len(original)])
    require(all(x["sessionUpdate"] in ("user_message", "agent_message", "user_message_chunk",
                                      "agent_message_chunk") for x in rows[len(original):]), "extra replay work")
    require(messages(rows) == expected, "native overlap identities or text")
    require(suffix and suffix[-1] == dict(sessionUpdate="state_update", state="idle", background=[])
            and all(x["sessionUpdate"] in ("usage_update", "session_info_update") for x in suffix[:-1]),
            "unsettled replacement")


def read_prefix(db):
    adapter, root, conn, pos = one(db, "SELECT adapter,root,connection,position FROM native_checkpoints")
    a, r, digest = one(db, "SELECT adapter,root,digest FROM native_dialogue_v1")
    aa, rr, count, head = one(db, "SELECT adapter,root,ordinal,digest FROM native_hybrid_heads")
    require((adapter, root) == (a, r) == (aa, rr) and adapter == "codex-acp" and count > 0, "scope")
    previous = end = token = None
    hosts, owners, ids = {UUID(conn)}, set(), set()
    turns, expected, original = [], [], []
    for i, (a, r, ordinal, payload) in enumerate(db.execute(
            "SELECT adapter,root,ordinal,payload FROM native_hybrid_turns ORDER BY ordinal"), 1):
        entry = json.loads(payload)
        require((a, r, ordinal) == (adapter, root, i) and entry["Scope"] == dict(Adapter=a, Root=r)
                and entry["Previous"] == previous and entry["Digest"] == digest
                and entry["Checkpoint"] == dict(Connection=conn, Root=root, Position=pos), "predecessor")
        previous = hashlib.sha256(payload).hexdigest().upper()
        sample = entry["Sample"]
        if sample is not None:
            token = UUID(entry["Attachment"])
            host = UUID(sample["Next"]["Connection"])
            require(host.int and token.int and host not in hosts and token not in owners
                    and entry.get("PreviousEnd") == end, "segment predecessor")
            hosts.add(host)
            owners.add(token)
            marker, end = sample["Replay"]["End"], sample["Next"]
            history = patches(sample["Replay"]["History"], root, True)
            tail = patches(sample["Tail"], root, False)
            require(marker["Root"] == end["Root"] == root and marker["Position"] > 0
                    and marker["Connection"] == end["Connection"]
                    and end["Position"] - marker["Position"] >= len(tail), "segment range")
            if i == 1:
                original = history
                expected = messages(original)
                ids.update(m[1] for m in expected)
            check_replay(original, expected, history, tail)
        else:
            require(token and UUID(entry["Attachment"]) == token and entry.get("PreviousEnd") is None, "owner")
        turn = entry["Turn"]
        source, wire = patches(turn["Source"], root, False), turn["Wire"]
        require(turn["After"] == end and turn["End"]["Root"] == root
                and turn["End"]["Connection"] == end["Connection"]
                and turn["End"]["Position"] - end["Position"] >= len(source), "turn range")
        end = turn["End"]
        probe["verify_text_flow"](source, wire)
        native, agent = text_turn(source)
        service, reply = text_turn(wire)
        new = {native[1], service[1], agent[1]}
        require(len(new) == 3 and all(new) and not ids.intersection(new) and agent == reply
                and turn["Binding"] == dict(Item1=end["Connection"], Item2=service[1], Item3=native[1]), "binding")
        ids.update(new)
        expected.extend([native, agent])
        turns.append((sample, source, wire))
    require(len(turns) == count and previous == head, "missing or altered prefix")
    return turns


def client_replay(history, replay, count):
    def execution(rows):
        result, display = probe["execution"](rows)
        return result[:-1], dict({"signal": None}, **result[-1]), display

    require(execution(history) == execution(replay), "changed tool result or display")
    tool = next(x for x in history if x["sessionUpdate"] == "tool_call_update")
    link = {k: tool[k] for k in ("sessionUpdate", "toolCallId", "content")}
    work = [x for x in replay if x != link]
    require(all(x["sessionUpdate"] in ("user_message", "agent_message", "user_message_chunk",
                                      "agent_message_chunk", "terminal_update", "tool_call_update") for x in work),
            "unexpected service work")
    require(probe["order"](work) == probe["order"](history) + ["user_message", "agent_message"] * count,
            "changed service work order")


def audit(directory, db):
    def read(name):
        return lines(directory / (name + ".jsonl"))

    turns = read_prefix(db)
    frames = probe["audit"](directory, db, True, True, True, initial_journal=directory / "journal-before.jsonl")
    same("joined frames", frames, read("joined"))
    history, resume = read("history"), read("resume")
    native, service = messages(resume), messages(history)
    before, prior = read("journal-before"), list(resume)
    expected_files = {f"turn-{i}-{part}.jsonl" for i in range(1, len(turns)+1) for part in ("live", "source")}
    require({p.name for p in directory.glob("turn-*.jsonl")} == expected_files, "turn artifact count")
    for i, (sample, source, wire) in enumerate(turns, 1):
        if sample is not None:
            label = f"restart-{i-1}-" if i > 1 else ""
            same("stored replay", read(label + ("history" if i > 1 else "resume")),
                 [x["Update"] for x in sample["Replay"]["History"]])
            same("stored suffix", read(label + "suffix"), [x["Update"] for x in sample["Tail"]])
        same("native turn", read(f"turn-{i}-source"), source)
        same("published turn", read(f"turn-{i}-live"), wire)
        if i == 1:
            same("concurrent delivery", read("concurrent"), wire)
        after = read(f"journal-after-{i}")
        probe["verify_next"](before, after, source, wire, history, prior)
        prior.extend(source + wire)
        native.extend(text_turn(source))
        service.extend(text_turn(wire))
        before = after
        label = f"restart-{i}-"
        if i == len(turns) or (directory / (label + "history.jsonl")).exists():
            check_replay(resume, native, read(label + "history"), read(label + "suffix"))
            client = read(label + "client")
            marker, = [j for j, x in enumerate(client) if x["sessionUpdate"] == "replay_complete"]
            client_replay(history, client[:marker], i)
            require(messages(client[:marker]) == service, "service replay identities or text")
            require(all(x["sessionUpdate"] in ("session_info_update", "usage_update", "available_commands_update",
                        "config_option_update") or (x["sessionUpdate"] == "state_update" and x["state"] == "idle"
                        and not x.get("background") and not x.get("error")) for x in client[marker+1:]),
                    "unexpected post-replay work")
    journal, = (directory / "journal").glob("*.jsonl")
    final = lines(journal)
    same("final journal prefix", before, final[:len(before)])
    require(all(p["sessionUpdate"] in ("session_info_update", "usage_update")
                for p in final[len(before):]), "unexpected journal work")
    print(f"verified {len(turns)} turns, {sum(t[0] is not None for t in turns)} segment(s), {len(service)} messages")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    try:
        uri = (args.directory / "capture.db").resolve().as_uri() + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True)) as db:
            db.execute("BEGIN")
            audit(args.directory, db)
    except (OSError, sqlite3.Error, ValueError, KeyError, TypeError, IndexError, AttributeError) as error:
        sys.exit(f"not verified: {error}")
