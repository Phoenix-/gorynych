"""Run with python tools/Gorynych.JournalProbe/test_native_follow.py."""
import runpy
import sqlite3
from contextlib import closing
import unittest
from copy import deepcopy
from pathlib import Path

probe = runpy.run_path(str(Path(__file__).with_name("check-native-follow.py")))


class ExecutionEvidence(unittest.TestCase):
    def setUp(self):
        tool = dict(sessionUpdate="tool_call_update", toolCallId="job", name="exec_command",
                    kind="execute", rawInput=dict(command="shell run", cwd="/work"),
                    content=[dict(type="terminal", terminalId="tty")])
        terminal = dict(sessionUpdate="terminal_update", terminalId="tty")
        start = dict(terminal, command="shell run", cwd="/work")
        end = dict(terminal, exitStatus=dict(exitCode=0, signal=None))
        self.live = [start, dict(tool, status="in_progress"), dict(terminal, command="run"),
                     dict(terminal, exitStatus=dict(exitCode=None, signal=None)),
                     end, dict(sessionUpdate="tool_call_update", toolCallId="job", status="completed")]
        self.resume = deepcopy([start, dict(tool, status="completed"), end])

    def verdict(self):
        return probe["compare_execution"](self.live, self.live, self.resume)

    def test_result_is_independent_of_display_and_patch_history(self):
        self.assertEqual(self.verdict(), ("matched", "different:command"))
        with self.assertRaises(ValueError):
            probe["same"]("history", self.live, self.resume)

    def test_no_inference_from_resume_or_idle(self):
        self.live = self.live[:4] + [dict(sessionUpdate="state_update", state="idle", background=[])]
        self.assertEqual(self.verdict()[0], "unknown")

    def test_missing_or_conflicting_exit(self):
        self.resume.append(self.resume[-1])
        self.assertEqual(self.verdict()[0], "unknown")
        self.resume = self.resume[:2]
        self.assertEqual(self.verdict()[0], "unknown")

    def test_explicit_binding_required(self):
        self.resume[1]["content"][0]["terminalId"] = "elsewhere"
        self.assertEqual(self.verdict()[0], "unknown")

    def test_disagreement(self):
        for index, field, value in [(1, "toolCallId", "other"), (1, "status", "failed"),
                                    (1, "rawInput", dict(command="other", cwd="/work")),
                                    (2, "exitStatus", dict(exitCode=1, signal=None))]:
            with self.subTest(field=field):
                original = self.resume[index][field]
                self.resume[index][field] = value
                self.assertEqual(self.verdict()[0], "different")
                self.resume[index][field] = original


    def test_wire_requires_exact_output_without_a_durable_continuation(self):
        verify = probe["verify_wire"]
        marker = dict(sessionUpdate="replay_complete")
        frames = self.live + [marker, dict(sessionUpdate="state_update", state="idle", background=[])]
        with closing(sqlite3.connect(":memory:")) as db:
            verify(db, frames, frames)
            for faulty in [frames[:-1], frames + [marker], frames[::-1], self.live + frames[-1:]]:
                with self.assertRaises(ValueError):
                    verify(db, frames, faulty)
            db.execute("CREATE TABLE native_continuations (marker INTEGER)")
            verify(db, frames, frames)
            db.execute("INSERT INTO native_continuations VALUES (1)")
            with self.assertRaises(ValueError):
                verify(db, frames, frames)

    def test_next_turn_requires_recall_and_preserves_prior_journal(self):
        def chunk(role, key, text):
            return dict(sessionUpdate=role + "_message_chunk", messageId=key,
                        content=dict(type="text", text=text))

        before = [chunk("user", "steer", "Remember the test word 12345abcde for my next turn.")]
        question = chunk("user", "next", "What was the test word?")
        answer = chunk("agent", "answer", "12345abcde")
        idle = dict(sessionUpdate="state_update", state="idle", stopReason="end_turn")
        live = [question, answer, idle]
        source = [dict(question, messageId="native"), answer, idle]
        journal = before + [question, answer]

        def check(after=journal, wire=live, native=source):
            probe["verify_next"](before, after, native, wire, before)

        check()
        for bad in [journal[1:], journal + [question], before + [dict(question, messageId="other"), answer]]:
            with self.assertRaises(ValueError):
                check(after=bad)
        for bad in [live[:-1], live + live, [question, chunk("agent", "answer", "wrong"), idle],
                    [dict(question, messageId="steer"), answer, idle]]:
            with self.assertRaises(ValueError):
                check(wire=bad)

    def test_joined_race_requires_distinct_inputs_and_matching_fanout(self):
        def chunk(role, key, text):
            return dict(sessionUpdate=role + "_message_chunk", messageId=key,
                        content=dict(type="text", text=text))

        word = "a123456789"
        history = [chunk("user", "s", f"Remember the test word {word} for later.")]
        resume = [dict(history[0], messageId="s-native")]
        running = dict(sessionUpdate="state_update", state="running", background=[])
        idle = dict(running, state="idle", stopReason="end_turn")
        live = [running, chunk("user", "q1", "Recall?"), running, chunk("agent", "a1", word), idle]
        source = [running, dict(live[1], messageId="n1"), *live[3:]]
        final = [running, chunk("user", "q2", "Again?"), running, chunk("agent", "a2", word), idle]
        last = [running, dict(final[1], messageId="n2"), *final[3:]]
        middle = history + live
        after = middle + final

        def check(concurrent=live, native=last, client=final, end=after):
            probe["verify_joined_turns"](history, middle, end, history, resume, source,
                                         live, concurrent, native, client)

        check()
        for bad in [live[:-1], live + live, live[::-1], [dict(live[0], messageId="n1"), *live[1:]]]:
            with self.assertRaises(ValueError):
                check(concurrent=bad)
        for key in ["s-native", "q1", "n1", "a1"]:
            with self.assertRaises(ValueError):
                check(native=[running, dict(last[1], messageId=key), *last[2:]])
        with self.assertRaises(ValueError):
            check(client=live, native=source, end=middle + live)
        with self.assertRaises(ValueError):
            check(end=history + final)
        repeated = [running, dict(live[1], messageId="q2"), *final[2:]]
        with self.assertRaises(ValueError):
            check(client=repeated, native=[running, dict(live[1], messageId="n2"), *last[2:]], end=middle + repeated)
        for bad in [last[1:], [running, last[2], last[1], idle],
                    [*last[:-1], dict(idle, background=[{"type": "terminal"}])]]:
            with self.assertRaises(ValueError):
                check(native=bad)

    def test_isolated_preview(self):
        def message(role, key, *chunks):
            kind = role + "_message"
            return [dict(sessionUpdate=kind, messageId=key, content=[])] + [
                dict(sessionUpdate=kind + "_chunk", messageId=key, content=dict(type="text", text=text))
                for text in chunks]

        start = message("user", "u", "start")
        steer = message("user", "s", "steer")
        end = message("agent", "b", "end")
        history = start + message("agent", "a", "wo", "rk") + self.live[:2] + steer + self.live[2:] + end
        replay = start + message("agent", "a", "work") + steer + self.resume + end
        idle = dict(sessionUpdate="state_update", state="idle", background=[])

        def preview(rows=replay, live=history, tail=None):
            wire = [p for p in live if p["sessionUpdate"] not in ("user_message", "agent_message")]
            return probe["hybrid_preview"](history, history, rows, wire, [idle] if tail is None else tail)

        self.assertEqual(preview(), history + [dict(sessionUpdate="replay_complete"), idle])
        with self.assertRaises(ValueError):
            preview(rows=start + message("agent", "a", "work") + steer + end + self.resume)
        header = dict(sessionUpdate="terminal_update", terminalId="tty")
        active = dict(idle, background=[dict(type="terminal", terminalId="tty")])
        self.assertEqual(preview(live=history + [header, active]), preview())
        for invalid in [[header, idle], [active], [dict(header, terminalId="other"), active],
                        [header, dict(sessionUpdate="usage_update"), active]]:
            with self.assertRaises(ValueError):
                preview(live=history + invalid)
        # A real ID-only patch survives even next to an identical synthetic header.
        history.append(header)
        for states in [[idle], [header, active]]:
            self.assertEqual(preview(live=history + states)[:len(history)], history)
        with self.assertRaises(ValueError):
            preview(live=history[:-1] + [idle])
        history.pop()
        for extra in [steer[0], self.resume[1], dict(sessionUpdate="unknown")]:
            with self.assertRaises(ValueError):
                preview(tail=[extra, idle])
        with self.assertRaises(ValueError):
            preview(live=history + [dict(sessionUpdate="unknown")])
        with self.assertRaises(ValueError):
            preview(live=history[:7] + history[9:10] + history[7:9] + history[10:])
        with self.assertRaises(ValueError):
            preview(rows=replay + [dict(sessionUpdate="terminal_output_chunk")])
        with self.assertRaises(ValueError):
            preview(rows=replay[:-1])
        changed = deepcopy(replay)
        changed[1]["content"]["text"] = "different"
        with self.assertRaises(ValueError):
            preview(rows=changed)
        with self.assertRaises(ValueError):
            preview(tail=[dict(idle, background=[{"terminalId": "tty"}])])


if __name__ == "__main__":
    unittest.main()
