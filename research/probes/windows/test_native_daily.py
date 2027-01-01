"""Fixture-only tests of the manual switch. Never touch an installed directory or service."""

from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import tempfile
import unittest

from native_archive import ARCHIVE, identity
from native_cutover_store import write_json
from native_daily_catalog import inventory, require_no_work
from native_daily_layout import Layout, ORDER
from native_daily_stage import copy_files, folder_index, settings, LOCAL
from native_daily_trial import validate_view, verify_letter, verify_native_input
from native_daily_zed import prepare_channel
from native_zed_copy import SERVERS


class WithFiles(unittest.TestCase):
    def setUp(self):
        homes = tempfile.TemporaryDirectory()
        self.addCleanup(homes.cleanup)
        self.root = Path(homes.name).resolve()

    def folder(self, name):
        path = self.root / name
        path.mkdir(mode=0o700, parents=True)
        return path


class ExchangeTests(WithFiles):
    def setUp(self):
        super().setUp()
        self.files = Layout({k: self.folder(k) for k in ORDER}, self.folder("next"), self.folder("old"))
        for key in ORDER:
            (self.root / key / "test").write_text("old " + key)
            (self.folder("next/" + key) / "test").write_text("new " + key)
        self.start = self.files.plan()
        self.finish = len(self.files.operations())

    def check_guard(self):
        program = self.files.live["program"]
        if not program.exists():
            return
        expected = (program / "test").read_text().split()[0]
        for key in ORDER:
            self.assertEqual(expected + " " + key, (self.files.live[key] / "test").read_text())

    def test_return_from_every_possible_interruption(self):
        for step in range(self.finish + 1):
            with self.subTest(step=step):
                self.files.change(self.start, step, self.check_guard)
                self.check_guard()
                self.assertEqual(step, self.files.position(self.start))
                self.files.change(self.start, 0, self.check_guard)
                self.assertEqual(self.start, self.files.plan())
                self.check_guard()

    def test_fault_before_or_after_any_move_restores_same_folders(self):
        for step in range(self.finish):
            for after in (False, True):
                with self.subTest(step=step, after=after):
                    i = 0

                    def fail(src, dst):
                        nonlocal i
                        if i != step or after:
                            os.rename(src, dst)
                        if i == step:
                            raise PermissionError("locked")
                        i += 1

                    with self.assertRaises(PermissionError):
                        self.files.activate(self.start, self.check_guard, move=fail)
                    self.assertEqual(self.start, self.files.plan())
                    self.check_guard()

    def test_return_preserves_later_editor_changes_even_after_interruption(self):
        self.files.activate(self.start, self.check_guard)
        (self.files.live["channel"] / "draft").write_text("new draft")
        for step in (3, 2, 1, 0):
            self.files.change(self.start, step, lambda: None, keep_channel=True)
            self.assertEqual(step, self.files.position(self.start, keep_channel=True))
            self.assertEqual("new draft", (self.files.live["channel"] / "draft").read_text())
            self.assertEqual("old channel", (self.files.saved / "channel/test").read_text())
        self.assertEqual("old program", (self.files.live["program"] / "test").read_text())
        self.assertEqual("old data", (self.files.live["data"] / "test").read_text())

    def test_guard_detects_replaced_source_and_occupied_destination(self):
        self.files.live["program"].rename(self.root / "elsewhere")
        self.folder("program")
        with self.assertRaises(ValueError):
            self.files.activate(self.start, lambda: None)
        self.assertTrue((self.root / "elsewhere/test").exists())
        self.folder("old/program")
        with self.assertRaises(ValueError):
            self.files.plan()

    def test_no_backup_overlay_or_nested_transfer(self):
        live = dict(self.files.live, data=self.files.live["program"] / "data")
        with self.assertRaises(ValueError):
            Layout(live, self.files.incoming, self.files.saved).plan()
        src, dst = self.files.live["program"], self.files.live["data"]
        with self.assertRaises(FileExistsError):
            copy_files(src, dst, folder_index(src))
        with self.assertRaises(ValueError):
            copy_files(src, dst, {"../test": "unknown"})
        self.check_guard()

    def test_config_preserves_provider_names(self):
        config = settings(self.root)
        self.assertEqual(["claude-acp", "codex-acp"], config["agents"])
        self.assertNotIn("noPeers", config)
        self.assertNotIn("nativePeerRoots", config)
        self.assertTrue(config["nativeSessions"] and config["acpV2"] and config["upstreamAcpV2"])
        self.assertTrue(Path(config["claudeAcpExecutable"]).is_relative_to(self.root / LOCAL))
        self.assertTrue(settings(self.root, peers=False)["noPeers"])
        with self.assertRaises(ValueError):
            settings(self.root, allowed=[])


