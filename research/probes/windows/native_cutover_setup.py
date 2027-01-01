"""Stage the manual controller under an already private directory. No restart, session open or settings edit."""

import argparse
import os
from pathlib import Path
import shutil
import sys
import uuid

from native_cutover import Trial, options
from native_cutover_process import Endpoint, Pair, alive, host_pids, process_key, status
from native_cutover_store import (absolute_directory, copy_leaf, digest, now, ordinary,
                                   precheck, read_json, separate, tree, write_json)
from native_switch_review import require

PROGRAMS = ("native_switch_review", "native_cutover_store", "native_cutover_process",
            "native_cutover_bridge", "native_cutover")


def stage_file(src, dst):
    data, stable = copy_leaf(src, dst)
    require(stable and data["sha256"] == digest(src), "Input changed during staging")
    return data["sha256"]


def stage_package(src, dst):
    absolute_directory(src)
    names, dirs = tree(src)
    dst.mkdir()
    for folder in dirs:
        (dst / folder).mkdir()
    return {str(dst / name): stage_file(src / name, dst / name) for name in names}


def windows_launcher(action, interpreter, run):
    require(action in ("check", "switch", "restore", "finish") and interpreter.is_absolute()
            and not any(k in str(interpreter) for k in ('"', "%", "!", "\n", "\r")), "Unsupported command path")
    name = {"check": "Check", "switch": "Start-Pilot", "restore": "Return", "finish": "Return-Checked"}[action]
    folder = "checked-return" if action == "finish" else "bin"
    # The user starts this from Explorer after the agent turns exit, outside
    # their process tree. Nothing runs on login or at a scheduled time.
    line = f'"{interpreter}" -I -B -u "%~dp0{folder}\\native_cutover.py" {action} "%~dp0."'
    script = ("@echo off\r\nsetlocal DisableDelayedExpansion\r\ntitle Gorynych 207\r\n"
              + line + "\r\nset result=%errorlevel%\r\npause\r\nexit /b %result%\r\n")
    with (run / (name + ".cmd")).open("xb") as file:
        file.write(script.encode("ascii"))


def stage_checked_return(trial):
    """Add an operator-only return path alongside a live, unmodified first-generation package."""
    trial.verify()
    run = trial.run
    bridge = read_json(run / "bridge.json")
    trial.instance = read_json(run / "instance.json")
    require(alive(bridge["controller"]) and alive(bridge["coordinator"])
            and trial.instance == bridge["instance"] and (run / "enabled").is_file()
            and not (run / "drain").exists(), "Expected an active pilot generation")
    current = trial.current()
    hosts = host_pids(current)
    require(len(hosts) == 1 and {s["sessionId"] for s in current["sessionDetails"]} == set(trial.pair.roots),
            "Expected the selected pair on one host")
    host = process_key(hosts[0])
    require(host, "Pilot host changed")
    files = {name: digest(run / name) for name in (
        "plan.json", "backup.json", "guard.json", "inventory.json", "stop-intent.json",
        "launch-intent.json", "bridge.json", "instance.json", "enabled", "enable-intent")}
    folder = run / "checked-return"
    folder.mkdir()
    for name in PROGRAMS:
        module = Path(__file__).with_name(name + ".py")
        files["checked-return/" + module.name] = stage_file(module, folder / module.name)
    require(alive(host) and alive(bridge["controller"]), "Pilot changed during staging")
    write_json(folder / "verification.json", dict(host=host, files=files))
    windows_launcher("finish", Path(sys.executable), run)


