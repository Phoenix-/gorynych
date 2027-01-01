"""Exercise an expired pilot receipt with private synthetic roots on Windows."""

from contextlib import ExitStack
from hashlib import sha256
import json
from multiprocessing.connection import Listener
from pathlib import Path
import queue
import re
import threading
import time
from unittest.mock import patch
import uuid

import native_daily_trial as retirement
from native_cutover_process import read_line
from native_cutover_store import digest, read_json
import test_native_cutover_process as old


class FixtureTools:
    """Connect only to tool declarations made by this fixture's own service."""

    def __init__(self, case, *, daily=None):
        self.case = case
        self.stand = stand = case.stand
        case.assertEqual(stand.env["GORYNYCH_TEST_REQUIRE_ISOLATION"], "1")
        case.assertTrue(stand.fixture.is_relative_to(case.parent) and stand.trial.pilot.exe.is_relative_to(case.parent))
        self.exe = stand.trial.pilot.exe
        self.prefix = "gyn207-tools-"
        if daily is not None:
            case.assertEqual(daily, stand.old)
            case.assertTrue(daily.exe.is_relative_to(case.parent) and daily.pipe.startswith("gyn207-old-"))
            case.assertEqual(digest(daily.exe), digest(case.new))
            self.exe = daily.exe
            self.prefix = "gyn-native-peers-"
        # NativeProcessPilot writes its own tool declarations to an ephemeral
        # channel on request. Only the two random roots of this fixture qualify.
        self.pending = queue.Queue()
        key = uuid.uuid4().hex
        listener = Listener(r"\\.\pipe\pair-" + key, "AF_PIPE")
        case.addCleanup(listener.close)
        (stand.fixture / "pair-observer").write_text(key, encoding="ascii")

        def collect():
            try:
                for _ in stand.pair.roots:
                    with listener.accept() as client:
                        row = bytearray()
                        while not row.endswith(b"\n"):
                            row.extend(client.recv_bytes(8192))
                            if len(row) > 8192:
                                raise AssertionError("Unexpected server declaration size")
                        self.pending.put(json.loads(row))
            except Exception:
                self.pending.put(None)

        threading.Thread(target=collect, daemon=True).start()

    def tools(self, stack):
        stand, case = self.stand, self.case
        declarations = {}
        for _ in stand.pair.roots:
            item = self.pending.get(timeout=12)
            case.assertIsNotNone(item)
            declarations[item["root"]] = item["server"]
        case.assertEqual(set(declarations), set(stand.pair.roots))
        inbox = None
        tools = {}
        for root, server in declarations.items():
            case.assertEqual(server["type"], "stdio")
            case.assertEqual(Path(server["command"]), self.exe)
            args = server["args"]
            if not (len(args) == 5 and args[0:2] == ["peers", "--pipe"] and args[3] == "--token"
                    and re.fullmatch(self.prefix + r"[a-f0-9]{32}", args[2])
                    and re.fullmatch(r"[a-f0-9]{32}", args[4]) and inbox in (None, args[2])):
                raise AssertionError("Wrong pilot tool start")
            inbox = args[2]
            client = old.Editor([str(self.exe), *args], stand.box, stand.env)
            stack.callback(client.close)
            client.call("initialize", dict(protocolVersion="2025-11-25", capabilities={},
                                           clientInfo=dict(name="offline-rehearsal", version="1")))
            client.tool.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}\n')
            client.tool.stdin.flush()
            tools[root] = client
        return tools

    def send(self, client, name, *, expected=None, **args):
        reply = client.call("tools/call", {"name": name, "arguments": args})
        self.case.assertFalse(reply.get("isError"), name)
        result = json.loads(reply["content"][0]["text"])
        self.case.assertEqual(result["status"], "accepted")
        self.case.assertEqual(result["delivery"], expected or args["delivery"])
        return result["messageId"]

    def wait(self, condition, message, seconds=15):
        limit = time.monotonic() + seconds
        while not condition():
            if time.monotonic() >= limit:
                self.case.fail(message)
            time.sleep(.1)


