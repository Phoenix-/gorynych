"""Count coordination records on a closed Gorynych SQLite backup. Never starts a client."""

import argparse
from collections import Counter
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import stat
import sys


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def snapshot(folder):
    # SQLite skips locking in immutable mode. Inspect only a clean,
    # self-contained copy and never attempt a checkpoint or repair.
    facts = {}
    for name in ("sessions.clean", "gorynych.db", "maintenance.json",
                 "gorynych.db-wal", "gorynych.db-shm", "gorynych.db-journal"):
        try:
            s = (folder / name).lstat()
        except FileNotFoundError:
            continue
        attributes = getattr(s, "st_file_attributes", 0)
        require(stat.S_ISREG(s.st_mode) and not (attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT),
                "Expected ordinary backup files")
        require(not name.startswith("gorynych.db-"), "SQLite sidecar present, check the stopped copy")
        facts[name] = s.st_dev, s.st_ino, s.st_size, s.st_mtime_ns
    require("sessions.clean" in facts and (folder / "sessions.clean").read_bytes() == b"1\n"
            and "gorynych.db" in facts, "Expected a clean shutdown and a database")
    return facts


def record(value):
    data = json.loads(value)
    require(isinstance(data, dict), "Invalid stored record")
    return data


def maintenance(folder, files):
    if "maintenance.json" not in files:
        return None
    data = record((folder / "maintenance.json").read_text(encoding="utf-8-sig"))
    agents = data.get("agents")
    require(type(data.get("stoppedAll")) is bool and isinstance(agents, list)
            and all(isinstance(a, str) and a for a in agents), "Unreadable maintenance record")
    return data["stoppedAll"], set(agents)


def review(folder, roots=()):
    require(len(set(roots)) == len(roots) and all(roots), "Expected distinct session IDs")
    files = snapshot(folder)
    stops = maintenance(folder, files)
    total = Counter()
    selected = {root: Counter() for root in roots}
    uri = (folder / "gorynych.db").resolve(strict=True).as_uri() + "?mode=ro&immutable=1"
    with closing(sqlite3.connect(uri, uri=True)) as db:
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("PRAGMA temp_store=MEMORY")
        minimum = db.execute("SELECT min_reader_version FROM storage_schema WHERE id=1").fetchone()
        require(db.execute("PRAGMA user_version").fetchone() == (5,) and minimum
                and type(minimum[0]) is int and 1 <= minimum[0] <= 5, "Expected Gorynych schema 5")
        require(db.execute("PRAGMA integrity_check").fetchall() == [("ok",)]
                and db.execute("PRAGMA foreign_key_check").fetchone() is None, "Database integrity check failed")

        def count(root, field):
            total[field] += 1
            if root in selected:
                selected[root][field] += 1

        for root, agent, hidden, payload in db.execute(
                "SELECT session_id, agent, deleted OR archived OR draft, record_json FROM sessions"):
            data = record(payload)
            require(data.get("sessionId") == root and data.get("agent") == agent,
                    "Session index does not match the record")
            count(root, "sessions")
            if hidden:
                count(root, "archived, deleted or draft")
            if stops and (stops[0] or agent in stops[1]):
                count(root, "under an adapter or global stop")
            hold = data.get("hold")
            if hold is not None:
                require(isinstance(hold, dict), "Invalid session hold")
                owner = hold.get("owner")
                count(root, "hold by " + (owner if owner in ("parent", "user") else "unknown owner"))
            if data.get("pendingStopLine") is not None or data.get("holdNoticeBacklog"):
                count(root, "stop or hold notices")
        require(all(s["sessions"] == 1 for s in selected.values()), "Selected session missing from backup")

        for sender, recipient, delivered, payload in db.execute(
                "SELECT sender, recipient, delivered, payload_json FROM mailbox_entries"):
            data = record(payload)
            require(isinstance(sender, str) and isinstance(recipient, str)
                    and data.get("sender") == sender and data.get("recipient") == recipient
                    and delivered in (0, 1) and data.get("delivered") is bool(delivered),
                    "Mailbox index does not match the record")
            for flag in ("started", "handoffUncertain"):
                require(data.get(flag) is None or type(data[flag]) is bool, "Invalid mailbox flag")
            if not delivered:
                count(recipient, "pending inbound")
                count(sender, "pending outbound")
                if data.get("started"):
                    count(recipient, "pending inbound already started")
                if recipient.startswith("outside:"):
                    count(sender, "pending for an outside reader")
            # Failed handoffs can already have delivered=1. They need a
            # separate review even when the pending queue is empty.
            if data.get("handoffUncertain"):
                count(recipient, "uncertain inbound")
                count(sender, "uncertain outbound")
            claim = data.get("acpSubmission")
            if claim is not None:
                require(isinstance(claim, dict), "Invalid submission")
                if claim.get("reservingReport") is not None or claim.get("pendingReport") is not None:
                    count(recipient, "mail retaining a report")

        for child, status, ack in db.execute("SELECT child_id, status, producer_ack FROM reports"):
            if status == "reserved":
                count(child, "reserved reports")
            if not ack:
                count(child, "reports awaiting producer acknowledgement")
        for child, status in db.execute("SELECT child_id, status FROM spawn_assignments"):
            if status == "open":
                count(child, "open spawn assignments")
        for child, status, payload in db.execute("SELECT child_id, status, payload_json FROM mailbox_assignments"):
            if status == "open":
                count(child, "open delegated assignments")
            item = record(payload)
            for key in ("coordinatorPreviousNotice", "coordinatorNotice"):
                notice = item.get(key)
                if notice is not None:
                    require(isinstance(notice, dict), "Invalid coordinator notice")
                    if notice.get("delivered") is not True:
                        require(isinstance(notice.get("recipient"), str), "Missing notice recipient")
                        count(notice["recipient"], "pending coordinator notices")
    require(snapshot(folder) == files, "The backup changed during inspection")
    return stops, total, list(selected.values())


def display(stops, total, selected):
    if stops is None:
        print("No maintenance file in this copy. Confirm stops independently.")
    else:
        print(f"Global stop {stops[0]}, individually stopped adapters {len(stops[1])}")
    print("Nonzero counts. Categories can overlap. This inventory never authorizes a retry or a writer.")
    print("Record".ljust(45), "All".rjust(8), *(f"Root {i+1}".rjust(8) for i in range(len(selected))))
    for field in sorted(total):
        print(field.ljust(45), *(str(c[field]).rjust(8) for c in [total, *selected]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("copy", type=Path, help="private copy from a stopped service, never a live directory")
    parser.add_argument("--root", action="append", default=[],
                        help="session ID to count separately, in argument order")
    args = parser.parse_args()
    try:
        display(*review(args.copy, args.root))
    except (ValueError, sqlite3.Error, OSError, RecursionError):
        # A parser error can include stored text or an identifying path.
        print("No inventory. Check the stopped copy, SQLite sidecars, schema, records and selected roots.",
              file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
