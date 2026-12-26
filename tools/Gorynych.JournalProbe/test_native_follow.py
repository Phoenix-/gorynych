"""Run with python tools/Gorynych.JournalProbe/test_native_follow.py."""
import runpy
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


if __name__ == "__main__":
    unittest.main()