class LateSteer(FixtureTools):
    """Hold only a fake adapter write beyond the old coordinator's two minute limit."""

    def simulate(self, tabs, control, trial):
        case, stand = self.case, self.stand
        a, b = stand.pair.roots

        def state():
            control.stdin.write(b"status\n")
            control.stdin.flush()
            return read_line(control.stdout, 12)

        with ExitStack() as stack:
            tools = self.tools(stack)
            initial = self.send(tools[a], "send_message", session_id=b, text="first", delivery="queue")
            tabs.wait_text(b, "Blue reply 2")
            self.wait(lambda: state()["delivered"] == 1, "Missing first delivery")
            (stand.fixture / "await-cancel").write_text(a)
            (stand.fixture / "compacting").touch()
            tabs.call("session/prompt", dict(sessionId=a, prompt=[dict(type="text", text="manual start")]))
            self.wait(lambda: state()["roots"][0]["activity"] == "running", "Missing active turn")
            started = time.monotonic()
            late = self.send(tools[b], "reply_message", message_id=initial, text="delayed", delivery="steer")

        try:
            self.wait(lambda: (stand.fixture / "paused").is_file(), "Fake adapter did not pause")
            time.sleep(118)
            self.wait(lambda: state()["state"] == "faulted", "Expected the original timeout", 28)
            elapsed = time.monotonic() - started
            case.assertGreaterEqual(elapsed, 119)
            status = state()
            case.assertEqual([status[k] for k in ("attached", "pending", "uncertain", "delivered")], [0, 0, 1, 1])
            print(f"Pilot expired at {elapsed:.2f} seconds with one unresolved attempt", flush=True)
        finally:
            (stand.fixture / "release").touch()
        while not any(r[0] == "agent" and r[2].startswith("received ") for r in tabs.transcript(a)):
            tabs.receive()
        [(role, key, text)] = [r for r in tabs.transcript(a) if r[0] == "user" and late in r[2]]
        case.assertEqual(role, "user")
        case.assertEqual(len(stand.calls("_session/steering")), 1)
        case.assertEqual(len(stand.calls("session/prompt")), 2)
        case.assertFalse(stand.calls("session/cancel"))
        case.assertIn("delayed", text)
        self.wait(lambda: trial.current()["clients"] == 2, "Old readers remained attached")
        # Model only the Codex container around the actual input observed on
        # the editor bridge. The ledger, actor IDs and full envelope are real.
        history = stand.box / "synthetic"
        month = history / "2026/10/09"
        month.mkdir(parents=True)
        rows = [dict(type="session_meta", payload=dict(id=a)),
                dict(type="response_item", payload=dict(type="message", role="user", id=key,
                     content=[dict(type="input_text", text=text)]))]
        (month / f"rollout-{a}.jsonl").write_text("".join(json.dumps(r) + "\n" for r in rows), encoding="utf-8")
        case.proof.update(delivered=1, letter=late, reply=initial, recipient=a,
                          mail=digest(trial.mail / "gorynych.db"), envelope=sha256(text.encode()).hexdigest())
        return history

    def retire(self, tabs, control, trial):
        case, stand = self.case, self.stand
        history = self.simulate(tabs, control, trial)
        scratch = stand.box / "retirement"
        scratch.mkdir()
        mailbox = retirement.review_mail
        inspect = retirement.inspect_trial

        def respond(prompt):
            if "SWITCH" in prompt:
                case.assertFalse((trial.run / "drain").exists())
                return "SWITCH"
            case.assertIn("exited", prompt)
            case.assertTrue((trial.run / "drain").is_file())
            case.assertTrue((scratch / "admission.json").is_file())
            tabs.call("session/prompt", dict(sessionId=stand.pair.first,
                      prompt=[dict(type="text", text="after fence")]), reject=True)
            stand.release(tabs)
            control.stdin.write(b"disconnect\n")
            control.stdin.flush()
            case.assertEqual(control.wait(timeout=30), 0)
            return ""

        with (patch.object(retirement, "operator_only"),
              patch.object(retirement, "inspect_trial", side_effect=lambda r, p: inspect(r, p, stand.env)),
              patch.object(retirement, "review_mail", side_effect=lambda t, p, s: mailbox(t, p, s, history=history)),
              patch("builtins.input", side_effect=respond) as ui):
            retirement.retire_pair(trial.run, case.proof, scratch)
            # Retrying after the operator pause must verify the record. It
            # must neither contact the stopped service nor ask a second time.
            retired = digest(trial.run / "retired.json")
            retirement.retire_pair(trial.run, case.proof, scratch)
            case.assertEqual(digest(trial.run / "retired.json"), retired)
            case.assertEqual(ui.call_count, 2)
        receipt = read_json(trial.run / "disconnected.json")
        case.assertEqual([receipt[k] for k in ("delivered", "unconfirmed", "inHistory", "held")],
                         [1, 1, 1, [None, None]])
        case.assertEqual(digest(trial.mail / "gorynych.db"), case.proof["mail"])
        case.assertEqual(len(stand.calls("session/prompt")), 2)
