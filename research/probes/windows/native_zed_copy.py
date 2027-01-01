"""Dry run native archive reconciliation for a local Zed 72e664259a database.

No SQL connection to a source file. Project only identity and flags from a
verified private copy. Nothing contacts Zed, a service, a remote or a model.
"""

import argparse
from collections import Counter
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import sqlite3
import sys
import tempfile

from native_archive import ARCHIVE, PROVIDERS, identity, read_catalog
from native_cutover_store import absolute_directory, copy_leaf, digest, metadata, ordinary, separate
from native_switch_review import require

SERVERS = {"Gorynych: Codex ACP": "codex-acp", "Gorynych: Claude ACP": "claude-acp"}
OMP = "Gorynych: Oh My Pi"


def manifest(folder):
    result = {}
    for name in ("db.sqlite", "db.sqlite-wal", "db.sqlite-journal"):
        path = folder / name
        try:
            info = ordinary(path)
        except FileNotFoundError:
            continue
        require(not name.endswith("-journal"), "SQLite rollback journal present")
        result[name] = metadata(info), digest(path)
    require("db.sqlite" in result, "Zed database missing")
    return result


@contextmanager
def private_snapshot(source, scratch):
    # A rehearsal only. A byte copy of a changing live database is not a
    # cutover backup. Require stability on both sides of the actual copy.
    require(os.name != "nt" or sys.version_info >= (3, 13), "A private Windows temp folder requires Python 3.13+")
    source = absolute_directory(source)
    scratch = absolute_directory(scratch)
    separate(source, scratch)
    before = manifest(source)
    with tempfile.TemporaryDirectory(prefix="zed-review-", dir=scratch) as dest:
        folder = Path(dest)
        for name, (_, checksum) in before.items():
            copy, stable = copy_leaf(source / name, folder / name)
            require(stable and copy["sha256"] == checksum, "Zed input changed during copy")
        require(manifest(source) == before, "Zed input changed before review")
        # A local read-only connection can reconstruct the shared index of
        # the copied WAL. Never copy or open the editor's live -shm.
        uri = (folder / "db.sqlite").as_uri() + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True)) as db:
            db.execute("PRAGMA query_only=ON")
            db.execute("PRAGMA trusted_schema=OFF")
            require(db.execute("PRAGMA quick_check").fetchall() == [("ok",)], "Failed SQLite check")
            yield db
        require(manifest(source) == before, "Zed input changed during review")


def reconcile(local, reported_before, reported):
    # session_auto_import.rs, reconcile_archive. For a folderless thread the
    # caller skips this step, even when it is archived in the sidebar.
    if local == reported:
        return "same"
    if reported_before == reported or (reported_before is None and local):
        return "sendArchive" if local else "sendRestore"
    return "applyArchive" if reported else "applyRestore"


def plan(threads, known, listed, hidden, removals=None):
    """Dry run one complete import with no open tabs or drafts.

    Hash-only lists cannot establish whether a new row has work_dirs.
    Count such rows as candidates. A known missing thread stays deleted.
    """
    counts = Counter(listed=len(listed), threads=len(threads), known=len(known))
    for key in listed:
        if key in threads:
            local, has_folder = threads[key]
            counts["matched"] += 1
            if has_folder:
                previous = known.get(key, (False, None))[1]
                counts[reconcile(local, previous, key in hidden)] += 1
                if reconcile(local, previous, False) == "applyRestore":
                    counts["wouldRestoreWithoutOverlay"] += 1
            else:
                counts["folderless"] += 1
        elif key in known:
            counts["skippedMissingThread"] += 1
        else:
            counts["newArchivedCandidate" if key in hidden else "newCandidate"] += 1
    for key, (imported, _) in known.items():
        if key in listed:
            continue
        counts["forgetKnown"] += 1
        if key in threads:
            if imported and not threads[key][0]:
                counts["deleteImportedThread"] += 1
                if removals is not None:
                    removals.append(key)
            else:
                counts["preserveMissingThread"] += 1
    return counts


