"""Offline rehearsal invariants. All input here is synthetic."""

from contextlib import closing
import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import native_archive as seed


C = "codex-acp"
A = "claude-acp"
ID = "00000000-0000-4000-8000-000000000001"
OTHER = "00000000-0000-4000-8000-000000000002"


class NativeArchiveTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name).resolve()
        self.source = self.root / "backup"
        self.catalog = self.root / "catalog"
        self.output = self.root / "fresh"
        self.source.mkdir()
        self.catalog.mkdir()
        self.write_catalog(C, [ID, "plain"])
        self.write_catalog(A, [OTHER])
        (self.source / "sessions.clean").write_bytes(b"1\n")
        self.execute("CREATE TABLE sessions (session_id TEXT, agent TEXT, deleted INTEGER, "
                     "draft INTEGER, archived INTEGER, record_json TEXT)")

    def execute(self, query, values=()):
        with closing(sqlite3.connect(self.source / "gorynych.db")) as db, db:
            db.execute(query, values)

    def write_catalog(self, agent, ids):
        (self.catalog / (agent + ".sha256")).write_text(
            "".join(seed.identity(k) + "\n" for k in ids), encoding="utf-8-sig")

    def row(self, agent=C, root=ID, *, deleted=False, draft=False, archived=True, hold=None, extra=None):
        data = {"sessionId": root, "agent": agent, "archived": archived, "draft": draft, "deleted": deleted,
                "cwd": "private", "secret": "private", "title": "private"}
        if hold:
            data["hold"] = {"owner": hold, "detail": "private"}
        data.update(extra or {})
        self.execute("INSERT INTO sessions VALUES (?,?,?,?,?,?)",
                     (root, agent, deleted, draft, archived, json.dumps(data)))

    def check_rejected(self):
        with self.assertRaises((ValueError, sqlite3.Error, OSError)):
            seed.rehearse(self.source, self.catalog, self.output)
        self.assertFalse(self.output.exists())

    def test_exact_native_keys_even_for_absent_roots(self):
        self.row("codex", hold="parent")
        self.row("claude", OTHER)
        self.row(A, "unlisted")
        self.row(C, "plain", archived=False, hold="user")
        self.row("omp", "outside", hold="parent")
        self.row(C, "gone", deleted=True)
        self.row(C, "draft", draft=True)
        before = seed.snapshot(self.source)
        a = seed.rehearse(self.source, self.catalog)
        self.assertFalse(self.output.exists())
        self.assertEqual(a, seed.rehearse(self.source, self.catalog, self.output))
        self.assertEqual(a, seed.rehearse(self.source, self.catalog, self.output, True))
        self.assertEqual(before, seed.snapshot(self.source))
        self.assertEqual([a["archive"], a["held"]], [3, 2])
        self.assertEqual(a["providers"][C]["visible"], 1)
        self.assertEqual(a["providers"][C]["parentHolds"], 1)
        self.assertEqual(a["providers"][A]["visible"], 0)
        self.assertEqual(a["providers"][A]["absent"], 1)
        self.assertEqual(a["excluded"], dict(deletedOrDraft=2, otherProvider=1, heldOutsideScope=1))
        self.assertNotIn(ID, json.dumps(a))
        self.assertEqual({p.relative_to(self.output) for p in self.output.rglob("*") if p.is_file()},
                         {seed.ARCHIVE, seed.HOLDS, seed.SUMMARY})
        for name, rows in ((seed.ARCHIVE, [[A, OTHER], [A, "unlisted"], [C, ID]]),
                           (seed.HOLDS, [[C, ID, "parent"], [C, "plain"]])):
            actual = (self.output / name).read_text(encoding="utf-8")
            self.assertEqual(json.loads(actual), {"version": 1, "roots": rows})
            self.assertNotIn("private", actual)

    def test_equal_counts_do_not_allow_substituted_catalog_ids(self):
        self.row()
        seed.rehearse(self.source, self.catalog, self.output)
        self.write_catalog(C, ["plain", ID])
        seed.rehearse(self.source, self.catalog, self.output, True)
        self.write_catalog(C, ["different", ID])
        with self.assertRaises(ValueError):
            seed.rehearse(self.source, self.catalog, self.output, True)

    def test_existing_destination_or_source_descendant_never_used(self):
        self.output.mkdir()
        for name in (self.source / "seed", self.catalog / "seed", self.root / ".." / "seed",
                     Path("relative"), self.output):
            with self.subTest(name=name), self.assertRaises((ValueError, OSError)):
                seed.rehearse(self.source, self.catalog, name)
        self.assertFalse(any(self.output.iterdir()))

    def test_verify_detects_replaced_seed_without_repair(self):
        self.row()
        seed.rehearse(self.source, self.catalog, self.output)
        bad = self.output / seed.HOLDS
        bad.write_bytes(b"{}")
        with self.assertRaises(ValueError):
            seed.rehearse(self.source, self.catalog, self.output, True)
        self.assertEqual(bad.read_bytes(), b"{}")

    def test_missing_clean_record_and_sidecars(self):
        for suffix in ("-wal", "-shm", "-journal"):
            path = self.source / ("gorynych.db" + suffix)
            path.touch()
            self.check_rejected()
            path.unlink()
        (self.source / "sessions.clean").write_bytes(b"1")
        self.check_rejected()

    def test_invalid_or_duplicate_catalog(self):
        self.write_catalog(A, [ID])
        self.check_rejected()
        self.write_catalog(A, [OTHER, OTHER])
        self.check_rejected()
        (self.catalog / (A + ".sha256")).write_text("wrong", encoding="utf-8")
        self.check_rejected()

    def test_wrong_provider(self):
        self.row(A, ID)
        self.check_rejected()

    def test_legacy_requires_canonical_id(self):
        self.row("codex", "plain")
        self.check_rejected()

    def test_colliding_keys_do_not_coalesce(self):
        self.row("codex")
        self.row(C)
        self.check_rejected()

    def test_stop_with_unknown_owner(self):
        self.row(hold="unknown")
        self.check_rejected()

    def test_inconsistent_index_or_bad_key(self):
        for extra in (dict(archived=False), dict(agent="codex"), dict(deleted=True),
                      dict(sessionId=OTHER), dict(draft=True), dict(archived=1)):
            self.row(extra=extra)
            self.check_rejected()
            self.execute("DELETE FROM sessions")
        for root in ("", " pad", "a\x7fx", "z" * 513, "\U0001F404" * 257):
            self.row(root=root)
            self.check_rejected()
            self.execute("DELETE FROM sessions")

    def test_duplicate_json_keys(self):
        self.row()
        self.execute("""UPDATE sessions SET record_json = '{"agent":"codex-acp",' || substr(record_json, 2)""")
        self.check_rejected()

    def test_source_or_catalog_changed_during_read(self):
        with patch.object(seed, "digest", side_effect=["old", "new"]):
            self.check_rejected()
        with patch.object(seed, "read_catalog", side_effect=[{C: set(), A: set()}, {C: {ID}, A: set()}]):
            self.check_rejected()


if __name__ == "__main__":
    unittest.main()
