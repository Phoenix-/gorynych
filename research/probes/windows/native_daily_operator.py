"""Manual one-machine #207 switch. Only an operator outside the agent tree may switch or return."""

import argparse
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import sys
import tempfile
import time

if __name__ == "__main__" and sys.flags.isolated:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from native_archive import ARCHIVE, HOLDS, compare, read_catalog, collect
from native_cutover_process import (Endpoint, command, identities, pipe_present, protect_old, quiet,
                                    status, wait_down)
from native_cutover_store import (absolute_directory, digest, now, read_json, verify_return_source,
                                  write_json)
from native_daily_catalog import list_both, require_no_work
from native_daily_layout import Layout
from native_daily_stage import ENTRY, MANIFEST, copy_files, folder_hash, folder_index, settings, validate
from native_daily_trial import (check_views, inspect_trial, operator_only, prior_source, retire_pair, review_mail,
                                verify_retired)
from native_switch_review import require

# Matching just a process name or a task label would not prove identity.
# Only inspect the fixed logon task. Never change it or create a new task.
TASK = r"""
$ErrorActionPreference='Stop'
$task=Get-ScheduledTask -TaskName $env:GYN207_CHECK_TASK
if (@($task).Count -ne 1 -or @($task.Actions).Count -ne 1) {throw 'Unexpected task'}
$action=$task.Actions[0]
[pscustomobject]@{
  command=$action.Execute
  arguments=$action.Arguments
  logon=(@($task.Triggers | Where-Object {$_.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger'}).Count -eq 1)
  enabled=[bool]$task.Settings.Enabled
  ready=([string]$task.State -eq 'Ready')
} | ConvertTo-Json -Compress
"""


def check_task(endpoint):
    exe = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    out = command([str(exe), "-NoProfile", "-NonInteractive", "-Command", TASK],
                  dict(os.environ, GYN207_CHECK_TASK="Gorynych.Service." + endpoint.pipe), capture=True)
    state = json.loads(out.decode("utf-8-sig"))
    require(state["logon"] and state["enabled"] and state["ready"] and Path(state["command"]) == endpoint.exe
            and state["arguments"] == f"--pipe {endpoint.pipe} --data {endpoint.data}",
            "Unexpected logon task. Review it before changing the installation.")


