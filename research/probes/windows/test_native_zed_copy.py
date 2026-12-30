"""Fixture-only tests for the Zed archive and retention rehearsal."""

from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
import unittest

import native_zed_copy as zed


C = "codex-acp"
A = "claude-acp"
CODEX = "Gorynych: Codex ACP"
CLAUDE = "Gorynych: Claude ACP"


class ZedCopyTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name).resolve()
        self.folder = root / "db"
        self.scratch = root / "scratch"
        self.folder.mkdir()
        self.scratch.mkdir()
        self.path = self.folder / "db.sqlite"
        self.db = sqlite3.connect(self.path)
        self.addCleanup(self.db.close)
        self.db.executescript("""
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE sidebar_threads(agent_id, session_id, remote_connection, archived, folder_paths, main_worktree_paths);
            CREATE TABLE auto_import_known_sessions_by_source(agent_id, remote, session_id, imported, archived);
            CREATE TABLE auto_import_known_sessions(agent_id, session_id, imported, archived);
        """)
        self.add("listed", archived=1)
        self.add("without-folder", archived=1, folder="")
        self.add("missing")
        self.add("mine", imported=0)
        self.add("old", archived=1)
        self.add("missing", server=zed.OMP)
        self.add("missing", remote="remote")
        self.add("missing", server=CLAUDE, archived=1)
        self.add("missing", server="other")
        self.add("gone", thread=False)
        self.db.commit()
        self.lists = {C: {zed.identity(k) for k in ("listed", "without-folder", "gone", "new")},
                      A: {zed.identity("missing")}}
        self.rows = [[C, "listed"], [A, "missing"]]

    def add(self, root, server=CODEX, remote=None, archived=0, imported=1, thread=True, folder="dir"):
        if thread:
            self.db.execute("INSERT INTO sidebar_threads VALUES (?,?,?,?,?,?)",
                            (server, root, remote, archived, folder, folder))
        self.db.execute("INSERT INTO auto_import_known_sessions_by_source VALUES (?,?,?,?,?)",
                        (server, remote or "", root, imported, archived))
        if not remote:
            self.db.execute("INSERT INTO auto_import_known_sessions VALUES (?,?,?,?)",
                            (server, root, imported, archived))

    def test_with_wal_and_unchanged_sources(self):
        start = zed.manifest(self.folder)
        self.assertIn("db.sqlite-wal", start)
        with zed.private_snapshot(self.folder, self.scratch) as db:
            with self.assertRaises(sqlite3.OperationalError):
                db.execute("UPDATE sidebar_threads SET archived=0")
            result = zed.compare_profile(db, self.lists, self.rows)
            provider = result["providers"][C]
            self.assertEqual(provider["wouldRestoreWithoutOverlay"], 1)
            self.assertEqual(provider["same"], 1)
            self.assertEqual(provider["folderless"], 1)
            self.assertEqual(provider["deleteImportedThread"], 1)
            self.assertEqual(provider["preserveMissingThread"], 2)
            self.assertEqual(provider["skippedMissingThread"], 1)
            self.assertEqual(provider["newCandidate"], 1)
            self.assertEqual(result["outside"]["remoteThreads"], 1)
            self.assertEqual(result["outside"]["remoteKnown"], 1)
            self.assertEqual(result["outside"]["ompDeletedIfEmptySuccess"], 1)
            self.assertEqual(result["providers"][A]["same"], 1)
            kept = zed.rehearse_local_cards(db, self.lists, self.rows, [(C, zed.identity("missing"))])
            self.assertEqual(kept["providers"][C]["deleteImportedThread"], 0)
            self.assertEqual(kept["providers"][C]["preserveMissingThread"], 3)
            self.assertEqual(kept["outside"], result["outside"])
            self.assertEqual(zed.compare_profile(db, self.lists, self.rows), result)
        self.assertEqual(start, zed.manifest(self.folder))
        self.assertEqual([], list(self.scratch.iterdir()))

    def test_only_matching_nonempty_worktree_lists_share_archive_changes(self):
        # Zed treats a damaged path pair from an older migration as folderless.
        # Distinct but parallel checkout and main paths are perfectly valid.
        for main in (None, "", "one", "one\ntwo", "one\ntwo\nthree"):
            with self.subTest(main=main):
                self.db.execute("""UPDATE sidebar_threads SET folder_paths=?, main_worktree_paths=?
                                WHERE agent_id=? AND session_id='listed'""", ("a\nb", main, CODEX))
                result = zed.compare_profile(self.db, self.lists, [])
                provider = result["providers"][C]
                expected = int(main == "one\ntwo")
                self.assertEqual(provider["applyRestore"], expected)
                self.assertEqual(provider["wouldRestoreWithoutOverlay"], expected)
                self.assertEqual(provider["folderless"], 2 - expected)

    def test_removal_report_only_names_remaining_local_imports_by_digest(self):
        self.add("second missing card")
        self.add("other missing card", server=CLAUDE)
        self.db.commit()
        first, second, other = map(zed.identity, ["missing", "second missing card", "other missing card"])
        field = "missingImportedSha256"
        self.assertNotIn(field, zed.compare_profile(self.db, self.lists, self.rows))
        expected = {C: sorted([first, second]), A: [other]}
        with zed.private_snapshot(self.folder, self.scratch) as db:
            report = zed.rehearse_local_cards(db, self.lists, self.rows, [], show_missing=True)
            self.assertEqual(report[field], expected)
            partial = zed.rehearse_local_cards(db, self.lists, self.rows, [(C, first)], show_missing=True)
            self.assertEqual(partial[field], {C: [second], A: [other]})
            all_cards = [(C, first), (A, other), (C, second)]
            final = zed.rehearse_local_cards(db, self.lists, self.rows, all_cards, show_missing=True)
            self.assertEqual(final[field], {})
            self.assertEqual(zed.compare_profile(db, self.lists, self.rows, True)[field], expected)
        self.assertEqual(zed.compare_profile(self.db, self.lists, self.rows, True)[field], expected)

    def test_returning_session_matches_retained_card_after_zed_forgets_import(self):
        key = zed.identity("missing")
        threads = {key: (False, True)}
        retained = zed.plan(threads, {key: (False, False)}, set(), set())
        self.assertEqual(retained["forgetKnown"], 1)
        self.assertEqual(retained["preserveMissingThread"], 1)
        # Zed forgets the known-session row after a complete absence. It
        # can still match the surviving sidebar card by its original ID.
        for hidden in (set(), {key}):
            later = zed.plan(threads, {}, {key}, hidden)
            self.assertEqual(later["matched"], 1)
            self.assertEqual(later["newCandidate"] + later["newArchivedCandidate"], 0)
            self.assertEqual(later["applyArchive" if hidden else "same"], 1)

    def test_wrong_local_card_selection(self):
        missing = (C, zed.identity("missing"))
        invalid = [[(A, missing[1])], [("omp", missing[1])], [missing, missing],
                   [(C, "wrong")], [(C, zed.identity("mine"))], [(C, zed.identity("old"))],
                   [(C, zed.identity("listed"))], [(C, zed.identity("gone"))]]
        for choices in invalid:
            with self.subTest(choices=choices), self.assertRaises(ValueError):
                zed.rehearse_local_cards(self.db, self.lists, self.rows, choices)

    def test_missing_local_mirror(self):
        self.db.execute("DELETE FROM auto_import_known_sessions WHERE agent_id=?", (CODEX,))
        self.db.commit()
        with self.assertRaises(ValueError):
            zed.rehearse_local_cards(self.db, self.lists, self.rows, [(C, zed.identity("missing"))])

    def test_duplicate_local_threads_are_not_coalesced_by_id(self):
        self.db.execute("INSERT INTO sidebar_threads VALUES (?, 'missing', NULL, 0, 'dir', 'dir')", (CODEX,))
        with self.assertRaises(ValueError):
            zed.compare_profile(self.db, self.lists, self.rows)

    def test_source_change_never_reports_a_consistent_read(self):
        with self.assertRaises(ValueError):
            with zed.private_snapshot(self.folder, self.scratch):
                self.add("during-check")
                self.db.commit()
        self.assertEqual([], list(self.scratch.iterdir()))

    def test_same_directory_or_rollback_journal(self):
        with self.assertRaises(ValueError), zed.private_snapshot(self.folder, self.folder):
            pass
        (self.folder / "db.sqlite-journal").touch()
        with self.assertRaises(ValueError), zed.private_snapshot(self.folder, self.scratch):
            pass

    def test_closed_copy_without_wal(self):
        self.db.close()
        self.assertNotIn("db.sqlite-wal", zed.manifest(self.folder))
        with zed.private_snapshot(self.folder, self.scratch) as db:
            self.assertEqual(zed.compare_profile(db, self.lists, self.rows)["providers"][C]["matched"], 2)

    def test_reconciliation_both_directions(self):
        for state in (False, True):
            for prior in (False, True, None):
                self.assertEqual(zed.reconcile(state, prior, state), "same")
        self.assertEqual(zed.reconcile(True, None, False), "sendArchive")
        self.assertEqual(zed.reconcile(False, None, True), "applyArchive")
        self.assertEqual(zed.reconcile(True, False, False), "sendArchive")
        self.assertEqual(zed.reconcile(False, True, True), "sendRestore")
        self.assertEqual(zed.reconcile(True, True, False), "applyRestore")
        self.assertEqual(zed.reconcile(False, False, True), "applyArchive")


if __name__ == "__main__":
    unittest.main()
