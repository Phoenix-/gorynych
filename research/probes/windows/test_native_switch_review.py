import io
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
from contextlib import closing, redirect_stderr, redirect_stdout
from unittest.mock import patch

import native_switch_review as inventory


class SwitchReview(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)
        self.db = self.folder / "gorynych.db"
        (self.folder / "sessions.clean").write_bytes(b"1\n")
        with closing(sqlite3.connect(self.db)) as db:
            db.executescript("""
                PRAGMA user_version=5;
                CREATE TABLE storage_schema(id, min_reader_version);
                INSERT INTO storage_schema VALUES (1, 2);
                CREATE TABLE sessions(session_id, agent, deleted, archived, draft, record_json);
                CREATE TABLE mailbox_entries(sender, recipient, delivered, payload_json);
                CREATE TABLE mailbox_assignments(child_id, status, payload_json);
                CREATE TABLE spawn_assignments(child_id, status);
                CREATE TABLE reports(child_id, parent_id, status, producer_ack, payload_json);
                INSERT INTO spawn_assignments VALUES ('two', 'open');
            """)
            self.add_report(db, "reserved", ack=False)
            for root, agent, owner in (("one", "codex-acp", "user"), ("two", "claude-acp", "parent")):
                data = dict(sessionId=root, agent=agent, hold=dict(owner=owner), title="Private title")
                db.execute("INSERT INTO sessions VALUES (?,?,0,?,0,?)",
                           (root, agent, root == "two", json.dumps(data)))
            for who, sent, extra in (("two", True, dict(handoffUncertain=True, started=True)),
                                     ("two", False, dict(started=True)),
                                     ("outside:old", False, {}),
                                     ("one", True, dict(acpSubmission=dict(reservingReport=True)))):
                data = dict(sender="one", recipient=who, delivered=sent, text="Private letter", **extra)
                db.execute("INSERT INTO mailbox_entries VALUES ('one',?,?,?)", (who, sent, json.dumps(data)))
            data = dict(coordinatorNotice=dict(recipient="two", delivered=False),
                        coordinatorPreviousNotice=dict(recipient="one", delivered=False))
            db.execute("INSERT INTO mailbox_assignments VALUES ('one','open',?)", (json.dumps(data),))
            db.commit()

    @staticmethod
    def add_report(db, status, ack=True, peer=False, **fields):
        identity = dict(child="one", parent="two")
        if peer:
            identity["parent"] = "elsewhere"
            identity["peerRoute"] = dict(sender="two", recipient="one")
        row = dict(identity=identity, status=status, producerAck=ack, **fields)
        db.execute("INSERT INTO reports VALUES ('one',?,?,?,?)",
                   (identity["parent"], status, ack, json.dumps(row)))

    def run_cli(self, *roots):
        out = io.StringIO()
        err = io.StringIO()
        args = ["review", str(self.folder)]
        for root in roots:
            args.extend(["--root", root])
        with patch("sys.argv", args), redirect_stdout(out), redirect_stderr(err):
            code = inventory.main()
        return code, out.getvalue(), err.getvalue()

    def test_scopes_and_retained_work(self):
        files = {f.name: f.read_bytes() for f in self.folder.iterdir()}
        stops, total, (two, one) = inventory.review(self.folder, ("two", "one"))
        self.assertIsNone(stops)
        self.assertEqual(1, two["hold by parent"])
        self.assertEqual(1, two["archived, deleted or draft"])
        self.assertEqual(1, one["hold by user"])
        self.assertEqual(2, total["pending inbound"])
        self.assertEqual(1, two["pending inbound already started"])
        self.assertEqual(1, two["uncertain inbound"])
        self.assertEqual(1, one["uncertain outbound"])
        self.assertEqual(1, one["pending for an outside reader"])
        self.assertEqual(1, one["mail retaining a report"])
        self.assertEqual(1, one["reserved reports"])
        self.assertEqual(1, one["reports awaiting producer acknowledgement"])
        self.assertEqual(1, one["open delegated assignments"])
        self.assertEqual(1, two["open spawn assignments"])
        self.assertEqual(2, total["pending coordinator notices"])
        self.assertEqual(files, {f.name: f.read_bytes() for f in self.folder.iterdir()})

    def test_counts_only(self):
        code, result, err = self.run_cli("one")
        self.assertEqual((0, ""), (code, err))
        self.assertIn("No maintenance file", result)
        self.assertNotIn("Private", result)
        self.assertNotIn("outside:old", result)
        self.assertNotIn("codex-acp", result)
        self.assertNotIn(str(self.folder), result)

    def test_adapter_and_global_stops(self):
        for all_stopped in (True, False):
            (self.folder / "maintenance.json").write_text(json.dumps(
                dict(stoppedAll=all_stopped, agents=["codex-acp"])), encoding="utf-8")
            _, _, (one, two) = inventory.review(self.folder, ("one", "two"))
            self.assertEqual(1, one["under an adapter or global stop"])
            self.assertEqual(int(all_stopped), two["under an adapter or global stop"])

    def test_accepted_production_does_not_settle_delivery(self):
        with closing(sqlite3.connect(self.db)) as db:
            for status in ("pending", "claimed", "accepted", "uncertain", "completed", "failed", "retained"):
                self.add_report(db, status)
            self.add_report(db, "retained", peer=True)
            self.add_report(db, "retained", peer=True, peerMailboxAck=True)
            db.commit()
        _, total, (one, two) = inventory.review(self.folder, ("one", "two"))
        for state in ("pending", "claimed", "accepted", "uncertain", "peer mailbox ACK pending"):
            self.assertEqual(1, one["report out, " + state])
            self.assertEqual(1, two["report in, " + state])
            self.assertEqual(0, one["report in, " + state])
        self.assertEqual(5, sum(v for k, v in total.items() if k.startswith("report out, ")))
        self.assertEqual(1, total["reports awaiting producer acknowledgement"])

    def test_note_receipts_need_matching_revision_and_release(self):
        with closing(sqlite3.connect(self.db)) as db:
            for release in (None, "acknowledgedReceiptRevision", "hostExitReleasedRevision",
                            "ledgerAbsentReleasedRevision"):
                for revision in (2, 3):
                    note = dict(route="note", settledReceiptRevision=2, nativeReceipt=dict(revision=revision))
                    if release:
                        note[release] = 2
                    self.add_report(db, "completed", delivery=note)
            db.commit()
        _, total, (one, two) = inventory.review(self.folder, ("one", "two"))
        self.assertEqual(5, one["report out, note receipt pending"])
        self.assertEqual(5, two["report in, note receipt pending"])
        self.assertEqual(5, total["report in, note receipt pending"])

    def test_conflicting_report_index_and_peer_route(self):
        for col, value in (("status", "completed"), ("producer_ack", 1), ("parent_id", "wrong"),
                           ("child_id", "wrong"), ("payload_json", json.dumps(dict(
                               identity=dict(child="one", parent="two", peerRoute=dict(sender="two", recipient="two")),
                               status="reserved", producerAck=False)))):
            with self.subTest(col=col), closing(sqlite3.connect(self.db)) as db:
                original = db.execute("SELECT " + col + " FROM reports").fetchone()[0]
                db.execute("UPDATE reports SET " + col + "=?", (value,))
                db.commit()
                code, out, _ = self.run_cli()
                db.execute("UPDATE reports SET " + col + "=?", (original,))
                db.commit()
                self.assertEqual((2, ""), (code, out))

    def test_absence_does_not_report_zero(self):
        for roots in (("missing",), ("two", "two"), ("",)):
            code, out, _ = self.run_cli(*roots)
            self.assertEqual((2, ""), (code, out))

    def test_dirty_and_unreadable_copies(self):
        for name, content in (("sessions.clean", b"0\n"), ("maintenance.json", b"Private invalid data"),
                              ("gorynych.db-wal", b"wal"), ("gorynych.db-journal", b"log"),
                              ("gorynych.db-shm", b"shm")):
            with self.subTest(name=name), tempfile.TemporaryDirectory() as tmp:
                folder = Path(tmp)
                for f in self.folder.iterdir():
                    (folder / f.name).write_bytes(f.read_bytes())
                (folder / name).write_bytes(content)
                with patch.object(self, "folder", folder):
                    code, out, err = self.run_cli()
                self.assertEqual((2, ""), (code, out))
                self.assertNotIn("Private", err)

    def test_missing_shutdown_marker(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            (folder / self.db.name).write_bytes(self.db.read_bytes())
            with patch.object(self, "folder", folder):
                self.assertEqual((2, ""), self.run_cli()[:2])
            self.assertEqual([self.db.name], [p.name for p in folder.iterdir()])

    def test_broken_reference(self):
        with closing(sqlite3.connect(self.db)) as db:
            db.executescript("""
                PRAGMA foreign_keys=OFF;
                CREATE TABLE targets(id INTEGER PRIMARY KEY);
                CREATE TABLE links(target INTEGER REFERENCES targets(id));
                INSERT INTO links VALUES (42);
            """)
        self.assertEqual((2, ""), self.run_cli()[:2])

    def test_newer_schema_is_not_interpreted(self):
        with closing(sqlite3.connect(self.db)) as db:
            db.execute("PRAGMA user_version=6")
        self.assertEqual((2, ""), self.run_cli()[:2])

    def test_mismatched_delivery_evidence(self):
        with closing(sqlite3.connect(self.db)) as db:
            db.execute("UPDATE mailbox_entries SET delivered=0")
            db.commit()
        self.assertEqual((2, ""), self.run_cli()[:2])

    def test_changed_during_read(self):
        with patch.object(inventory, "snapshot", side_effect=[{}, {"gorynych.db": (2,)}]):
            self.assertEqual((2, ""), self.run_cli()[:2])


if __name__ == "__main__":
    unittest.main()
