"""Observe a single native delegation at two editor stdio boundaries on Windows."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import time
import uuid
import xml.etree.ElementTree as ET

from native_peer_editor_check import AGENTS, ROLES, check, check_boundary, endpoint, run_folder
from native_peer_trace import require

REPO = Path(__file__).resolve().parents[3]
BUILD = Path("bin/Release/net10.0")
SERVICE = REPO / "src/Gorynych.Service" / BUILD / "Gorynych.Service.exe"
FAKE = REPO / "tests/Gorynych.FakeClaude" / BUILD / "Gorynych.FakeClaude.exe"
RUNNER = REPO / "tests/Gorynych.Tests" / BUILD / "Gorynych.Tests.exe"


def bridge(home, stage, role):
    # No task data, tool tokens or arbitrary launcher arguments in Zed settings.
    # A resumed observer of a created stream can normally submit unkeyed input.
    # This particular instrument only forwards discovery and the selected open.
    target = endpoint(home, stage, role)
    agent, root = target["agent"], target["root"]
    workspace = Path(target["workspace"])
    folder = run_folder(target["fixture"])

    def stopping():
        return any(f.exists() for f in (home / "abort", home / f"{stage}.finished", home / f"{stage}.stop"))

    require(not stopping() and (home / f"{stage}.active").exists(), "Closed run.")
    observer = folder / "observer.js"
    env = observer_environment()
    if not observer.exists():
        require((folder / "pair.json").is_file(), "Missing scripted fixture.")
        env["GORYNYCH_TEST_NATIVE_FIXTURE"] = str(folder)
        env["GORYNYCH_TEST_NATIVE_PEERS_EXE"] = str(SERVICE)
        env["PATH"] = str(folder) + os.pathsep + env["PATH"]
    args = [SERVICE, "acp", "--pipe", target["pipe"], "--data", folder / "service", "--agent", agent,
            "--agents", agent, "--default-agent", agent, "--hosts", "on", "--upstream-acp-v2", agent,
            "--no-channel", "--no-peers", f"--{agent}-executable", observer if observer.exists() else FAKE,
            "--native-test-mode", stage]
    if stage == "read":
        args += ["--native-test-root", root]
    prefix = home / f"{stage}-{role}"
    with prefix.with_suffix(".jsonl").open("xb", buffering=0) as trace:
        try:
            require(not stopping(), "Opening withdrawn.")
            relay(args, env, workspace, [root], prefix, trace, stopping)
        finally:
            prefix.with_suffix(".closed").touch()


def relay(args, env, workspace, roots, prefix, trace, stopping):
    allowed = set(roots)
    require(allowed and len(allowed) == len(roots), "Expected distinct addresses.")
    with subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, cwd=workspace, env=env,
                          creationflags=subprocess.CREATE_NO_WINDOW) as tool:
        prefix.with_suffix(".pid").write_text(str(tool.pid), encoding="ascii")

        def withdraw():
            # The editor may outlive a failed test. Release this specific stdio
            # connection before the service disappears and the bridge retries.
            while tool.poll() is None:
                if stopping():
                    tool.stdin.close()
                    return
                time.sleep(.1)

        threading.Thread(target=withdraw, daemon=True).start()
        lock = threading.Lock()
        opening = {}

        def record(direction, frame):
            with lock:
                trace.write((json.dumps({"direction": direction, "rpc": frame}) + "\n").encode())

        def upstream():
            try:
                seen = set()
                # A withdrawal can arrive while Zed still holds its write end.
                # A private reader keeps Python's global stdin free at shutdown.
                for raw in os.fdopen(os.dup(sys.stdin.fileno()), "rb"):
                    frame = json.loads(raw)
                    method, params = frame.get("method"), frame.get("params", {})
                    key = frame.get("id")
                    require(frame.get("jsonrpc") == "2.0" and type(key) in (int, str) and key not in seen,
                            "Expected a unique request ID.")
                    require((method == "initialize") == (not seen), "Expected initialize first, once.")
                    seen.add(key)
                    if method == "initialize":
                        require(params["protocolVersion"] == 2, "Expected ACP v2.")
                        params.setdefault("_meta", {})["gorynych/requests"] = False
                        raw = (json.dumps(frame) + "\n").encode()
                    elif (method == "session/resume" and params.get("sessionId") in allowed
                          and params["sessionId"] not in opening
                          and Path(params.get("cwd", "")) == workspace
                          and params.get("replayFrom") == {"type": "start"} and not params.get("mcpServers")):
                        opening[params["sessionId"]] = key
                    elif method != "session/list":
                        record("blocked", {"method": method})
                        return
                    record("request", frame)
                    tool.stdin.write(raw)
                    tool.stdin.flush()
            except (OSError, ValueError, KeyError, TypeError, AttributeError):
                if not stopping():
                    record("blocked", {"method": "input error"})
            finally:
                tool.stdin.close()

        threading.Thread(target=upstream, daemon=True).start()
        replayed, joined = set(), set()
        for raw in tool.stdout:
            frame = json.loads(raw)
            params = frame.get("params", {})
            if "sessionId" in params:
                require(params["sessionId"] in allowed, "Unexpected session from the bridge.")
            if frame.get("method") == "session/update" and params["update"]["sessionUpdate"] == "replay_complete":
                address = params["sessionId"]
                require(address in opening and address not in replayed, "Unexpected replay boundary.")
                replayed.add(address)
            record("response", frame)
            sys.stdout.buffer.write(raw)
            sys.stdout.buffer.flush()
            result = frame.get("result")
            root = result.get("sessionId") if isinstance(result, dict) else None
            if root in allowed and root in opening and frame.get("id") == opening[root]:
                require(root in replayed and root not in joined, "Open without a unique replay boundary.")
                joined.add(root)
                if joined == allowed:
                    prefix.with_suffix(".joined").touch(exist_ok=False)
        require(tool.wait(10) == 0, "Bridge failed.")


def observer_environment():
    env = dict(os.environ, GORYNYCH_TEST_REQUIRE_ISOLATION="1")
    for key in ("GORYNYCH_LIVE", "GORYNYCH_LIVE_NATIVE_PAIR", "GORYNYCH_TEST_NATIVE_FIXTURE",
                "GORYNYCH_TEST_NATIVE_PEERS_EXE", "GORYNYCH_TEST_NATIVE_RECORDING",
                "GORYNYCH_TEST_NATIVE_TREE_RECORDING"):
        env.pop(key, None)
    return env


def window(home, stage):
    profile = home / ("zed-" + stage)
    workspace = home / "workspace"
    workspace.mkdir(exist_ok=True)
    (workspace / "PAIR-207.txt").write_text(
        "Isolated Gorynych pair. Open both threads. Observe only. The test drives all input.\n", encoding="utf-8")
    servers = {}
    for role in ROLES:
        target = endpoint(home, stage, role)
        servers[f"207 {role} {target['agent']}"] = {
            "type": "custom", "command": sys.executable,
            "args": ["-B", "-u", str(Path(__file__).resolve()), "--bridge", home.name, stage, role],
            "auto_import_sessions": True,
        }
    return zed_window(profile, workspace, servers)


def zed_window(profile, workspace, servers):
    config = profile / "config"
    config.mkdir(parents=True)
    settings = {
        "feature_flags": {"acp-beta": "on"},
        "auto_update": False, "telemetry": {"diagnostics": False, "metrics": False},
        "restore_on_startup": "none", "load_direnv": "disabled", "confirm_quit": False,
        "title_bar": {"show_onboarding_banner": False},
        "agent": {"threads_sidebar": {"auto_open": True, "position": "left", "default_width": 335},
                  "default_width": 780, "enabled": True},
        "agent_servers": servers,
    }
    (config / "settings.json").write_text(json.dumps(settings, indent=2), encoding="utf-8")
    exe = Path(os.environ["LOCALAPPDATA"]) / "Programs/Zed Gorynych/Zed.exe"
    return subprocess.Popen([exe, "--user-data-dir", profile, "--foreground", workspace],
                            cwd=workspace, env=dict(observer_environment(), ZED_STATELESS="1"))


def exercise(home, stage, role):
    # Run the same command without a GUI to check the observer before involving Zed.
    target = endpoint(home, stage, role)
    return exercise_opens([__file__, "--bridge", home.name, stage, role], [target])


def exercise_opens(command, targets):
    process = subprocess.Popen([sys.executable, "-B", "-u", *command],
                               stdin=subprocess.PIPE, stdout=subprocess.PIPE, creationflags=subprocess.CREATE_NO_WINDOW)

    def send():
        counter = 0

        def call(method, params):
            nonlocal counter
            key, counter = counter, counter + 1
            request = dict(jsonrpc="2.0", method=method, params=params, id=key)
            process.stdin.write((json.dumps(request) + "\n").encode())
            process.stdin.flush()
            while True:
                line = process.stdout.readline()
                require(line, "Editor command quit before answering.")
                frame = json.loads(line)
                if "id" in frame:
                    require(frame["id"] == key and "result" in frame, "Editor RPC failed.")
                    return frame["result"]

        try:
            call("initialize", {"protocolVersion": 2, "info": {"name": "pair-check", "version": "1"},
                                "capabilities": {}})
            # Filtering a native catalog can leave whole pages empty.
            # Only a missing or null nextCursor finishes the scan.
            expected = {target["root"]: Path(target["workspace"]) for target in targets}
            listed, used = set(), set()
            params = {}
            while True:
                page = call("session/list", params)
                for item in page["sessions"]:
                    root = item["sessionId"]
                    require(root in expected and Path(item["cwd"]) == expected[root], "Unexpected thread.")
                    listed.add(root)
                cursor = page.get("nextCursor")
                if cursor is None:
                    break
                require(isinstance(cursor, str) and cursor not in used, "Invalid or repeated list cursor.")
                used.add(cursor)
                params = {"cursor": cursor}
            require(listed == set(expected), "Missing thread.")
            for target in targets:
                call("session/resume", {"sessionId": target["root"], "cwd": target["workspace"],
                                        "replayFrom": {"type": "start"}})
            for _ in process.stdout:
                pass
        except (OSError, ValueError, KeyError, TypeError, AttributeError):
            process.stdin.close()

    threading.Thread(target=send, daemon=True).start()
    return process


def bridge_exited(prefix):
    # Zed may terminate its stdio child on drop. In that case the relay
    # cannot write its last marker. Wait only for our recorded bridge PID.
    import _winapi

    if prefix.with_suffix(".closed").exists():
        return True
    pid = int(prefix.with_suffix(".pid").read_text(encoding="ascii"))
    try:
        handle = _winapi.OpenProcess(_winapi.SYNCHRONIZE, False, pid)
    except OSError as error:
        if error.winerror != 87:  # ERROR_INVALID_PARAMETER for a PID that no longer exists
            raise
    else:
        try:
            if _winapi.WaitForSingleObject(handle, 0) != _winapi.WAIT_OBJECT_0:
                return False
        finally:
            _winapi.CloseHandle(handle)
    prefix.with_suffix(".closed").write_text("exit observed by supervisor", encoding="ascii")
    return True


def watch(home, test, stage, gui):
    first = stage == "new"
    checkpoints = ["new-open"] if first else ["read-parent", "read-child"]
    limit = time.monotonic() + (1100 if gui else 210)

    def wait(condition, clients=()):
        while True:
            if (test.poll() is not None or (home / f"{stage}.stop").exists()
                    or any(p.poll() is not None for p in clients)):
                raise RuntimeError(f"Exited before {stage} completed. Check the test log.")
            ready = condition()
            # Zed can stay open after its stdio child exits. A stale .joined
            # marker alone must not release the assignment.
            if clients and any((home / f"{stage}-{role}.closed").exists() for role in ROLES):
                raise RuntimeError(f"An editor bridge exited during {stage}. Check the observer trace.")
            if ready:
                return
            if time.monotonic() > limit:
                raise TimeoutError(stage)
            time.sleep(.15)

    wait(lambda: all((home / (name + ".ready")).exists() for name in checkpoints))
    (home / (stage + ".active")).touch(exist_ok=False)
    clients = [window(home, stage)] if gui else [exercise(home, stage, role) for role in ROLES]
    print(f"{stage} clients {[p.pid for p in clients]}.", flush=True)
    if gui:
        print("Open both 207 threads. No input required.", flush=True)
    try:
        wait(lambda: all((home / f"{stage}-{role}.joined").exists() for role in ROLES), clients)
        if first:
            (home / "new-open.continue").touch(exist_ok=False)
            print("Both readers attached. Releasing the queued assignment.", flush=True)
            wait(lambda: (home / "new-done.ready").exists(), clients)
        if gui:
            print("Check both results, then close only this test window.", flush=True)
            wait(lambda: clients[0].poll() is not None)
        else:
            for process in clients:
                process.stdin.close()
        for process in clients:
            require(process.wait(15) == 0, "Editor process failed.")
        limit = min(limit, time.monotonic() + 15)
        for role in ROLES:
            prefix = home / f"{stage}-{role}"
            wait(lambda: bridge_exited(prefix) if gui else prefix.with_suffix(".closed").exists())
            name, _, _ = check_boundary(home, stage, role)
            require(name == ("zed" if gui else "pair-check"), "Different client.")
    finally:
        (home / (stage + ".finished")).touch()
        if not gui:
            for process in clients:
                process.stdin.close()
    for name in (["new-done"] if first else checkpoints):
        (home / (name + ".continue")).touch(exist_ok=False)


def run(parent, live, gui):
    require(os.name == "nt" and all(path.is_file() for path in (RUNNER, SERVICE, FAKE)),
            "Build the Windows Release tests first.")
    if gui:
        require((Path(os.environ["LOCALAPPDATA"]) / "Programs/Zed Gorynych/Zed.exe").is_file(), "Zed not found.")
    if live:
        require(os.environ.get("GORYNYCH_LIVE") == "1" and all(
            Path(os.environ.get(key, "")).is_absolute() and Path(os.environ[key]).is_file()
            for key in ("GORYNYCH_CODEX_DIALOGUE_ENTRY", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")),
            "The live pair requires GORYNYCH_LIVE=1 and two explicit ACP entry points.")
    home = run_folder(uuid.uuid4().hex)
    home.mkdir(parents=True)
    results = REPO / "TestResults" / ("peer-editor-" + home.name)
    results.mkdir(parents=True)
    print(f"Pair evidence {home}\nRunner output {results}", flush=True)
    env = dict(os.environ, GORYNYCH_TEST_PEER_WINDOWS=home.name, GORYNYCH_TEST_PEER_PARENT=parent,
               GORYNYCH_TEST_REQUIRE_ISOLATION="1", GORYNYCH_TEST_NATIVE_EXE=str(SERVICE),
               GORYNYCH_TEST_FAKE_CLAUDE=str(FAKE), DOTNET_PROCESSOR_COUNT="2")
    for key in ("GORYNYCH_TEST_NATIVE_RECORDING", "GORYNYCH_TEST_NATIVE_TREE_RECORDING",
                "GORYNYCH_TEST_NATIVE_FIXTURE", "GORYNYCH_TEST_NATIVE_PEERS_EXE"):
        env.pop(key, None)
    if live:
        env["GORYNYCH_LIVE_NATIVE_PAIR"] = parent
    else:
        env.pop("GORYNYCH_LIVE", None)
        env.pop("GORYNYCH_LIVE_NATIVE_PAIR", None)
    method = "NativeProcessPeersLive" if live else "NativeProcessPeersWithEditorBridges"
    command = [RUNNER, "--filter", "FullyQualifiedName~" + method, "--report-trx",
               "--report-trx-filename", "test.trx", "--results-directory", results]
    with (results / "test.log").open("xb") as log, subprocess.Popen(
            command, cwd=REPO, env=env, stdout=log, stderr=subprocess.STDOUT) as test:
        try:
            watch(home, test, "new", gui)
            watch(home, test, "read", gui)
            require(test.wait(120) == 0, "Coordinator test failed.")
        finally:
            if test.poll() is None:
                (home / "abort").touch()
    cases = ET.parse(results / "test.trx").findall(".//{*}UnitTestResult")
    require(len(cases) == (1 if live else 2) and all(t.get("outcome") == "Passed"
            and t.get("testName", "").partition(" ")[0] == method for t in cases), "Incomplete test run.")
    check(home)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--parent", choices=AGENTS, default="codex-acp")
    parser.add_argument("--open", action="store_true", help="Use two successive disposable Zed windows.")
    parser.add_argument("--live", action="store_true", help="Use real adapters with GORYNYCH_LIVE=1.")
    parser.add_argument("--check", type=Path, help="Verify an existing pair directory without starting any process.")
    parser.add_argument("--check-guards", action="store_true", help="Reject corruptions in memory with --check.")
    parser.add_argument("--bridge", nargs=3, help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.check_guards and args.check is None:
        parser.error("--check-guards requires --check.")
    if args.check is not None:
        if args.bridge or args.live or args.open:
            parser.error("--check is offline only.")
        check(args.check.resolve(), args.check_guards)
    elif args.bridge:
        key, stage, role = args.bridge
        bridge(run_folder(key), stage, role)
    else:
        run(args.parent, args.live, args.open)


if __name__ == "__main__":
    main()
