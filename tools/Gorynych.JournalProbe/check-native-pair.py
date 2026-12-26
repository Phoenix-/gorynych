"""Cross-check a stopped two-turn SQLite snapshot against independent ACP traces."""
import argparse
import hashlib
import json
from pathlib import Path
import runpy
import sqlite3
import sys
from contextlib import closing
from uuid import UUID

probe = runpy.run_path(str(Path(__file__).with_name("check-native-follow.py")))
require, same, lines, one = (probe[k] for k in ("require", "same", "lines", "one"))


def verify_pair(directory, db):
    adapter, root, conn, pos = one(db, "SELECT adapter,root,connection,position FROM native_checkpoints")
    a, r, digest = one(db, "SELECT adapter,root,digest FROM native_dialogue_v1")
    aa, rr, payload, checksum = one(db, "SELECT adapter,root,payload,checksum FROM native_hybrid_v1")
    require((adapter, root) == (a, r) == (aa, rr) and adapter == "codex-acp", "snapshot scope")
    require(hashlib.sha256(payload).digest() == checksum, "snapshot checksum")
    data = json.loads(payload)
    require(data["Scope"] == dict(Adapter=a, Root=r) and data["Digest"] == digest and
            data["Checkpoint"] == dict(Connection=conn, Root=root, Position=pos), "stale predecessor")
    sample = data["Sample"]
    host = sample["Next"]["Connection"]
    require(UUID(host).int and UUID(host) != UUID(conn) and UUID(data["Attachment"]).int, "host identity")

    def rows(name, records, history=False):
        require(records and all(x["History"] is history and x["SessionId"] == root
                                and x["OwnerSessionId"] is None for x in records), name + " route")
        raw = lines(directory / (name + ".jsonl"))
        same(name, raw, [x["Update"] for x in records])
        return raw

    def position(cursor):
        n = cursor["Position"]
        require(cursor["Connection"] == host and cursor["Root"] == root
                and type(n) is int and n > 0, "invalid cursor")
        return n

    rows("resume", sample["Replay"]["History"], True)
    tail = rows("suffix", sample["Tail"])
    after = sample["Next"]
    require(position(after) - position(sample["Replay"]["End"]) >= len(tail), "short suffix")
    for key, name in (("First", "next"), ("Second", "final")):
        turn = data[key]
        source = rows(name + "-source", turn["Source"])
        wire = lines(directory / (name + "-live.jsonl"))
        same(name + " delivered", wire, turn["Wire"])
        require(turn["After"] == after and position(turn["End"]) - position(after) >= len(source),
                name + " discontinuous range")
        echo, = [x["messageId"] for x in source if x["sessionUpdate"] == "user_message_chunk"]
        require(turn["Binding"] == dict(Item1=host, Item2=wire[1]["messageId"], Item3=echo),
                name + " binding")
        after = turn["End"]
    print(f"stored pair matched through position {position(after)} with unchanged predecessor {pos}")


def verify_restart(directory):
    def read(name):
        return lines(directory / (name + ".jsonl"))

    before = read("journal-before-restart")
    after = lines(next((directory / "journal").glob("*.jsonl")))
    same("journal across restart", before, after[:len(before)])
    require(all(p["sessionUpdate"] in ("session_info_update", "usage_update")
                for p in after[len(before):]), "new work during restart")
    native = read("restart-history")
    resume = read("resume")
    same("native prefix on second restart", resume, native[:len(resume)])
    suffix = read("restart-suffix")
    require(suffix and suffix[-1] == dict(sessionUpdate="state_update", state="idle", background=[])
            and all(x["sessionUpdate"] in ("session_info_update", "usage_update") for x in suffix[:-1]),
            "unexpected native work after restart")
    client = read("restart-client")
    marker, = [i for i, x in enumerate(client) if x["sessionUpdate"] == "replay_complete"]
    require(all(x["sessionUpdate"] in ("session_info_update", "usage_update", "available_commands_update",
                                      "config_option_update") or
                (x["sessionUpdate"] == "state_update" and x["state"] == "idle" and not x.get("background")
                 and not x.get("error")) for x in client[marker+1:]), "unexpected client work after replay")
    replay = client[:marker]
    original = read("history")
    def execution(rows):
        result, display = probe["execution"](rows)
        # Journal replay omits an absent signal. Keep every non-null signal.
        return result[:-1], dict({"signal": None}, **result[-1]), display

    require(execution(original) == execution(replay), "changed execution")
    tool = next(x for x in original if x["sessionUpdate"] == "tool_call_update")
    link = {k: tool[k] for k in ("sessionUpdate", "toolCallId", "content")}
    links = [x for x in replay if x["sessionUpdate"] == "tool_call_update" and "status" not in x]
    require(links == [link, link], "unexpected terminal references")
    work = [x for x in replay if x != link]
    expected_native = probe["messages"](resume)
    expected_service = probe["messages"](original)
    for name in ("next", "final"):
        for expected, src in ((expected_native, "source"), (expected_service, "live")):
            rows = read(name + "-" + src)
            for role in ("user_message", "agent_message"):
                parts = [x for x in rows if x["sessionUpdate"] == role + "_chunk"]
                expected.append([role, parts[0]["messageId"], "".join(x["content"]["text"] for x in parts)])
    for label, rows, expected in (("native", native, expected_native), ("service", replay, expected_service)):
        require(all(p["sessionUpdate"] in ("user_message", "user_message_chunk", "agent_message",
                                           "agent_message_chunk", "tool_call_update", "terminal_update")
                    for p in rows), "unexpected " + label + " event")
        require(probe["messages"](rows) == expected, label + " restart message mismatch")
    require(all(x["sessionUpdate"] in ("user_message", "user_message_chunk", "agent_message",
                                       "agent_message_chunk") for x in native[len(resume):]), "new native work")
    require(probe["order"](work) == probe["order"](original) +
            ["user_message", "agent_message"] * 2, "changed work order")
    print(f"second restart matched: {len(expected_native)} messages, journal prefix={len(before)}, "
          f"client replay={marker} (execution semantics only)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    try:
        uri = (args.directory / "capture.db").resolve().as_uri() + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True)) as db:
            db.execute("BEGIN")
            probe["audit"](args.directory, db, True, True, True, True, True)
            verify_pair(args.directory, db)
            verify_restart(args.directory)
    except (OSError, sqlite3.Error, ValueError, KeyError, TypeError, IndexError, AttributeError) as error:
        sys.exit(f"not verified: {error}")
