"""Synthetic fixtures only. No real desktop, logon task or user service is consulted."""

import json
from pathlib import Path
import sqlite3
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch, Mock

from native_archive import ARCHIVE, HOLDS
from native_cutover_process import QUIET
from native_cutover_store import digest, read_json, write_json
from native_daily_stage import folder_hash, folder_index, settings
import native_daily_operator as operator
import native_daily_prepare as prepare
import native_daily_trial as pilot
import test_native_archive as archive


def counters():
    return dict(agents=[], clients=1, pendingRequests=0, maintenance=dict(stopInProgress=False, stoppingAgents=[]),
                sessionDetails=[], build="reviewed", _meta={"gorynych/nativeSessions": dict(
                    peers="on", archive=True, openings=0, pending=0, uncertain=0, inFlight=0, held=1, rejected=0)})


class Preparation(unittest.TestCase):
    def setUp(self):
        fixture = self.fixture = archive.NativeArchiveTests()
        fixture.setUp()
        self.addCleanup(fixture.doCleanups)
        fixture.row(hold="parent")
        self.base = fixture.root
        self.staged = self.base / "copy"
        self.data = self.base / "data"
        self.staged.mkdir()
        self.data.mkdir()
        self.report = dict(build="reviewed", held=1, providers={
            archive.C: dict(pages=2, count=2, archived=1, visible=1),
            archive.A: dict(pages=1, count=1, archived=0, visible=1)})

    def transfer(self):
        write_json(self.fixture.catalog / "catalog.json", self.report)
        return prepare.transfer_reference(self.fixture.catalog, self.staged, self.fixture.source,
                                          self.fixture.output, self.data, self.base / "install")

    def test_exact_bootstrap_inputs_no_old_database_or_test_mail(self):
        (self.fixture.catalog / "data").mkdir()
        (self.fixture.catalog / "data" / "gorynych.db").write_bytes(b"test mail")
        (self.fixture.catalog / "ignored").write_bytes(b"ignore")
        before = folder_index(self.fixture.source)
        self.assertEqual(self.report, self.transfer())
        self.assertEqual(before, folder_index(self.fixture.source))
        self.assertEqual({"settings.json", ARCHIVE.as_posix(), HOLDS.as_posix()}, set(folder_index(self.data)))
        self.assertEqual(settings(self.base / "install"), read_json(self.data / "settings.json"))
        for path in (ARCHIVE, HOLDS):
            self.assertEqual(digest(self.fixture.output / path), digest(self.data / path))
        self.assertEqual({"catalog.json", "codex-acp.sha256", "claude-acp.sha256"}, set(folder_index(self.staged)))

    def test_decline_inconsistent_archive_before_activation(self):
        self.report["providers"][archive.C].update(archived=0, visible=2)
        with self.assertRaisesRegex(ValueError, "archive flags"):
            self.transfer()
        self.assertFalse(folder_index(self.data))

    def test_decline_missing_stop_before_activation(self):
        self.report["held"] = 0
        with self.assertRaisesRegex(ValueError, "parent stops"):
            self.transfer()
        self.assertFalse(folder_index(self.data))

    def test_missing_page_and_new_bootstrap_never_mix(self):
        self.report["providers"][archive.A].update(pages=0)
        with self.assertRaisesRegex(ValueError, "Incomplete provider"):
            self.transfer()
        self.assertFalse(folder_index(self.data))

    def test_preserve_exact_snapshot_never_overwrite_another_one(self):
        index = folder_index(self.fixture.source)
        prepare.preserve(self.fixture.source, self.staged, folder_hash(index))
        self.assertEqual(index, folder_index(self.staged))
        with self.assertRaises(FileExistsError):
            prepare.preserve(self.fixture.source, self.staged, folder_hash(index))
        with self.assertRaises(ValueError):
            prepare.preserve(self.fixture.source, self.data, "0" * 64)
        self.assertFalse(folder_index(self.data))

    def test_manual_launchers_do_not_inherit_the_working_directory(self):
        exe = self.base / "two words" / "python.exe"
        for action, name in prepare.ACTIONS.items():
            prepare.launcher(self.base, exe, action, "a" * 64)
            lines = (self.base / (name + ".cmd")).read_text().splitlines()
            self.assertEqual(f'"{exe}" -I -B -u "%~dp0bin\\native_daily_operator.py" {action} "%~dp0." ' + "a" * 64,
                             lines[3])
        for command, path, sha in (("x", exe, "0"*64), ("switch", self.base/"%bad%", "0"*64),
                                   ("switch", exe, "0"*63 + "&")):
            with self.assertRaises(ValueError):
                prepare.launcher(self.base, path, command, sha)


