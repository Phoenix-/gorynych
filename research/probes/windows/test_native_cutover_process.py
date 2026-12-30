"""Exercise a cutover with local builds, invented IDs and a synthetic ACP adapter only."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
import uuid

from native_cutover import Trial, operate, options, return_before_enable
from native_cutover_process import (ADAPTER, Endpoint, NO_WINDOW, Pair, command, identities, isolation,
                                     pipe_present, process_key, read_line, status, wait_down, wait_ready)
from native_cutover_store import digest, read_json, verify_tree, write_json
from native_gui import write_pilot


class Editor:
    def __init__(self, argv, directory, env):
        self.tool = subprocess.Popen(argv, cwd=directory, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.DEVNULL, creationflags=NO_WINDOW)
        self.sequence = 0
        self.rows = []

    def initialize(self):
        return self.call("initialize", dict(protocolVersion=2, info=dict(name="pair-check", version="1"), capabilities={}))

    def receive(self):
        frame = read_line(self.tool.stdout, 35)
        if frame.get("method") == "session/update":
            self.rows.append(frame["params"])
        return frame

    def call(self, method, params, reject=False):
        self.sequence += 1
        body = dict(jsonrpc="2.0", method=method, id=self.sequence, params=params)
        self.tool.stdin.write((json.dumps(body) + "\n").encode())
        self.tool.stdin.flush()
        while True:
            frame = self.receive()
            if "id" not in frame:
                continue
            if (frame["id"] != self.sequence or ("error" in frame) != reject
                    or (not reject and "result" not in frame)):
                raise AssertionError(f"Unexpected reply to {method}")
            return frame.get("result")

    def resume(self, root, cwd, reject=False):
        return self.call("session/resume", dict(sessionId=root, cwd=str(cwd),
                                                replayFrom={"type": "start"}, mcpServers=[]), reject)

    def transcript(self, root, before_marker=False):
        lines = []
        for envelope in self.rows:
            if envelope["sessionId"] != root:
                continue
            event = envelope["update"]
            kind = event["sessionUpdate"]
            if before_marker and kind == "replay_complete":
                return lines
            if kind not in ("agent_message", "user_message", "agent_message_chunk", "user_message_chunk"):
                continue
            key = event["messageId"]
            role = kind.split("_")[0]
            if kind.endswith("_chunk"):
                if not lines or lines[-1][:2] != [role, key]:
                    lines.append([role, key, ""])
                lines[-1][2] += event["content"]["text"]
            else:
                text = "".join(x["text"] for x in event.get("content", []) if x["type"] == "text")
                lines.append([role, key, text])
        if before_marker:
            raise AssertionError("Missing replay marker")
        return lines

    def wait_text(self, root, answer):
        deadline = time.monotonic() + 40
        while not any(r[2] == answer for r in self.transcript(root)):
            if time.monotonic() > deadline:
                raise AssertionError("Native suffix missing")
            self.receive()

    def close(self):
        try:
            self.tool.stdin.close()
        except OSError:
            pass
        self.tool.wait(timeout=20)
        self.tool.stdout.close()


@unittest.skipUnless(os.name == "nt" and os.environ.get("GORYNYCH_CUTOVER_LAB"),
                     "Needs isolated Windows builds, including the fake adapter")
class SwitchTest(unittest.TestCase):
    def setUp(self):
        build = Path(os.environ["GORYNYCH_CUTOVER_LAB"]).resolve(strict=True)
        self.box = box = Path(tempfile.mkdtemp(dir=build.parent, prefix="case-")).resolve()
        print("Private stand", box.name, flush=True)
        self.fixture = fx = box / "fixture"
        fx.mkdir()
        (fx / "codex.exe").touch()
        (fx / "steering").write_text("chunk")
        (fx / "peer-refresh").write_text("complete")
        ids = [str(uuid.uuid4()) for _ in range(4)]
        self.pair = Pair(ids[0], fx / "workspace", ids[1], fx / "Second path")
        for cwd in self.pair.roots.values():
            cwd.mkdir()
        (fx / "root.txt").write_text(ids[0])
        write_pilot(fx, *ids)
        arms = read_json(fx / "pilot.json")
        arms[1]["cwd"] = str(self.pair.cwd2)
        (fx / "pilot.json").write_text(json.dumps(arms), encoding="utf-8")
        self.env = isolation(dict(os.environ, PATH=str(fx) + os.pathsep + os.environ["PATH"],
                                  GORYNYCH_TEST_NATIVE_FIXTURE=str(fx)))
        self.old = Endpoint(build / "ordinary/Gorynych.Service.exe", "gyn207-old-" + uuid.uuid4().hex,
                            box / "ordinary")
        self.old.data.mkdir()
        entry = build / "fake/Gorynych.FakeClaude.exe"
        self.common = ["--agents", ADAPTER, "--default-agent", ADAPTER, "--hosts", "on",
                       "--upstream-acp-v2", ADAPTER, "--no-peers", "--no-channel",
                       "--codex-acp-executable", str(entry)]
        self.child = subprocess.Popen(self.old.command("serve") + self.common, cwd=box, env=self.env,
                                      stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                      creationflags=NO_WINDOW)
        self.editors = []
        self.trial = None
        self.addCleanup(self.cleanup_stand)
        wait_ready(self.old, self.child, self.env)
        prior = self.old_editor()
        self.assertEqual(len(prior.call("session/list", {})["sessions"]), 4)
        for root, cwd in self.pair.roots.items():
            prior.resume(root, cwd)
            self.assertEqual(len(prior.transcript(root, before_marker=True)), 2)
        pilot = build / "pilot/Gorynych.Service.exe"
        coordinator = build / "coord-e7750c0e/Gorynych.PilotPair.exe"
        run = box / "trial"
        run.mkdir()
        nonce = uuid.uuid4().hex
        bridge = Path(__file__).with_name("native_cutover_bridge.py").resolve()
        write_json(run / "plan.json", dict(
            previous=str(self.old.exe), originalPipe=self.old.pipe, originalData=str(self.old.data),
            service=str(pilot), run=str(run), pipe="gyn207-" + nonce, entry=str(entry),
            serviceHash=digest(pilot), entryHash=digest(entry), first=ids[0], second=ids[1],
            cwd1=str(self.pair.cwd1), cwd2=str(self.pair.cwd2),
            coordinator=str(coordinator), machine=os.environ["COMPUTERNAME"], nonce=nonce, reserve=5_000_000,
            oldHash=digest(self.old.exe), bridge=str(bridge), files={str(coordinator): digest(coordinator)},
            options=options(self.old.data), original=process_key(self.child.pid),
            originalBuild=status(self.old, self.env, self.child.pid)["build"]))
        self.trial = Trial(run, env=self.env)
        with self.assertRaisesRegex(ValueError, "connected clients"):
            self.trial.freeze()
        self.assertIsNone(self.child.poll())
        self.assertFalse((run / "stop-intent.json").exists())
        self.release(prior)

    def cleanup_stand(self):
        for editor in self.editors[:]:
            self.release(editor)
        if self.trial and self.trial.coordinator:
            self.trial.coordinator.release()
        for endpoint in [self.old] + ([self.trial.pilot] if self.trial else []):
            self.assertTrue(endpoint.data.is_relative_to(self.box) and endpoint.pipe.startswith("gyn207-"))
            if pipe_present(endpoint.pipe):
                owned = identities(status(endpoint, self.env))
                command([str(endpoint.exe), "shutdown", "--pipe", endpoint.pipe], self.env)
                wait_down(endpoint, owned)
        self.child.wait(timeout=15)
        if self.trial and self.trial.process:
            self.trial.process.wait(timeout=15)

    def release(self, editor):
        editor.close()
        self.editors.remove(editor)
        self.assertEqual(editor.tool.returncode, 0)

    def old_editor(self):
        reader = Editor([*self.old.command("acp"), *self.common, "--agent", ADAPTER], self.box, self.env)
        self.editors.append(reader)
        reader.initialize()
        return reader

    def private_editor(self):
        trial = self.trial
        reader = Editor([sys.executable, "-I", "-B", "-u", str(trial.bridge), str(trial.run)], self.box, self.env)
        self.editors.append(reader)
        reader.initialize()
        return reader

    def calls(self, method):
        return [v for v in map(json.loads, (self.fixture / "calls.jsonl").read_text(encoding="utf-8").splitlines())
                if v["method"] == method]

    def stage_copy(self):
        from native_cutover_setup import stage
        trial = self.trial
        coordinator = Path(trial.plan["coordinator"])
        # There is no GUI invocation. A test file stands in for the editor solely to check packaging.
        fake_editor = trial.entry
        return stage(self.box / "packaged", self.old, self.child.pid, self.pair, trial.pilot.exe, coordinator,
                     trial.entry, fake_editor, old_sha=digest(self.old.exe),
                     service_sha=digest(trial.pilot.exe), coord_sha=digest(coordinator),
                     entry_sha=digest(trial.entry), zed_sha=digest(fake_editor))

    def test_roundtrip(self):
        self.trial = Trial(self.stage_copy().run, env=self.env)
        trial, pair = self.trial, self.pair
        trial.freeze()
        self.assertEqual(self.child.wait(timeout=15), 0)
        trial.boot()
        holder = self.private_editor()
        listed = holder.call("session/list", {})
        self.assertEqual({row["sessionId"]: Path(row["cwd"]) for row in listed["sessions"]}, pair.roots)
        holder.resume(pair.first, pair.cwd2, reject=True)
        holder.resume(pair.first, pair.cwd1)
        holder.call("session/new", dict(cwd=str(pair.cwd1), mcpServers=[]), reject=True)
        sample = dict(sessionId=pair.first, prompt=[dict(type="text", text="Too soon")])
        holder.call("session/prompt", sample, reject=True)
        with self.assertRaises(ValueError):
            trial.attach()
        holder.resume(pair.second, pair.cwd2)
        self.assertEqual(trial.attach()["state"], "bound")
        holder.call("session/prompt", sample, reject=True)
        self.assertFalse(self.calls("session/prompt"))
        self.assertFalse(self.calls("session/new"))
        self.assertEqual(trial.enable()["state"], "ready")
        self.assertFalse(self.calls("session/prompt"))
        expected = {}
        for (root, cwd), label in zip(pair.roots.items(), ["Amber", "Blue"]):
            text = "Input from " + label
            result = holder.call("session/prompt", dict(sessionId=root, prompt=[dict(type="text", text=text)]))
            answer = label + " reply 2"
            holder.wait_text(root, answer)
            lines = holder.transcript(root)
            self.assertEqual([[r[0], r[2]] for r in lines], [
                ["user", "Same sample question."], ["agent", label + " reply 1"],
                ["user", text], ["agent", answer]])
            self.assertEqual(lines[-2][1], result["messageId"])
            expected[root] = lines
        deadline = time.monotonic() + 10
        while True:
            try:
                trial.ready_views()
                break
            except ValueError:
                if time.monotonic() > deadline:
                    raise
                time.sleep(.05)
        trial.drain()
        self.assertEqual(holder.tool.wait(timeout=15), 0)
        self.release(holder)
        trial.retire()
        self.assertGreaterEqual(len(read_json(trial.run / "retired.json")["owned"]), 3)
        trial.restore()
        warm = self.old_editor()
        for root, cwd in pair.roots.items():
            warm.resume(root, cwd)
            warm.wait_text(root, expected[root][-1][2])
            self.assertEqual(warm.transcript(root)[-2:], expected[root][-2:])
        replay = self.old_editor()
        for root, cwd in pair.roots.items():
            replay.resume(root, cwd)
            lines = replay.transcript(root, before_marker=True)
            self.assertEqual([(r[0], r[2]) for r in lines], [(r[0], r[2]) for r in expected[root]])
            self.assertEqual(lines[-2:], expected[root][-2:])
        self.assertEqual(len(self.calls("session/prompt")), 2)
        self.assertFalse(self.calls("session/cancel"))
        verify_tree(trial.copy, read_json(trial.run / "backup.json"))

    def test_return_preserves_outside_diagnostics_from_the_private_host(self):
        from datetime import datetime
        trial = self.trial
        logs = trial.old.data / "logs"
        logs.mkdir(exist_ok=True)
        log = logs / datetime.now().strftime("outside-%Y%m%d.log")
        log.write_bytes(b"earlier diagnostic\r\n")
        trial.freeze()
        trial.boot()
        holder = self.private_editor()
        for root, cwd in trial.pair.roots.items():
            holder.resume(root, cwd)
        trial.attach()
        trial.enable()
        pid = identities(trial.current())[1][0]

        def append(message):
            stamp = datetime.now()
            path = logs / stamp.strftime("outside-%Y%m%d.log")
            with path.open("ab") as out:
                out.write((stamp.isoformat(" ", timespec="milliseconds") + " INF " + message + "\r\n").encode())
            return path

        tail = append(f"pid 533, pipe {trial.old.pipe}, folder {trial.pair.cwd1}: inside Gorynych, no tools "
                      f"(Gorynych.Service.exe {pid} is an ancestor; ancestors: codex.exe 521 < node.exe 514 "
                      f"< Gorynych.Service.exe {pid})")
        append("pid 533: the host closed stdin")
        trial.drain()
        self.assertEqual(holder.tool.wait(timeout=15), 0)
        self.release(holder)
        trial.retire()
        original = tail.read_bytes()
        manifest = read_json(trial.run / "backup.json")
        with self.assertRaises(ValueError):
            verify_tree(trial.old.data, manifest)
        with tail.open("ab") as out:
            out.write(b"unexpected\r\n")
        with self.assertRaises(ValueError):
            trial.restore()
        self.assertFalse(pipe_present(trial.old.pipe))
        self.assertFalse(pipe_present(trial.pilot.pipe))
        tail.write_bytes(original)  # Only the synthetic fixture is changed.
        trial.restore()
        self.assertTrue(pipe_present(trial.old.pipe))
        self.assertEqual(tail.read_bytes(), original)
        self.assertEqual((trial.copy / "logs" / log.name).read_bytes(), b"earlier diagnostic\r\n")
        verify_tree(trial.copy, manifest)
        self.assertFalse(self.calls("session/prompt"))
        self.assertFalse(self.calls("session/cancel"))

    def test_failed_editor_launch_rolls_back_without_authorizing_mail(self):
        from unittest.mock import patch
        trial = self.trial
        trial.plan["zed"] = str(self.box / "absent.exe")
        with patch("native_cutover.start_editor", side_effect=OSError("test launch failure")):
            with self.assertRaisesRegex(OSError, "launch failure"):
                operate(trial)
        self.assertTrue(pipe_present(trial.pilot.pipe))
        self.assertFalse(pipe_present(trial.old.pipe))
        return_before_enable(trial)
        self.assertTrue((trial.run / "returned.json").is_file())
        self.assertTrue(pipe_present(trial.old.pipe))
        self.assertFalse(pipe_present(trial.pilot.pipe))
        self.assertEqual(trial.coordinator.process.returncode, 0)
        self.assertFalse(self.calls("session/prompt"))
        self.assertFalse(self.calls("session/cancel"))

    def test_unanswered_enable_never_rolls_back_automatically(self):
        trial = self.trial
        trial.freeze()
        trial.boot()
        (trial.run / "enable-intent").touch()
        with self.assertRaisesRegex(ValueError, "operator"):
            return_before_enable(trial)
        self.assertTrue(pipe_present(trial.pilot.pipe))
        self.assertFalse(pipe_present(trial.old.pipe))
        self.assertFalse((trial.run / "drain").exists())
        self.assertFalse(self.calls("session/prompt"))

    def test_return_before_user_enable_after_bad_catalog(self):
        trial = self.trial
        trial.freeze()
        trial.boot()
        # The editor has read only the first tab. Attach must be impossible.
        reader = self.private_editor()
        reader.call("session/list", {})
        reader.resume(self.pair.first, self.pair.cwd1)
        with self.assertRaises(ValueError):
            trial.attach()
        reader.resume(self.pair.second, self.pair.cwd2)
        # Replacing the tools without a confirmed final background list faults the pair.
        (self.fixture / "peer-refresh").write_text("missing")
        with self.assertRaises(ValueError):
            trial.attach()
        self.assertFalse((trial.run / "enabled").exists())
        self.assertFalse(self.calls("session/prompt"))
        trial.drain()
        self.assertEqual(reader.tool.wait(timeout=15), 0)
        self.release(reader)
        trial.retire()
        trial.restore()
        self.assertFalse(self.calls("session/prompt"))
        self.assertFalse(self.calls("session/cancel"))

    def test_backup_change_blocks_start_of_either_writer(self):
        trial = self.trial
        trial.freeze()
        (trial.copy / "unexpected").touch()
        with self.assertRaisesRegex(ValueError, "membership"):
            trial.restore()
        with self.assertRaisesRegex(ValueError, "membership"):
            trial.boot()
        self.assertFalse(pipe_present(trial.old.pipe))
        self.assertFalse(pipe_present(trial.pilot.pipe))
        self.assertFalse(self.calls("session/prompt"))

    def test_original_options_and_stops_are_not_normalized(self):
        marker = self.old.data / "maintenance.json"
        write_json(marker, {"stoppedAll": False, "agents": [ADAPTER]})
        with self.assertRaisesRegex(ValueError, "maintenance"):
            self.trial.freeze()
        self.assertIsNone(self.child.poll())
        self.assertFalse(self.calls("session/prompt"))
        self.assertEqual(read_json(marker)["agents"], [ADAPTER])

    def test_checked_return_requires_the_original_controller_to_exit(self):
        from native_cutover_setup import stage_checked_return

        trial = self.trial
        logs = trial.old.data / "logs"
        logs.mkdir(exist_ok=True)
        trial.freeze()
        # The isolated service and both subscriptions belong to a real, separate console
        # substitute. No operator TTY, desktop, real session or installed pipe is used.
        controller_code = """