class ListTests(unittest.TestCase):
    def pages(self, mode="normal"):
        cursors = [None, "", "last"]
        calls = []

        def send(method, query):
            agent = "codex-acp"
            if method == "initialize":
                return {"protocolVersion": 2, "capabilities": {"_meta": {
                    "gorynych/archive": True, "gorynych/sessionsChanged": True}},
                    "_meta": {"steering": {"supported": True}}}
            self.assertEqual("session/list", method)
            self.assertTrue(query["_meta"]["gorynych/includeArchived"])
            self.assertEqual(cursors[len(calls)], query.get("cursor"))
            calls.append(method)
            if len(calls) == 1:
                return {"sessions": [], "nextCursor": ""}
            second = len(calls) == 2
            key = "a" if second or mode == "repeat" else "b"
            meta = {"gorynych/agent": "claude-acp" if mode == "agent" else agent,
                    "gorynych/archived": second and mode != "archive"}
            if mode == "missing":
                del meta["gorynych/archived"]
            result = {"sessions": [{"sessionId": key, "cwd": str(Path.cwd()), "_meta": meta}]}
            if second:
                result["nextCursor"] = "" if mode == "cycle" else "last"
            elif mode == "failure":
                raise ValueError("adapter error")
            return result
        return inventory(send, "codex-acp", {("codex-acp", "a")})

    def test_empty_cursor_final_page_and_flags(self):
        ids, counts = self.pages()
        self.assertEqual({identity("a"), identity("b")}, ids)
        self.assertEqual(dict(count=2, pages=3, archived=1, visible=1), counts)

    def test_no_partial_success(self):
        for mode in ("repeat", "cycle", "agent", "archive", "missing", "failure"):
            with self.subTest(mode=mode), self.assertRaises(ValueError):
                self.pages(mode)

    def test_status_is_not_authority_to_cancel(self):
        facts = dict(agents=[], clients=1, pendingRequests=0, maintenance=dict(stopInProgress=False, stoppingAgents=[]),
                     sessionDetails=[], _meta={"gorynych/nativeSessions": dict(
                         peers="on", archive=True, openings=0, pending=0, uncertain=0, inFlight=0, held=1, rejected=0)})
        status = require_no_work(facts)
        self.assertEqual(1, status["held"])
        status["pending"] = 1
        with self.assertRaises(ValueError):
            require_no_work(facts)
        facts["clients"] = 2
        status["pending"] = 0
        with self.assertRaises(ValueError):
            require_no_work(facts)