def process_image(kernel, pid):
    import ctypes
    from ctypes import byref, create_unicode_buffer, get_last_error, wintypes
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.QueryFullProcessImageNameW.argtypes = [wintypes.HANDLE, wintypes.DWORD,
                                                  wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
    handle = kernel.OpenProcess(0x1000, False, pid)
    if not handle and get_last_error() == 87:
        return None
    require(handle, "Cannot verify a service process")
    try:
        buf = create_unicode_buffer(32768)
        size = wintypes.DWORD(len(buf))
        require(kernel.QueryFullProcessImageNameW(handle, 0, buf, byref(size)), "Cannot identify active service")
        return Path(buf.value)
    finally:
        kernel.CloseHandle(handle)


def zed_closed(install=None):
    import ctypes
    from ctypes import wintypes

    # Check every desktop conservatively. Never close an application.
    class Entry(ctypes.Structure):
        _fields_ = [("size", wintypes.DWORD), ("usage", wintypes.DWORD), ("pid", wintypes.DWORD),
                    ("heap", ctypes.c_size_t), ("module", wintypes.DWORD), ("threads", wintypes.DWORD),
                    ("parent", wintypes.DWORD), ("priority", wintypes.LONG), ("flags", wintypes.DWORD),
                    ("name", wintypes.WCHAR * 260)]

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateToolhelp32Snapshot.argtypes = [wintypes.DWORD, wintypes.DWORD]
    kernel.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    for next_entry in (kernel.Process32FirstW, kernel.Process32NextW):
        next_entry.argtypes = [wintypes.HANDLE, ctypes.POINTER(Entry)]
    handle = kernel.CreateToolhelp32Snapshot(2, 0)
    require(handle and handle != wintypes.HANDLE(-1).value, "Cannot check for an open Zed")
    try:
        row = Entry(size=ctypes.sizeof(Entry))
        require(kernel.Process32FirstW(handle, ctypes.byref(row)), "Cannot enumerate local processes")
        while True:
            require(row.name.casefold() != "zed.exe", "Close Zed before replacing the channel copy")
            if install and row.name.casefold() in ("gorynych.service.exe", "gorynych.outside.exe"):
                exe = process_image(kernel, row.pid)
                require(not exe or not exe.is_relative_to(install), "A process is using the installed package")
            if not kernel.Process32NextW(handle, ctypes.byref(row)):
                require(ctypes.get_last_error() == 18, "Incomplete process snapshot")
                return
    finally:
        kernel.CloseHandle(handle)


def references(local, roaming):
    return {"program": local / "Programs/Gorynych", "data": local / "Gorynych",
            "channel": local / "Zed/db/0-dev"}, roaming / "Zed/settings.json", local / "Programs/Zed Gorynych/Zed.exe"


def startup_receipt(endpoint, env, catalog, flags, expected_held):
    # A successful switch must demonstrate ordinary bridge startup, full
    # listings, and a quiet, online coordinator. No test message is sent.
    reports = list_both(endpoint, env, set(map(tuple, flags)))
    for agent, (ids, _) in reports.items():
        require(ids >= catalog[agent], "A provider omitted a previously reviewed session")
    for _ in range(50):
        state = status(endpoint, env)
        if state["clients"] == 1:
            break
        time.sleep(.1)
    native = require_no_work(state)
    require(native["held"] == expected_held, "A stop marker is missing")
    return {"time": now(), "build": state["build"], "providers": {a: r[1] for a, r in reports.items()}}


def offline_mail(data, scratch, *, required):
    """Confirm a stopped service has no pending handoff, even after a crash."""
    source = data / HOLDS.parent
    if not os.path.lexists(source):
        require(not required, "The verified coordinator directory is missing")
        return
    absolute_directory(source)
    absolute_directory(scratch)
    ledger = "coordinator.db"

    def snapshot():
        files = {path.name for path in source.iterdir() if path.name.startswith(ledger)}
        require(files <= {ledger, ledger + "-wal", ledger + "-shm"} and
                (ledger in files or not files and not required), "Incomplete coordinator data")
        return {key: digest(source / key) for key in files if key != ledger + "-shm"}

    expected = snapshot()
    if not expected:
        return
    with tempfile.TemporaryDirectory(prefix="closed-mail-", dir=scratch) as dest:
        copy = Path(dest)
        copy_files(source, copy, expected)
        require(snapshot() == expected, "The coordinator is changing")
        # Only the copy reconstructs the WAL index. No content or message
        # body is needed to check the persisted delivery outcomes.
        with closing(sqlite3.connect((copy / ledger).as_uri() + "?mode=ro", uri=True)) as db:
            db.execute("PRAGMA query_only=ON")
            db.execute("PRAGMA trusted_schema=OFF")
            require(db.execute("PRAGMA quick_check").fetchall() == [("ok",)], "Corrupt coordinator image")
            blocked = db.execute("""SELECT 1 FROM mailbox_entries
                WHERE delivered IS NOT 1 OR json_type(payload_json,'$.delivered') IS NOT 'true'
                   OR coalesce(json_extract(payload_json,'$.handoffUncertain'),0) IS NOT 0 LIMIT 1""").fetchone()
            require(blocked is None and not db.execute("SELECT 1 FROM mailbox_assignments LIMIT 1").fetchone(),
                    "Check pending native letters before returning")
        require(snapshot() == expected, "The coordinator changed during review")


def reversible_status(facts, *, first_boot=False):
    quiet(facts)
    peers = facts["_meta"]["gorynych/nativeSessions"]
    if first_boot and not facts["sessionDetails"] and peers["peers"] == "unavailable":
        return  # The separate offline check still applies before moving data.
    require(peers["peers"] == "on" and all(peers[key] == 0 for key in ("pending", "inFlight", "uncertain")),
            "Check pending native letters before returning")


class Handoff:
    def __init__(self, base, expected):
        self.home = absolute_directory(base)
        local = absolute_directory(Path(os.environ["LOCALAPPDATA"]))
        self.run = local / "GorynychPilot207/pair"
        require(self.home.parent == local / "GorynychDaily207", "Unexpected handoff directory")
        live, self.settings, self.zed = references(local, absolute_directory(Path(os.environ["APPDATA"])))
        self.layout = Layout(live, base / "incoming", base / "previous")
        self.paths = live
        self.scratch = absolute_directory(base / "scratch")
        require(digest(base / "plan.json") == expected, "Review the changed handoff plan")
        plan = self.plan = read_json(base / "plan.json")
        require(plan["version"] == 1 and plan["machine"] == os.environ["COMPUTERNAME"]
                and plan["path"] == str(base), "Wrong #207 handoff")
        self.proof = plan["pilot"]
        self.target = Endpoint(live["program"] / ENTRY, plan["pipe"], live["data"])
        self.original = read_json(self.run / "plan.json")
        require(digest(self.run / "plan.json") == self.proof["plan"]
                and Path(self.original["previous"]) == self.target.exe
                and self.original["originalPipe"] == self.target.pipe
                and Path(self.original["originalData"]) == self.target.data, "Unexpected service installation")
        require(folder_index(base / "bin") == plan["programs"]
                and folder_index(base / "catalog") == plan["catalogFiles"]
                and folder_index(base / "seed") == plan["seedFiles"], "Altered handoff tools or reference files")
        self.catalog = read_catalog(base / "catalog")

    def guard(self):
        zed_closed(self.paths["program"])
        require(not pipe_present(self.target.pipe) and not pipe_present(self.original["pipe"]),
                "A service endpoint is still present")

    def verify_inputs(self):
        require(digest(self.zed) == self.plan["zed"] and digest(self.settings) == self.plan["editorSettings"]
                and digest(self.home / "editor-settings.backup") == self.plan["editorSettings"],
                "Editor version or settings changed. Prepare a new comparison.")
        check_task(self.target)
        require(self.layout.position(self.plan["layout"]) == 0, "Review the existing transfer")
        incoming = self.layout.incoming
        validate(incoming / "program", self.plan["service"], manifest_sha=self.plan["manifest"])
        require(folder_index(incoming / "data") == self.plan["newData"]
                and read_json(incoming / "data/settings.json") == settings(self.paths["program"]),
                "Changed candidate configuration")
        require(folder_index(incoming / "channel") == self.plan["editor"]["candidate"]
                and folder_index(self.paths["channel"]) == self.plan["editor"]["source"],
                "The main editor has changed. Rehearse the new database first.")
        require(folder_hash(folder_index(self.paths["program"])) == self.plan["oldInstall"]
                and folder_hash(folder_index(self.home / "original-package")) == self.plan["oldInstall"]
                and digest(self.paths["data"] / "settings.json") == self.plan["oldSettings"],
                "Previous installation, settings or private backup changed")
        compare(self.home / "seed", collect(self.run / "backup", self.home / "catalog"))

    def check(self, *, require_idle):
        self.verify_inputs()
        trial, bridge, host = inspect_trial(self.run, self.proof)
        facts = review_mail(trial, self.proof, self.scratch)
        prior_source(trial, host, now())
        if require_idle:
            check_views(trial, bridge, host)
        return facts

    def switch(self):
        operator_only()
        print("Checking the original, backup, pilot, archive and editor. Keep both tabs idle.", flush=True)
        self.check(require_idle=not (self.scratch / "admission.json").exists())
        retire_pair(self.run, self.proof, self.scratch)
        self.guard()
        # The operator pause can be arbitrarily long. Verify the complete
        # replacement and old settings again before moving either directory.
        self.verify_inputs()
        print("Pilot retired. Switching the preserved folders and checking both providers.", flush=True)
        self.layout.activate(self.plan["layout"], self.guard)
        write_json(self.home / "activated.json", {"time": now()})
        self.start()

    def start(self):
        operator_only()
        require(self.layout.position(self.plan["layout"]) == len(self.layout.operations()),
                "No completed program transfer")
        require(digest(self.target.exe) == self.plan["service"] and
                digest(self.target.exe.parent / MANIFEST) == self.plan["manifest"], "Changed daily service")
        require(not pipe_present(self.original["pipe"]) and not (self.home / "verified.json").exists(),
                "Pilot active or service already verified")
        zed_closed()
        data = read_json(self.home / "seed" / ARCHIVE)
        receipt = startup_receipt(self.target, os.environ.copy(), self.catalog, data["roots"],
                                  len(read_json(self.home / "seed" / HOLDS)["roots"]))
        require(receipt["build"] == self.plan["build"], "Different service generation")
        write_json(self.home / "verified.json", receipt)
        print("Verified both providers and automatic peer tools. Open your usual Zed shortcut.")
        print("Both pilot topics can now be opened in the main profile. Keep the backup.")

    def stop_candidate(self):
        # If a replacement stopped on its own, still check for a surviving
        # adapter host. The offline stop command alone cannot account for one.
        zed_closed()
        require(digest(self.target.exe) == self.plan["service"], "Unexpected installed binary")
        if pipe_present(self.target.pipe):
            current = status(self.target, os.environ)
            require(current["build"] == self.plan["build"], "Unexpected service version")
            reversible_status(current, first_boot=not (self.home / "verified.json").exists())
            owned = identities(current, descendants=True)
            command([*self.target.command("stop"), "--all"], os.environ, timeout=120)
            wait_down(self.target, owned)
            protect_old(self.target)
        self.guard()

    def rollback(self):
        operator_only()
        zed_closed()
        require((self.run / "retired.json").is_file() and not (self.run / "returned.json").exists(),
                "The pilot must be retired and the old installation still stopped")
        require(input("Type RETURN to restore the previous service and data: ").strip() == "RETURN", "Return cancelled")
        layout = self.plan["layout"]
        decision = self.home / "return.json"
        if not decision.is_file():
            installed = self.layout.position(layout) == len(self.layout.operations())
            if installed:
                self.stop_candidate()
            self.guard()
            keep = installed and folder_index(self.paths["channel"]) != self.plan["editor"]["candidate"]
            write_json(decision, {"keepEditor": keep, "at": now()})
        keep = read_json(decision)["keepEditor"]
        require(type(keep) is bool, "Invalid return state")
        self.guard()
        position = self.layout.position(layout, keep_channel=keep)
        new_data = self.layout.incoming / "data"
        if not new_data.exists():
            new_data = self.paths["data"]
        offline_mail(absolute_directory(new_data), self.scratch, required=(self.home / "verified.json").exists())
        old_program = self.layout.saved / "program" if position >= 1 else self.paths["program"]
        old_data = self.layout.saved / "data" if position >= 2 else self.paths["data"]
        require(folder_hash(folder_index(old_program)) == self.plan["oldInstall"], "Changed original installation")
        retired = read_json(self.run / "retired.json")
        verify_return_source(old_data, read_json(self.run / "backup.json"), pipe=self.target.pipe,
                             workspaces=(self.original["cwd1"], self.original["cwd2"]), host=retired["owned"][1][0],
                             started=read_json(self.run / "launch-intent.json")["started"], stopped=retired["stopped"])
        if not keep:
            old_editor = self.layout.saved / "channel" if position >= 3 else self.paths["channel"]
            require(folder_index(old_editor) == self.plan["editor"]["source"], "Changed original editor image")
            if position >= 4:
                require(folder_index(self.paths["channel"]) == self.plan["editor"]["candidate"],
                        "Editor changed during return")
        self.layout.change(layout, 0, self.guard, keep_channel=keep)
        trial, bridge, host = inspect_trial(self.run, self.proof)
        verify_retired(trial, bridge, host)
        check_task(self.target)
        trial.checked_return()
        print("Kept the newer editor channel." if keep else "Restored the original editor channel.")
        print("Both sets of runtime data and the private pilot history are preserved.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("check", "switch", "return", "verify"))
    parser.add_argument("directory", type=Path)
    parser.add_argument("fingerprint")
    args = parser.parse_args()
    try:
        job = Handoff(args.directory.resolve(strict=True), args.fingerprint)
        if args.action == "check":
            print("Checking original package, offline backup, pilot and staged editor snapshot.", flush=True)
            print("Preserved pilot queue:", job.check(require_idle=False))
            print("Files match. Switch also requires both existing pilot tabs to be idle.")
        elif args.action == "switch":
            job.switch()
        elif args.action == "verify":
            job.start()
        else:
            job.rollback()
        return 0
    except (Exception, KeyboardInterrupt) as exc:
        # Never echo application output, native messages or capability arguments.
        reason = str(exc) if type(exc) is ValueError else type(exc).__name__
        print("Paused:", reason[:200], file=sys.stderr)
        print("Keep all directories. Do not retry input or launch another service before reviewing the state.",
              file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