class IdleEvidence(unittest.TestCase):
    def setUp(self):
        d = TemporaryDirectory()
        self.addCleanup(d.cleanup)
        home = Path(d.name).resolve()
        (home / "views").mkdir()
        self.bridge = {"controller": [10, 0], "coordinator": [11, 0]}
        self.host = [12, 0]
        self.facts = counters()
        self.facts.update(clients=4, agents=[dict(hosts=[dict(processId=12, turns=0, stopping=False)])])
        self.trial = SimpleNamespace(run=home, current=lambda: self.facts, instance=[13, 0],
                                     pair=SimpleNamespace(roots={"a": "", "b": ""}))
        self.views = []
        for i, root in enumerate(("a", "b", None)):
            state = dict(complete=True, answered=True, activity="idle", background=0)
            self.views.append(dict(connected=True, reader=[20+i, 0], sent=1, accepted=1, declined=0, uncertain=0,
                                   inFlight=0, roots={root: state} if root else {}, service=self.trial.instance))
            if root:
                self.facts["sessionDetails"].append(dict.fromkeys(QUIET, 0) | dict(
                    sessionId=root, agent="codex-acp", hostId=12, open=True, state="idle", blockers=[], users=1))

    def check(self):
        for i, view in enumerate(self.views):
            write_json(self.trial.run / "views" / (str(i) + ".json"), view)
        with patch("native_daily_trial.alive", return_value=True), patch("native_cutover.alive", return_value=True):
            pilot.check_views(self.trial, self.bridge, self.host)

    def test_extra_idle_import_client_can_coexist_with_two_real_tabs(self):
        self.check()

    def test_silent_active_host_behind_idle_dashboard_is_rejected(self):
        self.facts["sessionDetails"][0]["turnRunning"] = True
        with self.assertRaises(ValueError):
            self.check()

    def test_untracked_client_on_pilot_is_rejected(self):
        self.facts["clients"] += 1
        with self.assertRaisesRegex(ValueError, "Extra client"):
            self.check()

    def test_unknown_background_is_rejected(self):
        self.views[0]["roots"]["a"]["background"] = None
        with self.assertRaisesRegex(ValueError, "idle replay"):
            self.check()

    def test_uncertain_user_input_is_rejected(self):
        self.views[1]["uncertain"] = 1
        with self.assertRaisesRegex(ValueError, "outstanding editor"):
            self.check()

    def test_one_visible_tab_is_insufficient(self):
        self.views[1]["roots"].clear()
        with self.assertRaisesRegex(ValueError, "tabs"):
            self.check()

    def simulate(self, proof, operator, *, mail=None, check=None):
        d = self.trial.run
        packet = dict(confirmed=20, unconfirmed=1, foundInHistory=1)
        self.trial.finish_retirement = Mock(side_effect=AssertionError("Must not retire"))
        (d / "scratch").mkdir(exist_ok=True)
        with (patch.object(pilot, "operator_only"),
              patch.object(pilot, "inspect_trial", return_value=(self.trial, self.bridge, self.host)),
              patch.object(pilot, "review_mail", return_value=packet, side_effect=mail),
              patch.object(pilot, "check_views", side_effect=check),
              patch.object(pilot.time, "sleep"),
              patch.object(pilot, "alive", return_value=False),
              patch.object(pilot, "verify_detached"),
              patch("builtins.input", side_effect=operator)):
            pilot.retire_pair(d, proof, d / "scratch")

    def test_operator_decline_leaves_open_tabs_writable(self):
        for command in ("", "NO", "switch", "RETURN"):
            with self.assertRaisesRegex(ValueError, "cancelled"):
                self.simulate({"mail": "anchor"}, lambda _: command)
            self.assertFalse((self.trial.run / "drain").exists())
            self.assertFalse((self.trial.run / "scratch/admission.json").exists())

    def test_late_change_after_fence_never_grants_a_shutdown(self):
        d = self.trial.run
        with self.assertRaisesRegex(ValueError, "active"):
            self.simulate({"mail": "anchor"}, lambda _: "SWITCH",
                          check=[None, None, None, ValueError("active")])
        self.assertTrue((d / "drain").is_file())
        self.assertFalse((d / "scratch/admission.json").exists())
        self.assertFalse((d / "closed").exists())

    def test_mail_change_during_confirmation_leaves_fence_but_no_seal(self):
        d = self.trial.run
        with self.assertRaisesRegex(ValueError, "mail changed"):
            self.simulate({"mail": "anchor"}, lambda _: "SWITCH",
                          mail=[dict(confirmed=20), ValueError("mail changed")])
        self.assertTrue((d / "drain").is_file())
        self.assertFalse((d / "scratch/admission.json").exists())

    def test_resumed_handoff_checks_owner_host_and_ledger_without_reprompting(self):
        d = self.trial.run
        scratch = d / "scratch"
        scratch.mkdir()
        (d / "drain").touch()
        seal = dict(service=self.trial.instance, host=self.host, mail="anchor")
        path = scratch / "admission.json"
        for changed in (dict(mail="other"), dict(service=[13, 1]), dict(host=[12, 1])):
            path.write_text(json.dumps(seal | changed), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "admission evidence"):
                self.simulate({"mail": "anchor"}, AssertionError("Unexpected second confirmation"))
        path.write_text(json.dumps(seal), encoding="utf-8")
        write_json(d / "disconnected.json",
                   dict(delivered=20, unconfirmed=1, inHistory=1, held=[False, False],
                        source="faulted pilot, preserved without redelivery", mail="anchor"))
        with self.assertRaisesRegex(ValueError, "closing evidence"):
            self.simulate({"mail": "anchor"}, AssertionError("Unexpected second confirmation"))
        self.assertFalse((d / "closed").exists())

    def test_changed_during_confirmation_never_drains_a_new_turn(self):
        self.trial.run.joinpath("scratch").mkdir()
        with (patch.object(pilot, "operator_only"),
              patch.object(pilot, "inspect_trial", return_value=(self.trial, self.bridge, self.host)),
              patch.object(pilot, "review_mail", return_value={"confirmed": 2}),
              patch.object(pilot, "check_views", side_effect=[None, ValueError("active")]),
              patch("builtins.input", return_value="SWITCH"), self.assertRaisesRegex(ValueError, "active")):
            pilot.retire_pair(self.trial.run, {}, self.trial.run / "scratch")
        self.assertFalse((self.trial.run / "drain").exists())