def stage(run, previous, old_pid, pair, service, coordinator, entry, zed, *, old_sha, service_sha,
          coord_sha, entry_sha, zed_sha):
    pair.validate()
    separate(previous.data, run)
    require(run.is_absolute() and not run.exists() and old_pid > 0 and not os.environ.get("GORYNYCH_TEST_REQUIRE_ISOLATION"),
            "Expected an unused private directory and a running source")
    for path, fingerprint in ((previous.exe, old_sha), (service, service_sha), (coordinator, coord_sha),
                              (entry, entry_sha), (zed, zed_sha)):
        require(path.is_absolute() and digest(path) == fingerprint.lower(), "Source fingerprint mismatch")
    require(service.name == "Gorynych.Service.exe" and coordinator.name == "Gorynych.PilotPair.exe"
            and service_sha.lower() != old_sha.lower(), "Wrong packages")
    original = process_key(old_pid)
    state = status(previous, os.environ, old_pid)
    require(original and state["build"] and not state["maintenance"]["stoppedAll"]
            and not state["maintenance"]["stoppedAgents"] and not state["maintenance"]["stopInProgress"]
            and not (previous.data / "maintenance.json").exists(), "Do not replace a maintenance stop")
    run.mkdir()
    files = {}
    code = run / "bin"
    code.mkdir()
    for name in PROGRAMS:
        module = Path(__file__).with_name(name + ".py")
        files[str(code / module.name)] = stage_file(module, code / module.name)
    files.update(stage_package(coordinator.parent, run / "pair"))
    require(files[str(run / "pair" / coordinator.name)] == coord_sha.lower(), "Coordinator changed")
    target = run / "pilot" / service.name
    target.parent.mkdir()
    files[str(target)] = stage_file(service, target)
    require(files[str(target)] == service_sha.lower(), "Pilot changed")
    for path in (zed, Path(sys.executable)):
        ordinary(path)
        files[str(path)] = digest(path)
    nonce = uuid.uuid4().hex
    require(files[str(zed)] == zed_sha.lower(), "Editor changed")
    plan = dict(created=now(), machine=os.environ["COMPUTERNAME"], original=original,
                previous=str(previous.exe), originalPipe=previous.pipe, originalData=str(previous.data),
                oldHash=old_sha.lower(), originalBuild=state["build"], options=options(previous.data),
                run=str(run), nonce=nonce, pipe="gyn207-" + nonce, service=str(target),
                serviceHash=service_sha.lower(), coordinator=str(run / "pair" / coordinator.name),
                entry=str(entry), entryHash=entry_sha.lower(), zed=str(zed), bridge=str(code / "native_cutover_bridge.py"),
                first=pair.first, second=pair.second, cwd1=str(pair.cwd1), cwd2=str(pair.cwd2),
                files=files, reserve=2 * sum((previous.data / f).stat().st_size for f in tree(previous.data)[0]))
    write_json(run / "plan.json", plan)
    trial = Trial(run)
    trial.check(exclusive=False)
    precheck(previous.data, run / "stage-check", pair.roots)
    require(shutil.disk_usage(run).free >= plan["reserve"], "Insufficient backup room")
    for mode in ("check", "switch", "restore"):
        windows_launcher(mode, Path(sys.executable), run)
    return trial


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ("run", "original", "original-data", "service", "coordinator", "entry", "zed"):
        parser.add_argument("--" + key, required=True, type=Path)
    for key in ("original-pipe", "old-sha", "service-sha", "coord-sha", "entry-sha", "zed-sha"):
        parser.add_argument("--" + key, required=True)
    parser.add_argument("--pid", type=int, required=True)
    parser.add_argument("--root", action="append", required=True)
    parser.add_argument("--cwd", type=Path, action="append", required=True)
    o = parser.parse_args()
    require(len(o.root) == len(o.cwd) == 2, "Expected two root and workspace pairs")
    stage(o.run, Endpoint(o.original, o.original_pipe, o.original_data), o.pid,
          Pair(o.root[0], o.cwd[0], o.root[1], o.cwd[1]), o.service, o.coordinator, o.entry, o.zed,
          old_sha=o.old_sha, service_sha=o.service_sha, coord_sha=o.coord_sha,
          entry_sha=o.entry_sha, zed_sha=o.zed_sha)
    print("Prepared local controller. No pilot started.")


if __name__ == "__main__":
    main()