def compare_profile(db, lists, rows, show_missing=False):
    threads = {a: {} for a in (*PROVIDERS, "omp")}
    known = {a: {} for a in threads}
    outside = Counter()
    # Zed 72e664259a deserializes two newline-delimited PathLists. Its
    # worktree_paths_from_columns defaults to an empty WorktreePaths on
    # mismatched lengths. Compare the counts without returning paths.
    for server, root, remote, archived, worktree in db.execute("""
        SELECT agent_id, session_id, remote_connection IS NOT NULL, coalesce(archived,0),
               coalesce(folder_paths,'')<>'' AND coalesce(main_worktree_paths,'')<>''
               AND length(folder_paths) - length(replace(folder_paths,char(10),'')) =
                   length(main_worktree_paths) - length(replace(main_worktree_paths,char(10),''))
        FROM sidebar_threads"""):
        if remote:
            outside["remoteThreads"] += 1
        elif server not in SERVERS and server != OMP:
            outside["otherThreads"] += 1
        elif root is None:
            outside["noSession"] += 1
        else:
            agent = SERVERS.get(server, "omp")
            key = identity(root)
            require(key not in threads[agent] and archived in (0, 1), "Ambiguous local thread")
            threads[agent][key] = (bool(archived), bool(worktree))
    for server, root, remote, imported, archived in db.execute("""
        SELECT agent_id, session_id, remote<>'', imported, archived
        FROM auto_import_known_sessions_by_source"""):
        if remote:
            outside["remoteKnown"] += 1
        elif server not in SERVERS and server != OMP:
            outside["otherKnown"] += 1
        else:
            agent = SERVERS.get(server, "omp")
            key = identity(root)
            require(key not in known[agent] and imported in (0, 1) and archived in (None, 0, 1),
                    "Ambiguous stored import")
            known[agent][key] = (bool(imported), None if archived is None else bool(archived))
    outside["ompThreads"] = len(threads["omp"])
    outside["ompArchived"] = sum(row[0] for row in threads["omp"].values())
    outside["ompKnown"] = len(known["omp"])
    # An unconfigured adapter must not report a successful empty catalog.
    empty = plan(threads["omp"], known["omp"], set(), set())
    outside["ompDeletedIfEmptySuccess"] = empty["deleteImportedThread"]
    providers = {}
    removals = {}
    for agent in PROVIDERS:
        hidden = {identity(root) for provider, root in rows if provider == agent}
        local = {key for key, row in threads[agent].items() if row[0]}
        missing = [] if show_missing else None
        facts = plan(threads[agent], known[agent], lists[agent], hidden, missing)
        if missing:
            removals[agent] = sorted(missing)
        facts.update(localArchived=len(local), localOnlyArchived=len(local - hidden),
                     overlayOnlyArchived=len(hidden - local))
        providers[agent] = facts
    result = {"providers": providers, "outside": outside}
    if show_missing:
        result["missingImportedSha256"] = removals
    return result


