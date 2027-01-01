"""Synthetic process tables. These tests never access the desktop or any service."""

import json
import os
import subprocess
from pathlib import Path
import unittest

from native_daily_memory import SAMPLE, hosts, measure


SERVICE = Path("profile/Programs/Gorynych/Gorynych.Service.exe")
EDITOR = Path("profile/Programs/Zed Gorynych/Zed.exe")


def row(pid, path, parent=0, start=1):
    return dict(pid=pid, parent=parent, path=str(path), start=f"2026-12-30T00:00:{start:02}Z",
                privateBytes=pid * 120, workingSetBytes=pid * 10)


def report(*rows):
    state = dict(processId=1, build="fixture", agents=[dict(name="codex-acp", hosts=[dict(processId=2)])],
                 sessionDetails=[dict(title="do not export")])
    sample = dict(rows=[row(1, SERVICE, start=7), *rows], limit=800, committed=750, available=620,
                  editorVersionOnDisk="1.33.0+dev.fixture")
    return measure(sample, state, SERVICE, EDITOR)


class MemoryTests(unittest.TestCase):
    @unittest.skipUnless(os.name == "nt", "Needs Windows PowerShell")
    def test_collector_parses_in_windows_powershell_without_running_it(self):
        shell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        subprocess.run([str(shell), "-NoProfile", "-NonInteractive", "-Command",
                        "$ErrorActionPreference='Stop'\n[void][scriptblock]::Create([Console]::In.ReadToEnd())"],
                       input=SAMPLE.encode("ascii"), check=True, creationflags=subprocess.CREATE_NO_WINDOW,
                       timeout=20)

    def test_only_installed_programs_and_attached_adapter_chain(self):
        data = report(row(5, "codex.exe", 4), row(2, SERVICE), row(7, SERVICE, 5), row(3, EDITOR),
                      row(9, "test/Zed.exe"), row(10, "test/Gorynych.Service.exe"),
                      row(4, "node.exe", 2), row(6, "node.exe", 5), row(8, "node.exe", 1))
        self.assertEqual([(r["pid"], r["role"]) for r in data["processes"]],
                         [(1, "service"), (2, "host"), (3, "editor"), (4, "adapter"), (5, "harness"), (7, "helper")])
        self.assertEqual(data["processes"][4]["agent"], "codex-acp")
        self.assertNotIn("do not export", json.dumps(data))
        self.assertNotIn("profile", json.dumps(data))

    def test_counts_are_bytes_and_commit_is_distinct_from_physical_availability(self):
        data = report(row(2, SERVICE), row(3, EDITOR))
        self.assertEqual(data["editorVersionOnDisk"], "1.33.0+dev.fixture")
        self.assertEqual(data["system"]["commitHeadroomBytes"], 50)
        self.assertEqual(data["system"]["availablePhysicalBytes"], 620)
        self.assertEqual(data["processes"][2]["privateBytes"], 360)
        self.assertEqual(data["processes"][2]["workingSetBytes"], 30)

    def test_one_host_pid_cannot_identify_two_agents_or_the_service(self):
        for pid in (1, 2):
            with self.subTest(pid=pid), self.assertRaises(ValueError):
                hosts(dict(processId=1, agents=[dict(name="codex-acp", hosts=[dict(processId=2)]),
                                                dict(name="claude-acp", hosts=[dict(processId=pid)])]))

    def test_unavailable_process_and_system_counters_fail_the_sample(self):
        item = row(2, SERVICE)
        item["workingSetBytes"] = None
        with self.assertRaisesRegex(ValueError, "process counters"):
            report(item)
        sample = dict(rows=[row(1, SERVICE)], limit=None, committed=20, available=10)
        state = dict(processId=1, build="fixture", agents=[])
        with self.assertRaisesRegex(ValueError, "system memory counters"):
            measure(sample, state, SERVICE, EDITOR)

    def test_reused_parent_pid_cannot_claim_a_preexisting_process(self):
        data = report(row(2, SERVICE, start=5), row(3, "node.exe", 2, start=2))
        self.assertEqual([r["role"] for r in data["processes"]], ["service", "host"])

    def test_never_report_a_missing_or_mismatched_host_as_zero(self):
        for rows in [[], [row(2, "test/Gorynych.Service.exe")], [row(2, SERVICE), row(2, SERVICE)]]:
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                report(*rows)


if __name__ == "__main__":
    unittest.main()
