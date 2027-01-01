"""Manual, one-generation controller. Use only a reviewed, private pilot plan on this PC."""

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
import uuid

if __name__ == "__main__" and sys.flags.isolated:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from native_cutover_bridge import load_plan
from native_cutover_process import (Coordinator, active_pair, alive, command, identities, isolation,
                                    launch, pipe_present, process_key, protect_old, quiet, quiet_pair,
                                    status, wait_down, wait_ready)
from native_cutover_store import (DB, absolute_directory, digest, eligible, frozen_copy, now, precheck,
                                  read_json, verify_return_source, verify_tree, write_json)
from native_switch_review import require, review

OPTIONS = ("service.json", "service-options.json", "settings.json", "session-defaults.json", "peers.json")


def options(directory):
    return {p: digest(directory / p) for p in OPTIONS if (directory / p).exists()}


def original_clear(facts):
    require(facts["maintenance"]["stoppedAll"] is False and facts["maintenance"]["stoppedAgents"] == [],
            "Preserve the previous stops")
    require(not facts["maintenance"]["stopInProgress"] and not facts["maintenance"]["stoppingAgents"],
            "A stop is in progress")


def connected_views(run, instance, pair):
    selected = set()
    for path in (run / "views").glob("*.json"):
        item = read_json(path)
        if not item["connected"] or not alive(item["reader"]):
            continue
        require(item["service"] == instance and item["inFlight"] == 0, "Editor is changing state")
        for root, current in item["roots"].items():
            require(root in pair.roots and current == {
                "complete": True, "answered": True, "activity": "idle", "background": 0,
            }, "An editor has not completed an idle replay")
            selected.add(root)
    return selected


def editor_settings(bridge, run):
    return {
        "feature_flags": {"acp-beta": "on"},
        "auto_update": False, "telemetry": {"diagnostics": False, "metrics": False},
        "restore_on_startup": "none", "load_direnv": "disabled",
        "title_bar": {"show_onboarding_banner": False},
        "agent": {"threads_sidebar": {"auto_open": True, "position": "left", "default_width": 350},
                  "default_width": 800, "enabled": True},
        "agent_servers": {"Gorynych 207": {
            "type": "custom", "command": sys.executable,
            "args": ["-I", "-B", "-u", str(bridge), str(run)], "auto_import_sessions": True,
        }},
    }