def rehearse_local_cards(db, lists, rows, requested, show_missing=False):
    """Test a local-only transition against a second, in-memory database.

    Do not execute writes on the reviewed connection. Preserve every sidebar
    row, archived worktree association and remote entry. The local mirror for
    older Zed builds has to agree as well.
    """
    before = compare_profile(db, lists, rows, show_missing)
    unique = set(tuple(item) for item in requested)
    require(len(requested) == len(unique) and all(a in PROVIDERS for a, _ in unique),
            "Use unique local provider and digest pairs")
    if not unique:
        return before
    match = {}
    local = """
        SELECT s.agent_id, s.session_id, k.archived
        FROM sidebar_threads AS s JOIN auto_import_known_sessions_by_source AS k
            ON s.agent_id=k.agent_id AND s.session_id=k.session_id
        WHERE s.remote_connection IS NULL AND k.remote='' AND k.imported=1 AND s.archived=0
    """
    for name, root, archived in db.execute(local):
        agent = SERVERS.get(name)
        key = identity(root)
        if agent is None or key in lists[agent] or (agent, key) not in unique:
            continue
        require(archived in (0, None), "Unexpected archive history")
        match[agent, key] = (name, root, archived)
    require(match.keys() == unique, "Expected only missing local auto-imports")
    with closing(sqlite3.connect(":memory:")) as working:
        db.backup(working)
        working.execute("PRAGMA trusted_schema=OFF")
        require(not working.execute("""SELECT 1 FROM sqlite_schema WHERE type='trigger'
            AND tbl_name IN ('auto_import_known_sessions', 'auto_import_known_sessions_by_source')""").fetchone(),
                "Unexpected schema triggers")
        working.execute("BEGIN")
        for values in match.values():
            for table, scope in (("auto_import_known_sessions_by_source", " AND remote=''"),
                                 ("auto_import_known_sessions", "")):
                result = working.execute(
                    f"UPDATE {table} SET imported=0 WHERE agent_id=? AND session_id=? "
                    "AND imported=1 AND archived IS ?" + scope, values)
                require(result.rowcount == 1, "Import mirrors disagree")
        require(working.total_changes == 2 * len(match), "Unexpected writes in memory")
        after = compare_profile(working, lists, rows, show_missing)
        require(after["outside"] == before["outside"], "Non-local records affected")
        for agent in PROVIDERS:
            count = sum(1 for name, _ in unique if name == agent)
            expected = before["providers"][agent].copy()
            expected["deleteImportedThread"] -= count
            expected["preserveMissingThread"] += count
            require(after["providers"][agent] == expected, "Unexpected retention result")
        if show_missing:
            remaining = {(agent, key) for agent, keys in before["missingImportedSha256"].items() for key in keys}
            remaining -= unique
            require(remaining == {(a, k) for a, keys in after["missingImportedSha256"].items() for k in keys},
                    "Unexpected removal list")
        working.rollback()
        require(compare_profile(working, lists, rows, show_missing) == before, "Rollback mismatch")
    after["localCardsSimulated"] = len(match)
    return after


def review(source, scratch, backup, catalog, seed, keep_local=(), show_missing=False):
    from native_archive import compare, collect
    for folder in (seed, backup, catalog):
        separate(folder, scratch)
    lists = read_catalog(catalog)
    values = collect(backup, catalog)
    compare(seed, values)
    require(lists == read_catalog(catalog), "Catalog changed during review")
    with private_snapshot(source, scratch) as db:
        return rehearse_local_cards(db, lists, values[ARCHIVE]["roots"], keep_local, show_missing)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--zed-db-dir", type=Path, required=True, help="directory containing db.sqlite")
    parser.add_argument("--scratch", type=Path, required=True, help="existing separate directory for a temporary copy")
    parser.add_argument("--backup", type=Path, required=True, help="closed Gorynych copy")
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--seed", type=Path, required=True, help="verified native_archive.py rehearsal")
    parser.add_argument("--show-missing", action="store_true",
                        help="include only SHA-256 IDs of local cards the projected sync would remove")
    parser.add_argument("--keep-local", nargs=2, metavar=("AGENT", "SHA256"), action="append", default=[],
                        help="simulate retaining an absent imported row locally, in memory only")
    args = parser.parse_args()
    try:
        result = review(args.zed_db_dir, args.scratch, args.backup, args.catalog, args.seed,
                        args.keep_local, args.show_missing)
    except (OSError, sqlite3.Error, ValueError) as error:
        parser.exit(1, f"Could not review copied metadata ({type(error).__name__}). No profile changed.\n")
    print(json.dumps(result, sort_keys=True))
    if any(facts["deleteImportedThread"] or facts["applyRestore"] or facts["sendRestore"]
           for facts in result["providers"].values()):
        parser.exit(2, "Resolve possible thread removals or restores before any switch.\n")


if __name__ == "__main__":
    main()
