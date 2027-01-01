"""Rehearse the same-volume return across three real Windows service generations.

All work stays inside a fresh fixture. The test substitutes the desktop
and the confirmation UI. It never uses the operator's installation, pipes,
settings, active Zed process, coordinator or actual agent data.
"""

from contextlib import ExitStack
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

import test_native_cutover_process as old
import native_daily_operator as daily
from native_archive import ARCHIVE, HOLDS, identity
from native_cutover_process import NO_WINDOW, pipe_present, read_line, status
from native_cutover_setup import stage_checked_return
from native_cutover_store import digest, read_json, verify_tree, write_json
from native_daily_catalog import fixture_data
from native_daily_layout import Layout
from native_daily_stage import ENTRY, MANIFEST, copy_files, folder_hash, folder_index, settings
from native_daily_trial import inspect_trial, prior_source, verify_detached, verify_retired
from native_gui import write_pilot


@unittest.skipUnless(os.name == "nt" and os.environ.get("GORYNYCH_CUTOVER_LAB")
                     and os.environ.get("GORYNYCH_TEST_DAILY_AOT"), "Needs a private three-generation lab")
class DailyTransition(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        lab = Path(os.environ["GORYNYCH_CUTOVER_LAB"]).resolve(strict=True)
        self.new = Path(os.environ["GORYNYCH_TEST_DAILY_AOT"]).resolve(strict=True)
        self.parent = parent = Path(tempfile.mkdtemp(prefix="handoff-", dir=lab.parent)).resolve()
        build = parent / "build"
        build.mkdir()
        # Copy all three prior test components. Even the old test program
        # directory will move during the switch.
        for slot in ("ordinary", "pilot", "fake", "coord-e7750c0e"):
            (build / slot).mkdir()
            source = lab / slot
            if slot == "fake" and self._testMethodName == "test_return_after_late_steer":
                source = Path(__file__).resolve().parents[3] / "tests/Gorynych.FakeClaude/bin/Release/net10.0"
                self.assertTrue((source / "Gorynych.FakeClaude.exe").is_file())
            copy_files(source, build / slot, folder_index(source))
        stack.enter_context(patch.dict(os.environ, GORYNYCH_CUTOVER_LAB=str(build)))
        stand = self.stand = old.SwitchTest()
        self.addCleanup(lambda: self.assertTrue(stand.doCleanups()))
        stand.setUp()
        self.assertTrue(stand.box.is_relative_to(parent))
        self.assertTrue(stand.old.exe.is_relative_to(parent) and stand.old.data.is_relative_to(parent))
        self.assertTrue(stand.old.pipe.startswith("gyn207-old-"))
        self.assertEqual(stand.env["GORYNYCH_TEST_REQUIRE_ISOLATION"], "1")
        self.trial = stand.trial
        self.assertTrue(self.trial.pilot.pipe.startswith("gyn207-"))
        self.assertTrue(self.trial.pilot.exe.is_relative_to(parent))
        self.assertEqual(self.new.name, ENTRY)
        second = stand.box / "second"
        second.mkdir()
        (second / "workspace").mkdir()
        ids = self.additional = [str(uuid.uuid4()) for _ in range(4)]
        write_pilot(second, *ids)
        (second / "root.txt").write_text(ids[0])
        (stand.fixture / "claude.exe").touch()
        stack.enter_context(patch.dict(os.environ, stand.env, GORYNYCH_TEST_NATIVE_SECOND=str(second)))
        self.saved = folder_index(stand.old.exe.parent)

    def retire_fixture(self, interrupted=False):
        stand, trial = self.stand, self.trial
        trial.freeze()
        self.assertEqual(stand.child.wait(15), 0)
        code = """
import os, sys
from pathlib import Path
sys.path.insert(0,sys.argv[1])
from native_cutover import Trial
from native_cutover_process import read_line
import json
t = Trial(Path(sys.argv[2]), env=os.environ.copy())
assert os.environ['GORYNYCH_TEST_REQUIRE_ISOLATION'] == '1'
assert t.run.parent == Path(os.environ["GORYNYCH_TEST_NATIVE_FIXTURE"]).parent
try:
    t.boot()
    print('{"step":"open"}', flush=True)
    if input() == 'attach':
        t.attach()
        t.enable()
        print('{"step":"ready"}', flush=True)
        while True:
            command = input()
            if command == 'status':
                tool = t.coordinator.process
                tool.stdin.write(b"status" + bytes([10]))
                tool.stdin.flush()
                state = read_line(tool.stdout, 12)
                print(json.dumps({k: state[k] for k in ('state','attached','pending','uncertain',
                                                         'delivered','roots')}), flush=True)
                continue
            if command == 'drain':
                t.drain()
                print('{"step":"released"}', flush=True)
            break
finally:
    if t.coordinator:
        t.coordinator.release()
"""
        with subprocess.Popen([sys.executable, "-I", "-B", "-c", code, str(Path(__file__).resolve().parent),
                               str(trial.run)], cwd=stand.box, env=stand.env, stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, creationflags=NO_WINDOW) as control:
            try:
                self.assertEqual(read_line(control.stdout, 45)["step"], "open")
                tabs = stand.private_editor()
                self.before = {}
                for root, cwd in stand.pair.roots.items():
                    tabs.resume(root, cwd)
                    self.before[root] = tabs.transcript(root, before_marker=True)
                    self.assertEqual(2, len(self.before[root]))
                if interrupted:
                    from test_native_daily_fault import LateSteer
                    pending = LateSteer(self)
                control.stdin.write(b"attach\n")
                control.stdin.flush()
                self.assertEqual(read_line(control.stdout, 45)["step"], "ready")
                stage_checked_return(trial)
                self.proof = dict(version=1, plan=digest(trial.run / "plan.json"),
                                  returnPackage=digest(trial.run / "checked-return/verification.json"))
                trial, bridge, host = inspect_trial(trial.run, self.proof, stand.env)
                with self.assertRaisesRegex(ValueError, "Exit the private"):
                    verify_detached(trial, bridge, host)
                if interrupted:
                    pending.retire(tabs, control, trial)
                    self.assertFalse(pipe_present(stand.old.pipe) or pipe_present(trial.pilot.pipe))
                    return
                # The ordinary test pair has no mail.
                control.stdin.write(b"drain\n")
                control.stdin.flush()
                self.assertEqual(read_line(control.stdout, 30)["step"], "released")
                stand.release(tabs)
                self.assertEqual(control.wait(timeout=20), 0)
            finally:
                control.stdin.close()
        verify_detached(trial, bridge, host)
        trial.finish_retirement()
        receipt = verify_retired(trial, bridge, host)
        prior_source(trial, host, receipt["stopped"])
        self.assertFalse(pipe_present(stand.old.pipe) or pipe_present(trial.pilot.pipe))

    def replacement(self):
        stand, trial = self.stand, self.trial
        job = daily.Handoff.__new__(daily.Handoff)
        job.home = base = stand.box / "change"
        base.mkdir()
        job.scratch = base / "scratch"
        job.scratch.mkdir()
        for subdir in ("previous", "incoming", "incoming/program", "incoming/channel", "seed"):
            (base / subdir).mkdir()
        fixture_data(base / "incoming/data")
        live = {"program": stand.old.exe.parent, "data": stand.old.data, "channel": stand.box / "channel"}
        live["channel"].mkdir()
        (live["channel"] / "old").write_bytes(b"old")
        (base / "incoming/channel/copy").write_bytes(b"initial")
        job.layout = layout = Layout(live, base / "incoming", base / "previous")
        job.paths, job.proof, job.target = live, self.proof, stand.old
        job.run, job.original = trial.run, trial.plan
        copy_files(self.new.parent, layout.incoming / "program", {ENTRY: digest(self.new)})
        manifest = layout.incoming / "program" / MANIFEST
        write_json(manifest, {"files": {ENTRY: digest(self.new)}})
        config = settings(live["program"])
        config.update(codexAcpExecutable=str(trial.entry), claudeAcpExecutable=str(trial.entry), defaultAgent="codex-acp")
        write_json(layout.incoming / "data/settings.json", config)
        for folder in (base / "seed", layout.incoming / "data"):
            for name in (ARCHIVE, HOLDS):
                (folder / name.parent).mkdir()
                write_json(folder / name, {"version": 1, "roots": []})
        job.catalog = {"codex-acp": {identity(x) for x in stand.pair.roots},
                       "claude-acp": {identity(x) for x in self.additional}}
        job.plan = {"layout": layout.plan(), "oldInstall": folder_hash(self.saved),
                    "service": digest(self.new), "manifest": digest(manifest),
                    "editor": {"source": folder_index(live["channel"]),
                               "candidate": folder_index(layout.incoming / "channel")}}
        return job

    def exercise(self, editing, interrupted=False, exchange=False):
        self.retire_fixture(interrupted)
        def admissions():
            return tuple(len(self.stand.calls(method)) for method in
                         ("session/prompt", "_session/steering", "session/cancel"))

        expected = (2, 1, 0) if interrupted else (0, 0, 0)
        self.assertEqual(admissions(), expected)
        job = self.replacement()
        stand = self.stand
        with ExitStack() as stack:
            # Patch only hardware/UI checks, after all paths and both pipes
            # have been verified as stand-owned. The real status, inventory,
            # close, transfer, guard and return calls run against the fixture.
            stack.enter_context(patch.object(daily, "zed_closed"))
            stack.enter_context(patch.object(daily, "check_task"))
            stack.enter_context(patch.object(daily, "operator_only"))
            stack.enter_context(patch.object(daily, "inspect_trial",
                                              side_effect=lambda run, proof: inspect_trial(run, proof, stand.env)))
            job.layout.activate(job.plan["layout"], job.guard)
            first = daily.startup_receipt(job.target, os.environ.copy(), job.catalog, [], 0)
            job.plan["build"] = first["build"]
            job.start()
            self.assertEqual(read_json(job.home / "verified.json")["build"], first["build"])
            self.assertEqual({name: row["count"] for name, row in first["providers"].items()},
                             {"codex-acp": 4, "claude-acp": 4})
            self.assertEqual(admissions(), expected)
            self.assertFalse((job.target.data / "gorynych.db").exists())
            env = dict(os.environ)
            if exchange:
                from test_native_daily_peers import AutomaticPair
                AutomaticPair(self, job).exercise()
                expected = (5, 4, 0)
                self.assertEqual(admissions(), expected)
            if editing:
                reader = old.Editor([*job.target.command("acp"), "--agent", "codex-acp"], stand.box, env)
                stand.editors.append(reader)
                reader.initialize()
                for root, cwd in stand.pair.roots.items():
                    reader.resume(root, cwd)
                    self.assertEqual(2, len(reader.transcript(root, before_marker=True)))
                with self.assertRaisesRegex(ValueError, "connected clients"):
                    job.stop_candidate()
                self.assertEqual(2, status(job.target, env)["_meta"]["gorynych/nativeSessions"]["openings"])
                stand.release(reader)
                (job.paths["channel"] / "draft").write_bytes(b"fresh")
            with patch("builtins.input", return_value="RETURN"):
                job.rollback()
            self.assertEqual(read_json(job.home / "return.json")["keepEditor"], editing)
            self.assertEqual(self.saved, folder_index(job.paths["program"]))
            self.assertEqual(status(job.target, stand.env)["build"], job.original["originalBuild"])
            self.assertTrue((job.layout.incoming / "data/Gorynych-native-coordination").is_dir())
            self.assertFalse(pipe_present(self.trial.pilot.pipe))
            self.assertEqual(admissions(), expected)
            if interrupted:
                self.assertEqual(digest(self.trial.mail / "gorynych.db"), self.proof["mail"])
            verify_tree(self.trial.copy, read_json(self.trial.run / "backup.json"))
            if editing:
                self.assertEqual(b"fresh", (job.paths["channel"] / "draft").read_bytes())
                self.assertEqual(b"old", (job.layout.saved / "channel/old").read_bytes())
            else:
                self.assertEqual(b"old", (job.paths["channel"] / "old").read_bytes())

    @unittest.skipUnless(os.environ.get("GORYNYCH_TEST_DAILY_FAULT") == "1", "Needs the real pilot timeout")
    def test_return_after_late_steer(self):
        self.exercise(False, interrupted=True)

    def test_two_active_editors_can_continue_a_linked_exchange_after_cold_start(self):
        self.exercise(False, exchange=True)

    def test_return_without_editor_changes(self):
        self.exercise(False)

    def test_return_with_fresh_editor_changes(self):
        self.exercise(True)