class OfflineMail(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        home = Path(directory.name).resolve()
        self.data = home / "data"
        self.scratch = home / "tmp"
        self.scratch.mkdir()
        self.source = self.data / HOLDS.parent
        self.source.mkdir(parents=True)
        self.db = self.source / "coordinator.db"

    def check(self, required=True):
        before = folder_index(self.data)
        try:
            operator.offline_mail(self.data, self.scratch, required=required)
        finally:
            self.assertEqual(before, folder_index(self.data))
            self.assertEqual([], list(self.scratch.iterdir()))

    def test_crash_after_admission_requires_reconciliation_even_without_pipe(self):
        con = sqlite3.connect(self.db)
        self.addCleanup(con.close)
        con.executescript("""
            PRAGMA journal_mode=wal;
            CREATE TABLE mailbox_entries(delivered,payload_json);
            CREATE TABLE mailbox_assignments(id);
            INSERT INTO mailbox_entries VALUES(1,'{"delivered":true}');
        """)
        self.check()
        for row in ((0, '{}'), (0, '{"delivered":true}'), (1, '{"delivered":false}'),
                    (1, '{"delivered":true,"handoffUncertain":true}')):
            with con:
                con.execute("UPDATE mailbox_entries SET delivered=?,payload_json=?", row)
            with self.subTest(row=row), self.assertRaisesRegex(ValueError, "pending"):
                self.check()
        with con:
            con.execute("""UPDATE mailbox_entries SET delivered=1,payload_json='{"delivered":true,"error":"denied"}'""")
        self.check()
        with con:
            con.execute("INSERT INTO mailbox_assignments VALUES(1)")
        with self.assertRaisesRegex(ValueError, "pending"):
            self.check()

    def test_missing_ledger_only_before_first_success(self):
        self.check(required=False)
        with self.assertRaises(ValueError):
            self.check()
        Path(str(self.db) + "-wal").touch()
        with self.assertRaises(ValueError):
            self.check(required=False)

    def test_unavailable_on_first_boot_without_openings_can_stop_for_review(self):
        facts = counters()
        facts["_meta"]["gorynych/nativeSessions"]["peers"] = "unavailable"
        with self.assertRaises(ValueError):
            operator.reversible_status(facts)
        operator.reversible_status(facts, first_boot=True)
        facts["clients"] += 1
        with self.assertRaises(ValueError):
            operator.reversible_status(facts, first_boot=True)


class Receipt(unittest.TestCase):
    def test_two_complete_lists_before_user_reopens_zed(self):
        actual = {"codex-acp": ({"a", "b"}, {"pages": 2}), "claude-acp": ({"c"}, {"pages": 1})}
        with patch.object(operator, "list_both", return_value=actual), patch.object(operator, "status", return_value=counters()):
            result = operator.startup_receipt(None, {}, {"codex-acp": {"a"}, "claude-acp": {"c"}}, [], 1)
            self.assertEqual("reviewed", result["build"])
            with self.assertRaisesRegex(ValueError, "omitted"):
                operator.startup_receipt(None, {}, {"codex-acp": {"x"}}, [], 1)
            with self.assertRaisesRegex(ValueError, "stop marker"):
                operator.startup_receipt(None, {}, {"codex-acp": set(), "claude-acp": set()}, [], 0)

    def test_no_return_over_pending_or_ambiguous_mail(self):
        for key in ("pending", "inFlight", "uncertain"):
            with self.subTest(key=key):
                facts = counters()
                facts["_meta"]["gorynych/nativeSessions"][key] = 1
                with self.assertRaisesRegex(ValueError, "pending"):
                    operator.reversible_status(facts)

    def test_refuse_program_and_data_transfer_before_retirement(self):
        controller = operator.Handoff.__new__(operator.Handoff)
        controller.scratch = Path("unused")
        controller.check = Mock(side_effect=ValueError("not idle"))
        controller.layout = Mock()
        with patch.object(operator, "operator_only"), patch.object(operator, "retire_pair") as retire:
            with self.assertRaisesRegex(ValueError, "not idle"):
                controller.switch()
            retire.assert_not_called()
            controller.layout.activate.assert_not_called()