import os, sys
from pathlib import Path
assert os.environ["GORYNYCH_TEST_REQUIRE_ISOLATION"] == "1"
sys.path.insert(0,sys.argv[1])
from native_cutover import Trial, retire_after_disconnect
t = Trial(Path(sys.argv[2]), env=os.environ.copy())
assert t.run.parent == Path(os.environ["GORYNYCH_TEST_NATIVE_FIXTURE"]).parent
try:
    t.boot()
    print('{"step": "open"}', flush=True)
    if input() == "attach":
        t.attach()
        t.enable()
        print('{"step": "ready"}', flush=True)
        if input() == "back":
            t.drain()
            retire_after_disconnect(t)
            print('{"step": "retired"}', flush=True)
            input()
finally:
    if t.coordinator:
        t.coordinator.release()
"""
        with subprocess.Popen([sys.executable, "-I", "-B", "-c", controller_code,
                               str(Path(__file__).resolve().parent), str(trial.run)],
                              env=self.env, cwd=self.box, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, creationflags=NO_WINDOW) as control:
            def send(command):
                control.stdin.write((command + "\n").encode())
                control.stdin.flush()

            try:
                self.assertEqual(read_line(control.stdout, 40)["step"], "open")
                reader = self.private_editor()
                for root, cwd in trial.pair.roots.items():
                    reader.resume(root, cwd)
                send("attach")
                self.assertEqual(read_line(control.stdout, 45)["step"], "ready")
                stage_checked_return(trial)
                self.assertTrue((trial.run / "Return-Checked.cmd").is_file())
                with self.assertRaisesRegex(ValueError, "let the controller exit"):
                    trial.checked_return()
                self.assertFalse(pipe_present(trial.old.pipe))
                self.assertTrue(pipe_present(trial.pilot.pipe))
                from datetime import datetime
                stamp = datetime.now()
                host = identities(trial.current())[1][0]
                (logs / stamp.strftime("outside-%Y%m%d.log")).write_bytes(
                    (stamp.isoformat(" ", timespec="milliseconds") +
                     f" INF pid 523, pipe {trial.old.pipe}, folder {trial.pair.cwd2}: inside Gorynych, no tools "
                     f"(Gorynych.Service.exe {host} is an ancestor; ancestors: codex.exe 193 < node.exe 167 "
                     f"< Gorynych.Service.exe {host})\r\n").encode())
                send("back")
                self.assertEqual(read_line(control.stdout, 45)["step"], "retired")
                self.release(reader)
                with self.assertRaisesRegex(ValueError, "let the controller exit"):
                    trial.checked_return()
                self.assertFalse(pipe_present(trial.old.pipe))
                send("exit")
                self.assertEqual(control.wait(timeout=20), 0)
            except ValueError:
                if control.poll() is not None:
                    self.fail(control.stderr.read().decode(errors="replace")[-1200:])
                raise
            finally:
                control.stdin.close()
        package = trial.run / "checked-return" / "native_cutover_store.py"
        original = package.read_bytes()
        package.write_bytes(original + b"\n")
        with self.assertRaisesRegex(ValueError, "package"):
            trial.checked_return()
        self.assertFalse(pipe_present(trial.old.pipe))
        package.write_bytes(original)
        self.assertFalse(pipe_present(trial.pilot.pipe))
        trial.checked_return()
        self.assertTrue(pipe_present(trial.old.pipe))
        self.assertEqual(read_json(trial.run / "returned.json")["outside"]["records"], 1)
        self.assertFalse(self.calls("session/prompt"))
        self.assertFalse(self.calls("session/cancel"))

    def test_manual_staging_uses_the_copied_controller(self):
        packaged = self.stage_copy()
        directory = packaged.run
        self.assertTrue(packaged.bridge.is_relative_to(directory))
        for filename in ("Start-Pilot.cmd", "Check.cmd", "Return.cmd"):
            self.assertTrue((directory / filename).is_file())
        args = [sys.executable, "-I", "-B", "-u", str(directory / "bin/native_cutover.py")]
        check = subprocess.run([*args, "check", str(directory)], cwd=self.box,
                               stdin=subprocess.DEVNULL, capture_output=True, timeout=30, creationflags=NO_WINDOW)
        self.assertEqual(check.returncode, 0)
        switch = subprocess.run([*args, "switch", str(directory)], cwd=self.box,
                                stdin=subprocess.DEVNULL, capture_output=True, timeout=30, creationflags=NO_WINDOW)
        self.assertEqual(switch.returncode, 2)
        self.assertIn(b"separate local console", switch.stdout)
        self.assertIsNone(self.child.poll())
        self.assertFalse((directory / "stop-intent.json").exists())
        self.assertFalse(pipe_present(packaged.pilot.pipe))
        self.assertFalse(self.calls("session/prompt"))
