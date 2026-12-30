"""Make a verified replacement *copy* of a closed Zed channel database for #207.

Always operate on a separate snapshot. Only two import indexes may change.
The live editor database is never opened by SQLite or modified in place.
"""

from contextlib import closing
from pathlib import Path
import sqlite3

from native_archive import ARCHIVE, identity, read_catalog
from native_cutover_store import absolute_directory, digest, read_json, separate, tree
from native_daily_stage import copy_files, folder_index
from native_switch_review import require
from native_zed_copy import SERVERS, compare_profile, private_snapshot, rehearse_local_cards

DATABASE = "db.sqlite"
EPHEMERAL = {DATABASE, DATABASE + "-wal", DATABASE + "-shm"}
PROTECTED = ("deleteImportedThread", "sendArchive", "sendRestore", "applyArchive", "applyRestore")


def require_covered(db, lists, roots):
    for root in roots:
        found = db.execute("""SELECT count(*) FROM sidebar_threads
            WHERE agent_id='Gorynych: Codex ACP' AND remote_connection IS NULL
              AND session_id=? AND archived=0""", (root,)).fetchone()
        require(found == (1,) and identity(root) in lists["codex-acp"],
                "A pilot tab is not visible in both the editor and the native catalog")


def verified_plan(db, lists, flags, keep, roots):
    require_covered(db, lists, roots)
    result = rehearse_local_cards(db, lists, flags, keep)
    for facts in result["providers"].values():
        require(not any(facts.get(k, 0) for k in PROTECTED), "Review editor removals or conflicting archive flags")
    require(result.get("localCardsSimulated", 0) == len(keep), "Unverified local card")
    return result


def retain(db, lists, flags, keep, roots, expected):
    # The independent rehearsal has already checked trigger absence, both
    # mirrors and the exact missing set. Repeat against the output only.
    require(verified_plan(db, lists, flags, keep, roots) == expected, "The editor snapshot changed")
    db.execute("PRAGMA trusted_schema=OFF")
    db.execute("PRAGMA foreign_keys=ON")
    require(db.execute("PRAGMA foreign_key_check").fetchone() is None, "Broken source links")
    selected = set(map(tuple, keep))
    before = db.total_changes
    with db:
        db.execute("BEGIN IMMEDIATE")
        records = db.execute("""SELECT agent_id, session_id FROM sidebar_threads
            WHERE remote_connection IS NULL AND session_id IS NOT NULL AND archived=0""").fetchall()
        for name, root in records:
            agent = SERVERS.get(name)
            if agent is None or (agent, identity(root)) not in selected:
                continue
            require(identity(root) not in lists[agent], "Local retention may only address missing rows")
            for sql in ("""UPDATE auto_import_known_sessions_by_source SET imported=0
                                    WHERE remote='' AND agent_id=? AND session_id=? AND imported=1""",
                        """UPDATE auto_import_known_sessions SET imported=0
                                    WHERE agent_id=? AND session_id=? AND imported=1"""):
                require(db.execute(sql, (name, root)).rowcount == 1, "Import mirrors disagree")
        require(db.total_changes - before == 2 * len(selected), "Unexpected import changes")
        actual = compare_profile(db, lists, flags)
        require(actual == {k: v for k, v in expected.items() if k != "localCardsSimulated"},
                "Retention changed the wrong editor rows")
        require_covered(db, lists, roots)
        require(db.execute("PRAGMA foreign_key_check").fetchone() is None, "Broken target links")
    return actual


def prepare_channel(source, destination, scratch, *, catalog, seed, keep, roots):
    """Output is a new sibling of a private staging tree, never the active Zed channel."""
    absolute_directory(scratch)
    require(not destination.exists() and ".." not in destination.parts, "Use a fresh editor staging folder")
    for folder in (source, catalog, seed, scratch):
        separate(folder, destination)
    lists = read_catalog(catalog)
    flags = read_json(seed / ARCHIVE)["roots"]
    saved = folder_index(source)
    with private_snapshot(source, scratch) as db:
        plan = verified_plan(db, lists, flags, keep, roots)
        destination.mkdir(mode=0o700)
        for folder in tree(source)[1]:
            (destination / folder).mkdir(parents=True, exist_ok=True)
        other = {name: sha for name, sha in saved.items() if name not in EPHEMERAL}
        copy_files(source, destination, other)
        database = destination / DATABASE
        # The snapshot includes committed WAL pages. Consolidate them into
        # the new database and leave both original sidecars untouched.
        with closing(sqlite3.connect(database)) as working:
            db.backup(working)
            expected = retain(working, lists, flags, keep, roots, plan)
            require(working.execute("PRAGMA quick_check").fetchall() == [("ok",)], "Editor image failed SQLite check")
    require(folder_index(source) == saved, "Source changed during copy")
    require(folder_index(destination) == {**other, DATABASE: digest(database)},
            "Unexpected files or outstanding journal in the replacement channel")
    with closing(sqlite3.connect(database.as_uri() + "?mode=ro&immutable=1", uri=True)) as reopened:
        reopened.execute("PRAGMA trusted_schema=OFF")
        require(reopened.execute("PRAGMA integrity_check").fetchall() == [("ok",)], "Invalid staged database")
        require(compare_profile(reopened, lists, flags) == expected, "Final editor image changed")
        require_covered(reopened, lists, roots)
    return {"source": saved, "candidate": folder_index(destination), "cards": len(keep), "counts": expected}
