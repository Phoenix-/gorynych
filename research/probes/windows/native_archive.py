"""Rehearse native visibility and stops from a closed Gorynych SQLite copy.

Only the two metadata files are eligible as initial input to a fresh profile.
There is no service control, session resumption, or in-place import here.
"""

import argparse
from collections import Counter
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import sys

from native_cutover_store import absolute_directory, digest, ordinary, separate, write_json
from native_switch_review import require, snapshot

PROVIDERS = ("codex-acp", "claude-acp")
ALIASES = {**{a: a for a in PROVIDERS}, "codex": "codex-acp", "claude": "claude-acp"}
UUID = re.compile(r"[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}")
ARCHIVE = Path("native-archive/archive.json")
HOLDS = Path("Gorynych-native-coordination/holds.json")
SUMMARY = Path("review.json")


def identity(value):
    return hashlib.sha256(value.encode("utf-8")).hexdigest().upper()


def read_catalog(folder):
    folder = absolute_directory(folder)
    providers = {}
    for agent in PROVIDERS:
        file = folder / (agent + ".sha256")
        ordinary(file)
        rows = file.read_text(encoding="utf-8-sig").splitlines()
        require(all(re.fullmatch(r"[A-F0-9]{64}", r) for r in rows) and len(rows) == len(set(rows)),
                "Invalid catalog or repeated native ID")
        providers[agent] = set(rows)
    require(not set.intersection(*providers.values()), "Ambiguous native ID across adapters")
    return providers


# Compare both copies of each index field. Project only identity and flags
# out of the stored JSON. Credentials and working directories stay in SQLite.
ROWS = """
SELECT session_id, agent, deleted, draft, archived,
       json_extract(record_json, '$.sessionId'), json_extract(record_json, '$.agent'),
       json_type(record_json, '$.deleted'), json_type(record_json, '$.draft'),
       json_type(record_json, '$.archived'), json_type(record_json, '$.hold'),
       json_extract(record_json, '$.hold.owner'),
       EXISTS (SELECT 1 FROM json_each(record_json)
               WHERE key IN ('sessionId','agent','deleted','draft','archived','hold')
               GROUP BY key HAVING COUNT(*) > 1),
       (SELECT COUNT(*) FROM json_each(record_json, '$.hold') WHERE key='owner')
FROM sessions
"""


def collect(backup, catalog):
    folder = absolute_directory(backup)
    files = snapshot(folder)
    database = folder / "gorynych.db"
    before = digest(database)
    lists = read_catalog(catalog)
    archive, holds, seen = [], [], set()
    counts = {agent: Counter(catalog=len(keys)) for agent, keys in lists.items()}
    keysets = {agent: identity("\n".join(sorted(keys))) for agent, keys in lists.items()}
    excluded = Counter()
    with closing(sqlite3.connect(database.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        require(db.execute("PRAGMA quick_check").fetchall() == [("ok",)], "Failed SQLite check")
        for (root, source, deleted, draft, archived, index, provider, gone, temp, flag, hold,
             owner, duplicate, owners) in db.execute(ROWS):
            require(root == index and source == provider and not duplicate and
                    isinstance(root, str) and isinstance(source, str), "Inconsistent session identity")
            for column, record in ((deleted, gone), (draft, temp), (archived, flag)):
                require(column in (0, 1) and record in (None, "true", "false") and
                        bool(column) == (record == "true"), "Inconsistent session flag")
            if deleted or draft or source not in ALIASES:
                if archived:
                    excluded["deletedOrDraft" if deleted or draft else "otherProvider"] += 1
                if hold:
                    excluded["heldOutsideScope"] += 1
                continue
            if not archived and not hold:
                continue
            # Only exact native IDs can cross from the old CLI adapters.
            agent = ALIASES[source]
            require(root and root == root.strip() and len(root.encode("utf-16-le")) <= 1024 and
                    all(ord(c) >= 32 and not 127 <= ord(c) <= 159 for c in root) and
                    (agent == source or UUID.fullmatch(root)), "Ambiguous legacy session ID")
            require((agent, root) not in seen, "Repeated legacy session identity")
            seen.add((agent, root))
            key = identity(root)
            require(not any(key in keys for name, keys in lists.items() if name != agent),
                    "A legacy flag belongs to a different provider")
            listed = key in lists[agent]
            if archived:
                archive.append([agent, root])
                counts[agent]["flags"] += 1
                counts[agent]["hidden" if listed else "absent"] += 1
                if agent != source:
                    counts[agent]["legacy"] += 1
            if hold:
                require(hold == "object" and owners == 1 and owner in ("parent", "user"),
                        "Unresolved stop owner")
                holds.append([agent, root, "parent"] if owner == "parent" else [agent, root])
                counts[agent][owner + "Holds"] += 1

    for facts in counts.values():
        facts["visible"] = facts["catalog"] - facts["hidden"]
    require(before == digest(database) and files == snapshot(folder) and lists == read_catalog(catalog), "The source copy changed")
    result = {ARCHIVE: {"version": 1, "roots": sorted(archive)}, HOLDS: {"version": 1, "roots": sorted(holds)}}
    for data in result.values():
        require(len(json.dumps(data, sort_keys=True, indent=2)) < 16 * 1024 * 1024, "Too many native flags")
    result[SUMMARY] = {"version": 1, "providers": counts, "excluded": excluded,
                       "archive": len(archive), "held": len(holds), "sourceSha256": before,
                       "catalogDigests": keysets}
    return result


def compare(folder, expected):
    folder = absolute_directory(folder)
    for key, data in expected.items():
        path = folder / key
        ordinary(path.parent, directory=True)
        ordinary(path)
        exact = json.dumps(data, sort_keys=True, indent=2) + "\n"
        require(path.read_bytes() == exact.encode("utf-8"), "Rehearsal file mismatch")


def rehearse(backup, catalog, output=None, verify=False):
    data = collect(backup, catalog)
    if output is not None:
        require(output.name not in ("", ".", "..") and output.is_absolute(), "Use a fresh absolute directory")
        require(".." not in output.parts, "Use an unambiguous output path")
        separate(backup, output)
        separate(catalog, output)
        if not verify:
            # Never write an existing profile. The summary is written last.
            require(os.name != "nt" or sys.version_info >= (3, 13), "A private Windows directory needs Python 3.13+")
            output.mkdir(mode=0o700, exist_ok=False)
            for name in (ARCHIVE, HOLDS):
                (output / name.parent).mkdir(mode=0o700)
                write_json(output / name, data[name])
            write_json(output / SUMMARY, data[SUMMARY])
        compare(output, data)
    return data[SUMMARY]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--backup", required=True, type=Path)
    parser.add_argument("--catalog", required=True, type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--output", type=Path, help="new directory under an existing private parent")
    mode.add_argument("--verify", type=Path, help="compare a prior rehearsal with the same closed inputs")
    args = parser.parse_args()
    try:
        summary = rehearse(args.backup, args.catalog, args.output or args.verify, args.verify is not None)
    except (OSError, sqlite3.Error, ValueError) as error:
        # A path or parser error can contain private material.
        parser.exit(1, f"Native metadata check failed ({type(error).__name__}). No service was changed.\n")
    print(json.dumps(summary, sort_keys=True))


if __name__ == "__main__":
    main()
