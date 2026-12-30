"""Two ordinary ACP processes exchange corrections across a native handoff."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import os
import time

from native_cutover_process import identities, quiet, status, wait_down, command
from native_cutover_store import digest
import test_native_cutover_process as old
from test_native_daily_fault import FixtureTools


class AutomaticPair(FixtureTools):
    def __init__(self, case, job):
        super().__init__(case, daily=job.target)
        self.job = job
        self.env = os.environ.copy()
        self.target = job.target
        self.editors = {}

    def connected(self, stack, expected):
        for root, cwd in self.stand.pair.roots.items():
            editor = old.Editor([*self.target.command("acp"), "--agent", "codex-acp"], self.stand.box, self.env)
            self.stand.editors.append(editor)
            stack.callback(self.stand.release, editor)
            session = editor.initialize()["capabilities"]["session"]
            self.case.assertIsNone(session.get("mcp"))
            self.case.assertIsNone(session.get("delete"))
            editor.resume(root, cwd)
            self.editors[root] = editor
            history = editor.transcript(root, before_marker=True)
            self.case.assertEqual(history, expected[root])
        self.until_quiet(2)
        return self.tools(stack)

    def until_quiet(self, count):
        def idle():
            state = status(self.target, self.env)
            peers = state["_meta"]["gorynych/nativeSessions"]
            self.case.assertEqual(state["build"], self.job.plan["build"])
            self.case.assertEqual(peers["peers"], "on")
            self.case.assertEqual([peers[k] for k in ("uncertain", "rejected", "held")], [0, 0, 0])
            return (peers["openings"] == count and peers["pending"] == peers["inFlight"] == 0
                    and all(s["state"] == "idle" and not s["turnRunning"] for s in state["sessionDetails"])
                    and state["clients"] == count + 1)

        self.wait(idle, "Missing quiet publication on the installed fixture")

    def human_turns(self):
        marker = self.stand.fixture / "await-cancel"
        for root, editor in self.editors.items():
            marker.write_text(root)
            answer = editor.call("session/prompt", dict(
                sessionId=root, prompt=[dict(type="text", text="manual start")]))
            self.case.assertTrue(answer["messageId"])
        marker.write_text("")

        def active():
            facts = status(self.target, self.env)
            return {r["sessionId"] for r in facts["sessionDetails"] if r["state"] == "running"} == set(self.editors)
        self.wait(active, "Both human turns must be running")

    def receive(self, source, target, key, text, *, reply_to=None):
        editor = self.editors[target]
        address = f"[Message · from session_id {source} · message_id {key}"
        if reply_to:
            address += " · reply_to " + reply_to
        expected = address + "]\n" + text + "\n\n"
        limit = time.monotonic() + 40
        while time.monotonic() < limit:
            rows = editor.transcript(target)
            found = [i for i, (role, _, body) in enumerate(rows) if role == "user" and body.startswith(expected)]
            if found and any(row[0] == "agent" for row in rows[found[0]+1:]):
                self.case.assertEqual(len(found), 1)
                return
            editor.receive()
        self.case.fail("Missing linked input or its native answer")

    def both(self, tools, prior=None):
        self.human_turns()
        a, b = self.stand.pair.roots
        routes = [(a, b), (b, a)]

        def send(source, target):
            if prior is not None:
                # The normal reply tool omits delivery. The active target
                # decides between an insertion and an ordinary queued turn.
                return self.send(tools[source], "reply_message", message_id=prior[target],
                                 text="same response", expected="steer")
            return self.send(tools[source], "send_message", session_id=target,
                             text="same correction", delivery="steer")

        with ThreadPoolExecutor(max_workers=2) as pool:
            sent = {src: pool.submit(send, src, dst) for src, dst in routes}
            ids = {src: task.result(timeout=45) for src, task in sent.items()}
        self.case.assertNotEqual(ids[a], ids[b])
        for src, dst in routes:
            self.receive(src, dst, ids[src], "same response" if prior else "same correction",
                         reply_to=prior[dst] if prior else None)
        self.until_quiet(2)
        return ids

    def close_service(self):
        self.until_quiet(0)
        facts = status(self.target, self.env)
        quiet(facts)
        self.assert_lab()
        owned = identities(facts, descendants=True)
        command([str(self.exe), "shutdown", "--pipe", self.target.pipe], self.env)
        wait_down(self.target, owned)
        self.job.guard()
        return owned[0]

    def assert_lab(self):
        self.case.assertTrue(self.target.pipe.startswith("gyn207-old-"))
        self.case.assertEqual(self.env["GORYNYCH_TEST_REQUIRE_ISOLATION"], "1")
        self.case.assertTrue(self.exe.is_relative_to(self.case.parent))
        self.case.assertTrue(self.target.data.is_relative_to(self.stand.box))
        self.case.assertEqual(digest(self.exe), digest(self.case.new))

    def exercise(self):
        self.assert_lab()
        a, b = self.stand.pair.roots
        # Compare the native user and agent rows to the same pilot topics.
        original = self.case.before
        first = len(self.stand.calls("session/resume"))
        with ExitStack() as stack:
            tools = self.connected(stack, original)
            correction = self.both(tools)
            replies = self.both(tools, correction)
            history = {root: reader.transcript(root) for root, reader in self.editors.items()}
            self.case.assertEqual(len(self.stand.calls("session/resume")) - first, 2)
        before = self.close_service()
        # Opening the first ordinary bridge starts the service from its
        # existing settings. No operator console, pin or direct reader.
        fresh = AutomaticPair(self.case, self.job)
        with ExitStack() as stack:
            tools = fresh.connected(stack, history)
            self.case.assertNotEqual(identities(status(self.target, self.env))[0], before)
            self.case.assertEqual(len(self.stand.calls("session/resume")) - first, 4)
            self.case.assertEqual(len(self.stand.calls("session/prompt")), 4)
            self.case.assertEqual(len(self.stand.calls("_session/steering")), 4)
            link = fresh.send(tools[b], "reply_message", message_id=replies[a],
                              text="normal answer after restart", expected="queue")
            fresh.receive(b, a, link, "normal answer after restart", reply_to=replies[a])
            fresh.until_quiet(2)
        fresh.until_quiet(0)
        self.case.assertEqual(len(self.stand.calls("session/resume")) - first, 4)
        print("Two busy editors, four Steers, four opens and a linked answer after cold start", flush=True)