class LetterTests(WithFiles):
    def setUp(self):
        super().setUp()
        self.proof = dict(letter="b" * 32, reply="a" * 32, delivered=1, recipient="second")
        self.header = "[Message · from session_id first · message_id " + self.proof["letter"]
        self.body = self.header + " · reply_to " + self.proof["reply"] + "]\nbody\n\nfooter"
        self.proof["envelope"] = hashlib.sha256(self.body.encode()).hexdigest()
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.executescript("""CREATE TABLE mailbox_assignments(id);
            CREATE TABLE mailbox_entries(sequence,message_id,sender,recipient,delivered,payload_json);""")
        a, b = [json.dumps(["machine", "codex-acp", root]) for root in ("first", "second")]
        for seq, src, dst in ((1, b, a), (2, a, b)):
            payload = dict(sequence=seq, sender=src, recipient=dst, delivery="steer", started=True, text="body",
                           delivered=seq == 1, id=self.proof["reply" if seq == 1 else "letter"],
                           acpSubmission=dict(agent="codex-acp", key=str(seq)))
            if seq == 1:
                payload["acpSubmission"]["messageId"] = "received"
            else:
                payload["replyTo"] = self.proof["reply"]
            self.db.execute("INSERT INTO mailbox_entries VALUES(?,?,?,?,?,?)",
                            (seq, payload["id"], src, dst, seq == 1, json.dumps(payload)))
        self.db.commit()
        self.trace = self.root / "example.jsonl"
        self.user = {"type": "response_item", "payload": {
            "type": "message", "id": "confirmed-native-id", "role": "user",
            "content": [{"type": "input_text", "text": self.body}]}}

    def letter(self):
        return verify_letter(self.db, "machine", ["first", "second"], self.proof)

    def verify(self, *rows):
        first = {"type": "session_meta", "payload": {"id": "second"}}
        self.trace.write_bytes(b"".join(json.dumps(row).encode() + b"\n" for row in (first, *rows)))
        verify_native_input(self.trace, self.proof, *self.letter())

    def test_exact_native_receipt_without_db_write(self):
        before = self.db.total_changes
        self.verify({"type": "tool", "payload": {"text": self.body}}, self.user)
        self.assertEqual(before, self.db.total_changes)
        self.assertEqual([(1,), (0,)], self.db.execute("SELECT delivered FROM mailbox_entries ORDER BY sequence").fetchall())

    def test_exclude_duplicate_echo_wrong_role_wrong_link_or_partial_match(self):
        for rows in ([], [self.user] * 2, [dict(self.user, payload=dict(self.user["payload"], role="assistant"))],
                     [dict(self.user, payload=dict(self.user["payload"], id=None))],
                     [dict(self.user, payload=dict(self.user["payload"], content=[
                         {"type": "input_text", "text": self.body + "extra"}]))]):
            with self.assertRaises(ValueError):
                self.verify(*rows)
        self.proof["reply"] = "c" * 32
        with self.assertRaises(ValueError):
            self.letter()

    def test_additional_pending_work_blocks_retirement(self):
        self.db.execute("INSERT INTO mailbox_assignments VALUES ('task')")
        with self.assertRaises(ValueError):
            self.letter()

    def test_ledger_requires_every_accepted_or_declined_write(self):
        item = dict(service=[1, 120], inFlight=0, sent=2, accepted=1, declined=1, uncertain=0)
        validate_view(item, [1, 120])
        for key in ("service", "inFlight", "sent", "accepted", "declined", "uncertain"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                validate_view(dict(item, **{key: 5}), [1, 120])


class ChannelTests(WithFiles):
    def setUp(self):
        super().setUp()
        self.source = self.folder("source")
        self.scratch = self.folder("scratch")
        self.catalog = self.folder("catalog")
        self.seed = self.folder("flags")
        (self.seed / ARCHIVE.parent).mkdir()
        write_json(self.seed / ARCHIVE, {"version": 1, "roots": []})
        (self.catalog / "codex-acp.sha256").write_text(identity("primary") + "\n")
        (self.catalog / "claude-acp.sha256").write_text("")
        path = self.source / "db.sqlite"
        self.db = sqlite3.connect(path)
        self.addCleanup(self.db.close)
        self.db.executescript("""
            PRAGMA journal_mode=wal;
            CREATE TABLE sidebar_threads(agent_id,session_id,remote_connection,archived,folder_paths,title_override,main_worktree_paths);
            CREATE TABLE auto_import_known_sessions(agent_id,session_id,imported,archived);
            CREATE TABLE auto_import_known_sessions_by_source(agent_id,remote,session_id,imported,archived);
            CREATE TABLE unrelated_data(x);
        """)
        (self.source / "extra.bak").write_bytes(b"previous")
        self.name = next(k for k, v in SERVERS.items() if v == "codex-acp")
        for key in ("primary", "missing"):
            self.db.execute("INSERT INTO sidebar_threads VALUES(?,?,null,0,'cwd','my title','main')", (self.name, key))
            self.db.execute("INSERT INTO auto_import_known_sessions VALUES(?,?,1,0)", (self.name, key))
            self.db.execute("INSERT INTO auto_import_known_sessions_by_source VALUES(?,'',?,1,0)", (self.name, key))
        self.db.execute("INSERT INTO sidebar_threads VALUES(?,'missing','ssh',0,'cwd','remote','main')", (self.name,))
        self.db.execute("INSERT INTO auto_import_known_sessions_by_source VALUES(?,'ssh','missing',1,0)", (self.name,))
        self.db.execute("INSERT INTO unrelated_data VALUES('preserve')")
        self.db.commit()

    def stage(self, retain=True):
        return prepare_channel(self.source, self.root / "staged", self.scratch, catalog=self.catalog, seed=self.seed,
                               keep=[("codex-acp", identity("missing"))] if retain else [], roots=["primary"])

    def test_retains_exact_local_card_on_copy_preserving_wal_and_remote(self):
        before = folder_index(self.source)
        record = self.stage()
        self.assertEqual(1, record["cards"])
        self.assertEqual(before, folder_index(self.source))
        self.assertEqual(before["extra.bak"], record["candidate"]["extra.bak"])
        self.assertNotIn("db.sqlite-wal", record["candidate"])
        db = self.root / "staged/db.sqlite"
        with closing(sqlite3.connect(db.as_uri() + "?mode=ro&immutable=1", uri=True)) as copy:
            self.assertEqual([("preserve",)], copy.execute("SELECT * FROM unrelated_data").fetchall())
            self.assertEqual(self.db.execute("SELECT * FROM sidebar_threads").fetchall(),
                             copy.execute("SELECT * FROM sidebar_threads").fetchall())
            self.assertEqual([("", "primary", 1), ("", "missing", 0), ("ssh", "missing", 1)],
                             copy.execute("SELECT remote,session_id,imported FROM auto_import_known_sessions_by_source").fetchall())
            self.assertEqual([("primary", 1), ("missing", 0)],
                             copy.execute("SELECT session_id,imported FROM auto_import_known_sessions").fetchall())

    def test_missing_approval_for_a_local_card(self):
        with self.assertRaises(ValueError):
            self.stage(False)

    def test_sender_tab_omitted_from_adapter_list(self):
        (self.catalog / "codex-acp.sha256").write_text("")
        with self.assertRaises(ValueError):
            self.stage()

    def test_conflicting_mirrors(self):
        self.db.execute("UPDATE auto_import_known_sessions SET imported=0 WHERE session_id='missing'")
        self.db.commit()
        with self.assertRaises(ValueError):
            self.stage()

    def test_foreign_trigger_cannot_run(self):
        self.db.executescript("""CREATE TRIGGER trap AFTER UPDATE ON auto_import_known_sessions BEGIN
            DELETE FROM sidebar_threads;
        END;""")
        with self.assertRaises(ValueError):
            self.stage()
        self.assertEqual(3, self.db.execute("SELECT count(*) FROM sidebar_threads").fetchone()[0])


if __name__ == "__main__":
    unittest.main()
