from contextlib import closing
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
import uuid

from native_cutover import editor_settings, original_clear
from native_cutover_bridge import Openings
from native_cutover_process import Pair, Endpoint, check_status, quiet, quiet_pair, native_args
from native_cutover_store import (DB, eligible, online_image, preview, separate, tree, verify_image,
                                  verify_return_source, verify_tree)
from native_switch_review import snapshot


class SafetyTests(unittest.TestCase):
    def setUp(self):
        target = tempfile.TemporaryDirectory()
        self.addCleanup(target.cleanup)
        self.directory = Path(target.name).resolve()
        self.first = self.directory / "first"
        self.second = self.directory / "second"
        self.first.mkdir()
        self.second.mkdir()
        self.pair = Pair(str(uuid.uuid4()), self.first, str(uuid.uuid4()), self.second)
        self.openings = Openings(self.pair)
        self.endpoint = Endpoint(self.directory / "Gorynych.Service.exe", "gyn207-" + uuid.uuid4().hex,
                                 self.directory / "pilot")

    def test_online_image_includes_committed_wal_and_excludes_unfinished_transaction(self):
        source = self.first / DB
        with closing(sqlite3.connect(source)) as db:
            self.assertEqual(db.execute("PRAGMA journal_mode=WAL").fetchone(), ("wal",))
            db.execute("CREATE TABLE sample(i)")
            db.execute("INSERT INTO sample VALUES(42)")
            db.commit()
            db.execute("INSERT INTO sample VALUES(43)")
            image = self.second / DB
            before = online_image(source, image)
            with closing(sqlite3.connect(image.as_uri() + "?mode=ro&immutable=1", uri=True)) as copy:
                self.assertEqual(copy.execute("SELECT i FROM sample").fetchall(), [(42,)])
            self.assertEqual(db.execute("SELECT count(*) FROM sample").fetchone()[0], 2)
            self.assertEqual(verify_image(image), before)
            with self.assertRaises(FileExistsError):
                online_image(source, image)
        with self.assertRaises(ValueError):
            snapshot(self.second)

    def test_copy_covers_empty_directories_but_preview_cannot_claim_clean_stop(self):
        (self.first / "empty").mkdir()
        (self.first / "sessions.clean").write_bytes(b"1\n")
        (self.first / "journal").write_bytes(b"one")
        with closing(sqlite3.connect(self.first / DB)) as db:
            db.execute("CREATE TABLE t(s)")
        folder = self.second / "copy"
        report = preview(self.first, folder)
        self.assertEqual(tree(folder), ([DB, "journal"], ["empty"]))
        self.assertEqual(report["unreadable"], [])
        with self.assertRaises(ValueError):
            verify_tree(folder, report)
        with self.assertRaises(ValueError):
            separate(self.first, self.first / "nested")
        with self.assertRaises(ValueError):
            separate(self.first, self.first)

    def test_changes_to_bytes_and_membership_are_detected(self):
        (self.first / "metadata").write_text("a")
        import hashlib
        manifest = {"scope": "closed copy", "directories": [],
                    "files": {"metadata": {"sha256": hashlib.sha256(b"a").hexdigest(), "bytes": 1}}}
        verify_tree(self.first, manifest)
        (self.first / "metadata").write_text("b")
        with self.assertRaisesRegex(ValueError, "content"):
            verify_tree(self.first, manifest)
        (self.first / "metadata").write_text("a")
        (self.first / "extra").mkdir()
        with self.assertRaisesRegex(ValueError, "membership"):
            verify_tree(self.first, manifest)

    def outside_case(self):
        import hashlib
        from datetime import datetime

        logs = self.directory / "logs"
        logs.mkdir()
        original = b"before\r\n"
        path = logs / "outside-20261230.log"
        path.write_bytes(original)
        check = {"scope": "closed copy", "directories": ["first", "logs", "second"],
                 "files": {"logs/" + path.name: {"sha256": hashlib.sha256(original).hexdigest(),
                                                  "bytes": len(original)}}}
        details = dict(pipe="existing-service", workspaces=list(self.pair.roots.values()), host=531,
                       started=datetime(2026, 12, 30, 23, 0).astimezone().isoformat(),
                       stopped=datetime(2026, 12, 31, 0, 10).astimezone().isoformat())
        opening = (f"2026-12-30 23:59:59.000 INF pid 843, pipe existing-service, folder {self.pair.cwd1}: "
                   "inside Gorynych, no tools (Gorynych.Service.exe 531 is an ancestor; ancestors: "
                   "codex.exe 611 < node.exe 598 < Gorynych.Service.exe 531)\r\n").encode()
        close = b"2026-12-31 00:01:00.003 INF pid 843: the host closed stdin\r\n"
        return path, original, check, details, opening, close

    def test_outside_crosses_midnight_without_changing_the_frozen_manifest(self):
        path, original, check, details, opening, close = self.outside_case()
        snapshot = json.dumps(check)
        path.write_bytes(original + opening)
        path.with_name("outside-20261231.log").write_bytes(close)
        verified = verify_return_source(self.directory, check, **details)
        self.assertEqual(verified["records"], 2)
        self.assertEqual(len(verified["files"]), 2)
        self.assertEqual(json.dumps(check), snapshot)
        with self.assertRaises(ValueError):
            verify_tree(self.directory, check)

    def test_outside_records_must_match_the_pilot(self):
        path, original, check, details, opening, close = self.outside_case()
        self.assertEqual(verify_return_source(self.directory, check, **details)["records"], 0)
        for label, change in (
                ("prefix", original.upper() + opening),
                ("same size", original.upper()),
                ("truncated", original[:2]),
                ("partial", original + opening[:-1]),
                ("wrong host", original + opening.replace(b" 531", b" 529")),
                ("changed chain", original + opening.replace(b"node.exe", b"other.exe")),
                ("outside", original + opening.replace(b"inside Gorynych, no tools", b"outside Gorynych")),
                ("different pipe", original + opening.replace(b"existing-service", b"elsewhere")),
                ("other folder", original + opening.replace(str(self.first).encode(), b"unknown")),
                ("wrong day", original + opening.replace(b"12-30", b"12-31")),
                ("too early", original + opening.replace(b"23:59:", b"22:59:")),
                ("warning", original + opening.replace(b"INF", b"WRN")),
                ("extra bytes", original + opening + b"comment\r\n"),
                ("duplicate", original + opening * 2)):
            with self.subTest(label=label), self.assertRaises(ValueError):
                path.write_bytes(change)
                verify_return_source(self.directory, check, **details)
        path.write_bytes(original + opening)
        with self.assertRaises(ValueError):
            verify_return_source(self.directory, check, **dict(details, host=None))
        next_day = path.with_name("outside-20261231.log")
        for changed in (close.replace(b"843", b"844"), close * 2, close.replace(b"00:01:", b"01:01:")):
            next_day.write_bytes(changed)
            with self.assertRaises(ValueError):
                verify_return_source(self.directory, check, **details)

    def test_valid_diagnostics_cannot_mask_other_changes(self):
        path, original, check, details, opening, _ = self.outside_case()
        db = self.directory / DB
        db.write_bytes(original)
        check["files"][DB] = dict(check["files"]["logs/" + path.name])
        path.write_bytes(original + opening)
        self.assertEqual(verify_return_source(self.directory, check, **details)["records"], 1)
        db.write_bytes(original.upper())
        with self.assertRaisesRegex(ValueError, "content"):
            verify_return_source(self.directory, check, **details)
        db.write_bytes(original)
        path.with_name("unrelated.log").write_bytes(opening)
        with self.assertRaisesRegex(ValueError, "membership"):
            verify_return_source(self.directory, check, **details)

    def test_symlinks_are_not_copied(self):
        try:
            (self.first / "link").symlink_to(self.second, target_is_directory=True)
        except OSError:
            self.skipTest("requires permission to create a test symlink")
        with self.assertRaises(ValueError):
            tree(self.first)

    def test_admission_checks_every_hold_direction_and_notice(self):
        for key in ("hold by parent", "hold by user", "pending inbound", "pending outbound", "uncertain inbound",
                    "uncertain outbound", "report in, retained", "pending coordinator notices",
                    "mail retaining a report", "archived, deleted or draft", "unknown future obligation"):
            for guard in (True, False):
                stops = (True, {"codex-acp"}) if guard else None
                with self.subTest(key=key, guard=guard), self.assertRaisesRegex(ValueError, "obligation"):
                    eligible(self.directory / DB, self.pair.roots,
                             (stops, {}, [{"sessions": 1}, {"sessions": 1, key: 1}]), guarded=guard)

    def test_unsettled_outbound_assignment_blocks_even_at_parent(self):
        image = self.directory / DB
        with closing(sqlite3.connect(image)) as db:
            db.executescript("""
                CREATE TABLE sessions(session_id, agent, record_json);
                CREATE TABLE spawn_assignments(parent_id, child_id, delivery);
                CREATE TABLE mailbox_assignments(parent_id, child_id, delivery);
                CREATE TABLE machine_outbounds(payload_json);
            """)
            for root, cwd in self.pair.roots.items():
                db.execute("INSERT INTO sessions VALUES (?,?,?)", (root, "codex-acp", json.dumps(dict(cwd=str(cwd)))))
            db.execute("INSERT INTO mailbox_assignments VALUES (?,?,?)", (self.pair.first, "other", "uncertain"))
            db.commit()
        inv = (None, {}, [{"sessions": 1}, {"sessions": 1}])
        with self.assertRaisesRegex(ValueError, "assignment"):
            eligible(image, self.pair.roots, inv, guarded=False)

    def test_coordinator_receives_no_grant_until_verified(self):
        pins = ["A" * 64, "B" * 64]
        serve = native_args(self.endpoint, self.pair, self.first, pins)
        self.assertEqual(serve.count("--native-test-peer-pin"), 2)
        bridge = native_args(self.endpoint, self.pair, self.first)
        self.assertNotIn("--native-test-peer-pin", bridge)
        settings = json.dumps(editor_settings(self.first / "bridge.py", self.directory))
        for value in [*pins, *self.pair.roots, self.endpoint.pipe]:
            self.assertNotIn(value, settings)
        for faulty in ([pins[0]] * 2, ["a" * 64, pins[1]], [], ["x", "y"]):
            with self.assertRaises(ValueError):
                native_args(self.endpoint, self.pair, self.first, faulty)

    def test_coordinator_requires_idle_last_and_no_ambiguous_deliveries(self):
        valid = dict(ok=True, state="bound", pending=0, inFlight=0, uncertain=0, attached=2, delivered=0,
                     roots=[dict(id=k, activity="idle", background=0, connected=True) for k in self.pair.roots])
        quiet_pair(check_status(valid, self.pair))
        for name in ("pending", "uncertain", "inFlight"):
            with self.assertRaises(ValueError):
                quiet_pair(dict(valid, **{name: 1}))
        for invalid in (dict(background=None), dict(background=1), dict(activity="unknown"),
                        dict(activity="requires_action"), dict(connected=False)):
            with self.assertRaises(ValueError):
                quiet_pair(dict(valid, roots=[valid["roots"][0], dict(valid["roots"][1], **invalid)]))
        with self.assertRaises(ValueError):
            check_status(dict(valid, roots=list(reversed(valid["roots"]))), self.pair)

    def test_internal_ahp_is_not_a_live_editor(self):
        state = dict(maintenance=dict(stopInProgress=False, stoppingAgents=[], stoppedAll=False, stoppedAgents=[]),
                     clients=2, pendingRequests=0, sessionDetails=[], agents=[], ahp=dict(clients=0, open=0))
        original_clear(state)
        quiet(state)
        for change in (dict(ahp=None), dict(ahp=dict(clients=1, open=0)), dict(ahp=dict(clients=0, open=1)),
                       dict(clients=3), dict(pendingRequests=1)):
            with self.assertRaises(ValueError):
                quiet(dict(state, **change))
        for stop in (dict(stoppedAll=True), dict(stoppedAgents=["codex-acp"])):
            with self.assertRaises(ValueError):
                original_clear(dict(state, maintenance=dict(state["maintenance"], **stop)))

    def request(self, method="session/resume", *, key=1, enabled=False, **fields):
        args = {"sessionId": self.pair.first, "cwd": str(self.pair.cwd1), "replayFrom": {"type": "start"}}
        args.update(fields)
        return self.openings.request(dict(id=key, method=method, params=args), enabled)

    def update(self, item, root=None, **extra):
        return self.openings.incoming(dict(method="session/update",
            params=dict(sessionId=root or self.pair.first, update=dict(sessionUpdate=item, **extra))))

    def test_cannot_infer_opening_from_another_root_or_a_late_marker(self):
        self.assertTrue(self.request())
        self.update("replay_complete", root=self.pair.second)
        self.openings.incoming(dict(id=1, result=dict(sessionId=self.pair.first)))
        self.update("replay_complete")
        self.assertFalse(self.request("session/prompt", enabled=True))
        self.assertEqual(self.openings.open, {})

    def test_wrong_workspace_and_replaced_tools_blocked(self):
        for invalid in (dict(cwd=str(self.second)), dict(sessionId="other"), dict(replayFrom=None),
                        dict(mcpServers=[dict(name="outside")])):
            self.assertFalse(self.request(**invalid))
        self.assertFalse(self.request("session/new", enabled=True))
        self.assertFalse(self.request("session/cancel"))

    def test_only_the_delimited_opening_allows_user_input(self):
        self.assertTrue(self.request())
        self.update("replay_complete")
        self.update("state_update", state="idle", background=[])
        self.assertFalse(self.request("session/prompt", enabled=True))
        self.openings.incoming(dict(id=1, result=dict(sessionId=self.pair.first)))
        self.assertFalse(self.request("session/prompt"))
        self.assertFalse(self.request("session/prompt", enabled=True, idempotencyKey="old"))
        self.assertTrue(self.request("session/prompt", key=2, enabled=True))
        self.assertTrue(self.request("_session/steering", key=3, enabled=True))
        self.openings.incoming(dict(id=3, result=dict(outcome="promptRequired")))
        self.openings.incoming(dict(id=2, result=dict(messageId="message")))
        self.assertTrue(self.request("_session/steering", key=4, enabled=True))
        self.openings.incoming(dict(id=4, result=dict(outcome="injected")))
        self.assertTrue(self.request("session/prompt", key=5, enabled=True))
        self.openings.incoming(dict(id=5, error=dict(code=-32603)))
        view = self.openings.view()
        self.assertEqual((view["sent"], view["accepted"], view["declined"], view["uncertain"]), (4, 2, 1, 1))
        self.assertTrue(self.request("session/close", enabled=True))
        self.assertFalse(self.request("session/prompt", enabled=True))