def start_editor(zed, bridge, run, env):
    profile = run / "editor"
    workspace = run / "empty"
    workspace.mkdir()
    config = profile / "config"
    config.mkdir(parents=True)
    write_json(config / "settings.json", editor_settings(bridge, run))
    return subprocess.Popen([zed, "--user-data-dir", profile, "--foreground", workspace],
                            cwd=workspace, env=dict(env, ZED_STATELESS="1"), stdin=subprocess.DEVNULL,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def details(packet):
    if packet is None:
        return "not connected"
    roots = ", ".join(f"{r['activity']} (background {r['background']})" +
                      (" on hold" if r.get("held") else "") for r in packet["roots"])
    return (f"{packet['state']} | readers {packet['attached']} | {roots} | "
            f"pending {packet['pending']}, in flight {packet['inFlight']}, "
            f"uncertain {packet['uncertain']}, delivered {packet['delivered']}")


class Trial:
    def __init__(self, run, env=None):
        self.run = absolute_directory(run)
        self.plan = read_json(self.run / "plan.json")
        self.old, self.pilot, self.pair = load_plan(self.plan)
        self.entry = Path(self.plan["entry"])
        self.bridge = Path(self.plan["bridge"])
        self.mail = self.run / "coordination"
        self.copy = self.run / "backup"
        self.env = env if env is not None else os.environ.copy()
        self.private = isolation(self.env)
        self.coordinator = self.process = self.editor = None
        self.instance = None
        self.stopped = False
        require(self.run == self.pilot.data.parent and not self.old.data.is_relative_to(self.run)
                and not self.run.is_relative_to(self.old.data), "Use a separate pilot folder")
        require(self.plan["machine"] == os.environ["COMPUTERNAME"], "Wrong machine")
        require(self.pilot.pipe == "gyn207-" + uuid.UUID(self.plan["nonce"]).hex, "Wrong pilot pipe")
        require(not self.run.joinpath("returned.json").exists(), "This trial has ended")
        if env is None:
            require(not any(k.startswith("GORYNYCH_TEST_") for k in self.env),
                    "Open a normal local terminal outside any test process")

    def verify(self):
        for path, fingerprint in self.plan["files"].items():
            require(Path(path).is_absolute() and digest(Path(path)) == fingerprint, "Staged file changed")
        require(options(self.old.data) == self.plan["options"], "Original settings changed")
        require(digest(self.old.exe) == self.plan["oldHash"]
                and digest(self.pilot.exe) == self.plan["serviceHash"]
                and digest(self.entry) == self.plan["entryHash"], "Executable changed")
        require(not (self.run / "returned.json").exists(), "Trial already returned")

    def check(self, *, exclusive):
        self.verify()
        require(not (self.run / "stop-intent.json").exists(), "The stop has already been attempted")
        require(not pipe_present(self.pilot.pipe) and not self.pilot.data.exists() and not self.mail.exists(),
                "Pilot name or folder already in use")
        require(alive(self.plan["original"]), "Recheck the original generation")
        facts = status(self.old, self.env, self.plan["original"][0])
        original_clear(facts)
        require(facts["build"] == self.plan["originalBuild"], "Unexpected previous build")
        require(not (self.old.data / "maintenance.json").exists(), "Review the existing maintenance record")
        if exclusive:
            quiet(facts)
        return facts

    def freeze(self):
        self.check(exclusive=True)
        require(shutil.disk_usage(self.run).free >= self.plan["reserve"], "Not enough space for the backup")
        precheck(self.old.data, self.run / ("last-check-" + uuid.uuid4().hex), self.pair.roots)
        facts = self.check(exclusive=True)
        owned = identities(facts)
        require(owned[0] == self.plan["original"], "Service was replaced")
        write_json(self.run / "stop-intent.json", dict(checked=now(), owned=owned))
        # The installed conductor performs its own atomic check. No wait, restart, kill or cancellation.
        command([*self.old.command("stop"), "--all"], self.env, timeout=180)
        wait_down(self.old, owned)
        protect_old(self.old)
        write_json(self.run / "guard.json", dict(stopped=now(), marker=digest(self.old.data / "maintenance.json")))
        self.stopped = True
        print("Previous service and hosts stopped. Copying and verifying the complete directory...", flush=True)
        manifest = frozen_copy(self.old.data, self.copy, tuple(self.pair.roots))
        write_json(self.run / "backup.json", manifest)
        check = eligible(self.copy / DB, self.pair.roots, review(self.copy, tuple(self.pair.roots)), guarded=True)
        write_json(self.run / "inventory.json", check)
        self.protected()
        print(f"Verified {len(manifest['files'])} files. Both selected roots passed review.", flush=True)

    def protected(self):
        protect_old(self.old)
        receipt = read_json(self.run / "guard.json")
        require(digest(self.old.data / "maintenance.json") == receipt["marker"], "Previous stop changed")
        require(not any(alive(key) for key in read_json(self.run / "stop-intent.json")["owned"]),
                "A previous process is still alive")

    def boot(self):
        self.protected()
        self.verify()
        require((self.run / "inventory.json").is_file() and not pipe_present(self.pilot.pipe), "Trial not prepared")
        index = read_json(self.run / "backup.json")
        verify_tree(self.copy, index)
        verify_tree(self.old.data, index)
        self.protected()
        (self.run / "views").mkdir()
        self.coordinator = Coordinator(Path(self.plan["coordinator"]), self.pilot,
                                       self.pair, self.mail, self.private)
        write_json(self.run / "launch-intent.json", dict(started=now(), coordinator=process_key(self.coordinator.process.pid)))
        self.process = launch(self.pilot, self.pair, self.entry, self.coordinator.pins, self.private)
        self.instance = process_key(self.process.pid)
        require(self.instance, "Pilot process did not start")
        write_json(self.run / "instance.json", self.instance)
        cold = wait_ready(self.pilot, self.process, self.private)
        quiet(cold)
        require(cold["sessions"] == 0 and not (self.pilot.data / DB).exists(),
                "Pilot did not start empty")
        self.protected()
        config = {k: self.plan[k] for k in (
            "previous", "originalPipe", "originalData", "service", "serviceHash", "entry", "entryHash",
            "run", "pipe", "first", "cwd1", "second", "cwd2")}
        write_json(self.run / "bridge.json", dict(**config, instance=self.instance,
                   controller=process_key(os.getpid()), coordinator=process_key(self.coordinator.process.pid)))

    def current(self):
        self.protected()
        require(alive(self.instance), "Pilot generation lost. Keep both data sets for review.")
        return status(self.pilot, self.private, self.instance[0])

    def ready_views(self):
        active_pair(self.current(), self.pair)
        require(connected_views(self.run, self.instance, self.pair) == set(self.pair.roots),
                "Keep both histories open in this pilot window and wait for both replies")

    def attach(self):
        require(not (self.run / "enabled").exists(), "Input already enabled")
        self.ready_views()
        self.coordinator.ask("status", "prepared")
        packet = self.coordinator.ask(f"attach {self.process.pid}", "bound")
        quiet_pair(packet)
        self.ready_views()
        return packet

    def enable(self):
        self.ready_views()
        quiet_pair(self.coordinator.ask("status", "bound"))
        (self.run / "enable-intent").touch(exist_ok=False)
        packet = self.coordinator.ask("enable", "ready")
        quiet_pair(packet)
        self.ready_views()
        write_json(self.run / "enabled", dict(enabled=now()))
        return packet

    def drain(self):
        used = (self.run / "enable-intent").exists()
        # A refused attach can fault the coordinator before it has any mail authority.
        # Once enable was attempted, a missing answer must never be treated as an empty queue.
        if used:
            quiet_pair(self.coordinator.ask("status", "ready"))
        quiet(self.current(), alone=False)
        (self.run / "drain").touch(exist_ok=True)
        # Recheck after closing admission. A new accepted letter or user input blocks shutdown.
        if used:
            quiet_pair(self.coordinator.ask("status", "ready"))
        for path in (self.run / "views").glob("*.json"):
            view = read_json(path)
            require(view["inFlight"] == 0 and view["sent"] == view["accepted"] + view["declined"],
                    "An editor input needs reconciliation. Preserve the trial.")
            if used and view["connected"] and alive(view["reader"]):
                for current in view["roots"].values():
                    require(current["answered"] and current["activity"] == "idle"
                            and current["background"] == 0, "Wait for idle on all tabs")
        quiet(self.current(), alone=False)
        finish = self.coordinator.stop()
        require(used or not finish["delivered"], "Unexpected delivery before enable")
        held = [bool(r.get("held")) for r in finish["roots"]]
        write_json(self.run / "disconnected.json", dict(closed=now(), delivered=finish["delivered"], held=held))
        if any(held):
            print("A pilot cancellation hold was active. Do not retry paused mail in the original service.")
        (self.run / "closed").touch(exist_ok=False)

    def retire(self):
        require((self.run / "closed").exists() and (self.run / "disconnected.json").is_file(),
                "Revoke peer connections first")
        self.protected()
        facts = self.current()
        quiet(facts)
        keys = identities(facts, descendants=True)
        require(keys[0] == self.instance, "Changed service")
        # This test profile does not expose online management stop. No bridges or turns remain.
        command([str(self.pilot.exe), "shutdown", "--pipe", self.pilot.pipe], self.private)
        wait_down(self.pilot, keys)
        if self.process is not None:
            require(self.process.wait(timeout=15) == 0, "Pilot did not exit cleanly")
        # A stale private editor profile must not be able to launch a replacement.
        command([*self.pilot.command("stop"), "--all"], self.private)
        protect_old(self.pilot)
        require(not (self.pilot.data / DB).exists() and not (self.pilot.data / "journal").exists(),
                "Review unexpected pilot storage")
        write_json(self.run / "retired.json", dict(stopped=now(), owned=keys))

    def finish_retirement(self):
        require((self.run / "closed").is_file() and (self.run / "disconnected.json").is_file()
                and not alive(read_json(self.run / "launch-intent.json")["coordinator"]),
                "Review peer connections and deliveries before returning")
        self.instance = read_json(self.run / "instance.json")
        self.retire()

    def checked_return(self):
        """Finish a verified retirement from a controller staged before the Outside log check."""
        folder = absolute_directory(self.run / "checked-return")
        proof = read_json(folder / "verification.json")
        for key, fingerprint in proof["files"].items():
            require(digest(self.run / key) == fingerprint, "The return package or recorded pilot changed")
        bridge = read_json(self.run / "bridge.json")
        require(not alive(bridge["controller"]) and not alive(bridge["coordinator"])
                and (self.run / "closed").is_file() and (self.run / "retired.json").is_file(),
                "Use back in the pilot console and let the controller exit first")
        retired = read_json(self.run / "retired.json")
        require(retired["owned"][:2] == [bridge["instance"], proof["host"]],
                "Pilot host changed after the return check was prepared")
        self.restore()

    def restore(self):
        self.protected()
        self.verify()
        require(not pipe_present(self.pilot.pipe), "Pilot still running")
        retired = diagnostics = None
        if (self.run / "launch-intent.json").exists():
            protect_old(self.pilot)
            require((self.run / "closed").is_file() and (self.run / "disconnected.json").is_file()
                    and (self.run / "retired.json").is_file(), "Missing final coordination or shutdown check")
            intent = read_json(self.run / "launch-intent.json")
            retired = read_json(self.run / "retired.json")
            owned = retired["owned"]
            require(owned and owned[0] == read_json(self.run / "instance.json")
                    and not alive(intent["coordinator"]) and not any(alive(key) for key in owned),
                    "A pilot process is still present or the recorded instance changed")
        if (self.run / "backup.json").is_file():
            index = read_json(self.run / "backup.json")
            verify_tree(self.copy, index)
            if retired is None:
                verify_tree(self.old.data, index)
            else:
                # The single Codex host follows the service in identities(). A missing host
                # cannot explain an outside log entry. Never infer it from the log itself.
                host = owned[1][0] if len(owned) > 1 else None
                diagnostics = verify_return_source(
                    self.old.data, index, pipe=self.old.pipe, workspaces=self.pair.roots.values(),
                    host=host, started=intent["started"], stopped=retired["stopped"])
                if diagnostics["records"]:
                    print(f"Verified {diagnostics['records']} additional Outside diagnostics for this pilot.")
                protect_old(self.pilot)
                require(not any(alive(key) for key in owned), "A pilot process is still present")
        else:
            require(not (self.run / "launch-intent.json").exists(), "Missing offline backup")
        self.protected()
        command([*self.old.command("start"), "--all"], self.env, timeout=120)
        result = status(self.old, self.env)
        original_clear(result)
        write_json(self.run / "returned.json", dict(returned=now(), process=process_key(result["processId"]),
                                                      outside=diagnostics))
        self.stopped = False
        print("Previous service is running. Reopen the normal editor and verify the native history before sending.")


def report_original(trial):
    facts = trial.check(exclusive=False)
    ahp = facts.get("ahp")
    external = facts["clients"] - 1 - int(ahp is not None)
    print(f"Previous service PID {facts['processId']} | external ACP clients {external} | "
          f"AHP clients {ahp['clients'] if ahp else 0} | pending approvals {facts['pendingRequests']}")
    active = [s for s in facts["sessionDetails"] if s["blockers"] or s["turnRunning"] or s["agentTurn"]]
    print(f"Sessions with blockers or foreground work {len(active)}")
    quiet(facts)


def check_positions(trial):
    results = []
    for path in (trial.run / "views").glob("*.json"):
        item = read_json(path)
        if item["connected"] and alive(item["reader"]):
            results.extend(k for k, v in item["roots"].items() if v["answered"] and v["complete"]
                           and v["activity"] == "idle" and v["background"] == 0)
    print(f"Editor views idle after complete replay {len(set(results) & set(trial.pair.roots))}/2")
    print(details(trial.coordinator.ask("status")))


def retire_after_disconnect(trial):
    # Closing the coordinator also revokes the editor lease. The editor itself
    # belongs to the user. Never terminate it or guess which Zed process to close.
    deadline = time.monotonic() + 25
    while time.monotonic() < deadline:
        if trial.current()["clients"] == 1:
            break
        time.sleep(.25)
    trial.retire()


def retire_and_return(trial):
    retire_after_disconnect(trial)
    print("Pilot stopped. Comparing the complete original and backup before returning...", flush=True)
    trial.restore()


def return_before_enable(trial):
    """Recover a failed launch without interpreting an uncertain permission as a refusal."""
    require(trial.stopped and not any((trial.run / marker).exists() for marker in
            ("enable-intent", "enabled", "closed", "retired.json", "returned.json")),
            "An operator must review the trial before returning")
    if not (trial.run / "launch-intent.json").exists():
        if trial.coordinator:
            trial.coordinator.release()
        trial.restore()
        return
    require(trial.coordinator and not trial.coordinator.closed and trial.process
            and trial.instance and alive(trial.instance), "Cannot prove ownership of the pilot")
    # Use the same delivery, editor, service and backup checks as a planned return.
    # This includes a Zed launch failure after the private service became ready.
    trial.drain()
    retire_and_return(trial)


def operate(trial):
    report_original(trial)
    trial.freeze()
    trial.boot()
    trial.editor = start_editor(Path(trial.plan["zed"]), trial.bridge, trial.run, trial.private)
    print("Private Zed started. Stay in Restricted Mode. Open both existing Gorynych 207 threads.")
    print("If the window or either history fails to open, type back here before closing this console.")
    for label, (root, cwd) in zip("AB", trial.pair.roots.items()):
        print(f"{label}  {root[:8]}  {cwd}")
    print("Check both histories. Keep this console open. Do not send anything until ready.")
    print("Commands are status, attach, enable and back.")
    while True:
        action = input("pilot> ").strip().lower()
        try:
            if action == "status":
                check_positions(trial)
            elif action == "attach":
                print("Verified both histories and direct readers.", details(trial.attach()))
                print("Type enable to allow operator input and messages.")
            elif action == "enable":
                print(details(trial.enable()))
                print("Input and peer delivery are enabled. Verify one linked exchange.")
            elif action == "back":
                if not (trial.run / "closed").exists():
                    trial.drain()
                retire_and_return(trial)
                return
            else:
                print("Use status, attach, enable or back.")
        except ValueError as exc:
            if not (trial.run / "closed").exists() and not trial.coordinator.closed:
                print(problem(exc))
                continue
            raise


def problem(exc):
    # Never echo third-party parser errors, data, command lines or paths.
    if type(exc) is ValueError and exc.args and isinstance(exc.args[0], str):
        return "Blocked. " + exc.args[0]
    return "Blocked. Inspect the private trial folder and process state before continuing."


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["check", "switch", "restore", "finish"])
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    trial = None
    try:
        trial = Trial(args.directory.resolve(strict=True))
        if args.command == "check":
            report_original(trial)
            print("Original service is quiet. No service state changed.")
            return 0
        # Run in a separate operator console. Never stop the process hosting our own agent.
        require(sys.stdin.isatty() and not os.environ.get("CODEX_THREAD_ID") and
                not os.environ.get("CODEX_SESSION_ID"), "Use a separate local console outside any agent")
        if args.command == "switch":
            operate(trial)
        elif args.command == "finish":
            trial.checked_return()
        else:
            if (trial.run / "closed").is_file() and not (trial.run / "retired.json").is_file():
                trial.finish_retirement()
            trial.restore()
        return 0
    except (Exception, KeyboardInterrupt) as exc:
        print(problem(exc), flush=True)
        if trial and (trial.run / "guard.json").is_file() and not (trial.run / "returned.json").exists():
            if args.command == "switch" and trial.stopped and not (trial.run / "enable-intent").exists():
                try:
                    print("Input has not been enabled. Checking whether the original can safely resume.")
                    return_before_enable(trial)
                    return 2
                except Exception:
                    pass
            print("Keep both profiles. No automatic retry. Review the trial before starting any writer.")
        elif trial and (trial.run / "stop-intent.json").exists() and not (trial.run / "returned.json").exists():
            print("Stop attempted. Check the original service and its hosts before starting anything.")
        elif args.command == "switch" and trial:
            print("No stop was attempted. Fix the condition and reopen Start-Pilot.cmd.")
        return 2
    finally:
        if trial and trial.coordinator and not trial.coordinator.closed:
            trial.coordinator.release()


if __name__ == "__main__":
    sys.exit(main())
