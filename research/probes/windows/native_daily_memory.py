"""One read-only Windows memory sample for the installed editor and native session stack."""

import argparse
import json
import os
from pathlib import Path
import sys

if __name__ == "__main__" and sys.flags.isolated:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from native_cutover_process import Endpoint, command, status
from native_cutover_store import now
from native_daily_operator import references
from native_daily_stage import ENTRY
from native_switch_review import require


# Query selected columns only. Command lines can contain peer credentials.
SAMPLE = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$filter = "Name='Zed.exe' or Name='Gorynych.Service.exe' or Name='node.exe' or Name='codex.exe' or Name='claude.exe'"
$fields = 'ProcessId','ParentProcessId','CreationDate','ExecutablePath','PrivatePageCount','WorkingSetSize'
$rows = @(Get-CimInstance Win32_Process -Filter $filter -Property $fields | ForEach-Object {
    if ($_.ExecutablePath -and $_.CreationDate) {
        [pscustomobject]@{
            pid = $_.ProcessId
            parent = $_.ParentProcessId
            start = $_.CreationDate.ToUniversalTime().ToString('o')
            path = $_.ExecutablePath
            privateBytes = $_.PrivatePageCount
            workingSetBytes = $_.WorkingSetSize
        }
    }
})
$version = if (Test-Path -LiteralPath $env:GORYNYCH_DAILY_EDITOR -PathType Leaf) {
    (Get-Item -LiteralPath $env:GORYNYCH_DAILY_EDITOR).VersionInfo.ProductVersion
}
$m = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory -Property CommittedBytes,CommitLimit,AvailableBytes
[pscustomobject]@{
    rows = $rows
    editorVersionOnDisk = $version
    committed = $m.CommittedBytes
    limit = $m.CommitLimit
    available = $m.AvailableBytes
} | ConvertTo-Json -Compress -Depth 3
"""


def hosts(state):
    active = {}
    for agent in state["agents"]:
        for host in agent["hosts"]:
            pid = host["processId"]
            require(pid not in active and pid != state["processId"], "Ambiguous service or host process")
            active[pid] = agent["name"]
    return active


def measure(sample, state, service, editor):
    """Use one process table. A reused PID is not a valid parent for an older process."""
    rows = {r["pid"]: r for r in sample["rows"]}
    require(len(rows) == len(sample["rows"]), "Process table changed during sampling")
    roles = {}
    for pid, row in rows.items():
        path = Path(row["path"])
        if path == editor:
            roles[pid] = ("editor", None)
        elif path == service:
            roles[pid] = ("helper", None)

    active = hosts(state)
    for pid in [state["processId"], *active]:
        require(roles.get(pid) == ("helper", None), "Service or host changed during sampling")
        roles[pid] = ("host", active[pid]) if pid in active else ("service", None)

    # Each native host starts a Node adapter. Only its direct harness belongs here.
    # Tools invoked by a model (including this measurement) must not inflate the totals.
    for role, parent_role, names in [
        ("adapter", "host", {"node.exe"}),
        ("harness", "adapter", {"codex.exe", "claude.exe", "node.exe"}),
    ]:
        for pid, row in rows.items():
            parent = row["parent"]
            parent_kind, agent = roles.get(parent, (None, None))
            if (parent_kind == parent_role and row["start"] >= rows[parent]["start"]
                    and Path(row["path"]).name.lower() in names):
                roles[pid] = (role, agent)

    processes = []
    for pid, (role, agent) in sorted(roles.items()):
        row = rows[pid]
        for field in ("privateBytes", "workingSetBytes"):
            require(type(row[field]) is int and row[field] >= 0, "Missing process counters")
        processes.append(dict(pid=pid, role=role, agent=agent, started=row["start"],
                              privateBytes=row["privateBytes"], workingSetBytes=row["workingSetBytes"]))
    for field in ("committed", "limit", "available"):
        require(type(sample[field]) is int and sample[field] >= 0, "Missing system memory counters")
    system = dict(committedBytes=sample["committed"], commitLimitBytes=sample["limit"],
                  availablePhysicalBytes=sample["available"], commitHeadroomBytes=sample["limit"] - sample["committed"])
    return dict(utc=now(), system=system, serviceBuild=state["build"],
                editorVersionOnDisk=sample.get("editorVersionOnDisk"), processes=processes)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pipe", required=True, help="Pipe of the running installed service")
    args = parser.parse_args()
    require(os.name == "nt", "Windows required")
    live, _, editor = references(Path(os.environ["LOCALAPPDATA"]), Path(os.environ["APPDATA"]))
    endpoint = Endpoint(live["program"] / ENTRY, args.pipe, live["data"])
    before = status(endpoint, os.environ)
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    data = command([str(powershell), "-NoProfile", "-NonInteractive", "-Command", SAMPLE],
                   dict(os.environ, GORYNYCH_DAILY_EDITOR=str(editor)), capture=True, timeout=30)
    after = status(endpoint, os.environ, expected_pid=before["processId"])
    require(before["build"] == after["build"] and hosts(before) == hosts(after),
            "Service or host set changed. Take another sample.")
    print(json.dumps(measure(json.loads(data.decode("utf-8-sig")), after, endpoint.exe, editor)))


if __name__ == "__main__":
    main()
