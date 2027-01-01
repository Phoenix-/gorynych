"""Restart only the scripted pilot after a confirmed Steer in a long Zed tab."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import threading
import time
import uuid

from native_busy_check import ROWS, STEER, check, prior
from native_gui import fixture_environment, prepare
from native_peer_editor import FAKE, SERVICE, bridge_exited
from native_pilot_check import require


def relay():
    home = Path(os.environ["GORYNYCH_TEST_NATIVE_FIXTURE"]).resolve()
    require(home.parent == Path(tempfile.gettempdir()).resolve()
            and re.fullmatch(r"gorynych-gui-207-[a-zA-Z0-9_-]+", home.name)
            and (home / "hold-steered-turn").is_file(), "Missing pilot fixture.")
    pipe = (home / "test-pipe").read_text()
    require(re.fullmatch(r"gui-test-207-[a-f0-9]{32}", pipe), "Invalid fixture pipe.")
    catalog = json.loads((home / "pilot.json").read_text(encoding="utf-8"))
    amber, blue, locked, _ = [str(uuid.UUID(s["sessionId"])) for s in catalog]
    agent = "claude-acp"
    command = [SERVICE, "acp", "--agent", agent, "--pipe", pipe, "--data", home / "service",
               "--agents", agent, "--default-agent", agent, "--hosts", "on", "--upstream-acp-v2", agent,
               "--no-channel", "--no-peers", "--claude-acp-executable", FAKE, "--native-test-mode", "pilot",
               "--native-test-write-root", amber, "--native-test-write-root", blue, "--native-test-root", locked]
    # Reload Agent starts a second relay. Account for both before shutdown.
    prefix = home / ("bridge-" + uuid.uuid4().hex)
    prefix.with_suffix(".launch").touch()
    try:
        require(not (home / "stop").exists(), "Closed run.")
        with (home / "bridge.log").open("ab") as log, (home / "editor.jsonl").open("ab", buffering=0) as trace, \
                subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=log,
                                 cwd=home / "workspace", creationflags=subprocess.CREATE_NO_WINDOW) as tool:
            prefix.with_suffix(".pid").write_text(str(tool.pid), encoding="ascii")
            exchange(tool, home, amber, trace)
    finally:
        prefix.with_suffix(".closed").touch()


def exchange(tool, home, root, trace):
    lock = threading.Lock()
    steering = set()

    def record(direction, frame):
        trace.write((json.dumps({"direction": direction, "rpc": frame}) + "\n").encode())

    def withdraw():
        while tool.poll() is None:
            if (home / "stop").exists():
                tool.stdin.close()
                return
            time.sleep(.1)

    def upstream():
        # Keep only RPC identity for requests. The scripted source records
        # accepted inputs separately. Leave Python's stdin free on teardown.
        try:
            with os.fdopen(os.dup(sys.stdin.fileno()), "rb") as reader:
                for raw in reader:
                    rpc = json.loads(raw)
                    address = rpc.get("params", {}).get("sessionId")
                    with lock:
                        if rpc.get("method") == STEER and address == root:
                            steering.add(rpc["id"])
                        record("request", {"id": rpc.get("id"), "method": rpc.get("method"), "root": address})
                    tool.stdin.write(raw)
                    tool.stdin.flush()
        finally:
            tool.stdin.close()

    threading.Thread(target=withdraw, daemon=True).start()
    threading.Thread(target=upstream, daemon=True).start()
    for raw in tool.stdout:
        rpc = json.loads(raw)
        with lock:
            record("response", rpc)
            injected = rpc.get("id") in steering and rpc.get("result") == {"outcome": "injected"}
        sys.stdout.buffer.write(raw)
        sys.stdout.buffer.flush()
        if injected:
            (home / "injected").touch()
        if rpc.get("method") == "session/update" and rpc["params"]["sessionId"] == root:
            if rpc["params"]["update"].get("state") == "unknown":
                (home / "lost").touch()
    require(tool.wait(10) == 0, "Test bridge failed.")


def wait_until(predicate, seconds, failure):
    until = time.monotonic() + seconds
    while not predicate():
        if time.monotonic() >= until:
            raise TimeoutError(failure)
        time.sleep(.1)


def run():
    zed = Path(os.environ["LOCALAPPDATA"]) / "Programs/Zed Gorynych/Zed.exe"
    require(zed.is_file(), "Zed Gorynych is required.")
    home, service, pipe = prepare("claude-acp", False, pilot=True, steer=True)
    env = fixture_environment(home)
    env.pop("GORYNYCH_TEST_NATIVE_PEERS_EXE", None)
    root = (home / "root.txt").read_text()
    (home / "test-pipe").write_text(pipe)
    (home / "hold-steered-turn").touch()
    with (home / "pilot-events.jsonl").open("a", encoding="utf-8") as history:
        for i in range(ROWS):
            print(json.dumps(dict(sessionId=root, update=prior(i))), file=history)
    settings = home / "zed/config/settings.json"
    config = json.loads(settings.read_text(encoding="utf-8"))
    server = config["agent_servers"]["Gorynych Test 207"]
    server.update(command=sys.executable, args=["-B", str(Path(__file__).resolve()), "--relay"])
    settings.write_text(json.dumps(config, indent=2), encoding="utf-8")
    print("Fixture", home, flush=True)
    print("Stay in Restricted Mode. Open Amber, send 'start 207', queue 'update 207' and select Steer. "
          "Wait for the restart and the read-only message. Choose Reload Agent in the ... menu. "
          "Once Amber shows 'received' and an ID, send 'back 207'. Close the test window after Amber reply 4.",
          flush=True)

    def control(op):
        subprocess.run([service, op, "--pipe", pipe], cwd=home / "workspace", env=env,
                       creationflags=subprocess.CREATE_NO_WINDOW, timeout=30, check=True)

    def paused():
        path = home / "paused"
        return path.exists() and path.read_text() == "hold-steered-turn"

    def detached():
        return all((p.with_suffix(".closed").exists() or
                    (p.with_suffix(".pid").exists() and bridge_exited(p))) for p in home.glob("bridge-*.launch"))

    with subprocess.Popen([zed, "--user-data-dir", home / "zed", "--foreground", home / "workspace"],
                          cwd=home / "workspace", env=env) as editor:
        print("Zed", editor.pid, flush=True)
        try:
            while editor.poll() is None and not (home / "injected").exists():
                time.sleep(.1)
            require(editor.poll() is None, "Editor closed before Steer.")
            wait_until(paused, 5, "Scripted turn did not pause after Steer.")
            control("restart")
            wait_until(lambda: (home / "lost").exists(), 25, "Editor did not receive unknown.")
            print("Choose ... > Reload Agent in Amber.", flush=True)
        finally:
            (home / "await-cancel").write_text("")
            (home / "release").touch()
            editor.wait()
            (home / "stop").touch()
            wait_until(detached, 20, "Test bridge still connected. Skipping service shutdown.")
            if (home / "bridge.log").exists():
                control("shutdown")
    print(check(home))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--relay", action="store_true", help=argparse.SUPPRESS)
    mode.add_argument("--open", action="store_true", help="Open the isolated Windows test profile.")
    mode.add_argument("--check", type=Path, help="Verify an existing fixture offline.")
    args = parser.parse_args()
    if args.check:
        print(check(args.check))
    elif os.name != "nt":
        parser.error("The interactive probe requires Windows.")
    elif args.relay:
        relay()
    else:
        run()
