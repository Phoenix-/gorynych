"""Observe a Steer and its linked reply in two pilot tabs using one editor connection."""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import uuid
import xml.etree.ElementTree as ET

from native_peer_editor import (FAKE, REPO, ROLES, RUNNER, SERVICE, bridge_exited, exercise_opens,
                                observer_environment, relay, run_folder, zed_window)
from native_peer_trace import require, tool_events, transcript


def targets(home):
    pair = [json.loads((home / f"pilot-{role}.json").read_text(encoding="utf-8-sig")) for role in ROLES]
    fixture = run_folder(pair[0]["fixture"])
    workspace = fixture / "workspace"
    require(home != fixture and workspace.is_dir() and workspace.resolve() == workspace and
            len({t["root"] for t in pair}) == 2, "Expected two sessions on an isolated host.")
    for target in pair:
        require(target["agent"] == "codex-acp" and target["fixture"] == fixture.name and
                Path(target["workspace"]) == workspace and target["pipe"] == pair[0]["pipe"] and
                re.fullmatch("gyn207-[0-9a-f]{32}", target["pipe"]) and
                str(uuid.UUID(target["root"])) == target["root"], "Wrong opening address.")
    return pair, fixture, workspace


def bridge(home):
    pair, fixture, workspace = targets(home)

    def stopping():
        return any((home / key).exists() for key in ("abort", "pilot.stop", "pilot.finished"))

    require(not stopping() and (home / "pilot.active").exists(), "Observation closed.")
    env = observer_environment()
    adapter = fixture / "observer.js"
    if not adapter.exists():
        require((fixture / "pilot.json").is_file(), "Missing pilot fixture.")
        env["GORYNYCH_TEST_NATIVE_FIXTURE"] = str(fixture)
        env["PATH"] = str(fixture) + os.pathsep + env["PATH"]
        adapter = FAKE
    roots = [t["root"] for t in pair]
    args = [SERVICE, "acp", "--pipe", pair[0]["pipe"], "--data", fixture / "service",
            "--agent", "codex-acp", "--agents", "codex-acp", "--default-agent", "codex-acp", "--hosts", "on",
            "--upstream-acp-v2", "codex-acp", "--no-peers", "--no-channel", "--codex-acp-executable", adapter,
            "--native-test-mode", "pilot", "--native-test-write-root", roots[0], "--native-test-write-root", roots[1]]
    prefix = home / "pilot-parent"
    with prefix.with_suffix(".jsonl").open("xb", buffering=0) as trace:
        try:
            require(not stopping(), "Opening withdrawn.")
            relay(args, env, workspace, roots, prefix, trace, stopping)
        finally:
            prefix.with_suffix(".closed").touch()


def records(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines()]


def check(home, client=None, *, before_input=False):
    pair, fixture, workspace = targets(home)
    roots = [t["root"] for t in pair]
    calls, opened, seen, pages = {}, {}, {k: [] for k in roots}, []
    name = ready = listed = None
    ids = set()
    for pos, event in enumerate(records(home / "pilot-parent.jsonl")):
        frame = event["rpc"]
        require(frame.get("jsonrpc") == "2.0" and "error" not in frame, "Blocked or failed RPC.")
        method, key = frame.get("method"), frame.get("id")
        params = frame.get("params", {})
        if event["direction"] == "request":
            require(method in ("initialize", "session/list", "session/resume") and
                    type(key) in (str, int) and key not in ids, "Unexpected input.")
            ids.add(key)
            if method == "initialize":
                require(pos == 0 and params["protocolVersion"] == 2 and
                        params["_meta"]["gorynych/requests"] is False, "Expected a passive observer.")
                name = params["info"]["name"]
            calls[key] = (method, pos, params)
        elif event["direction"] == "response" and key in calls:
            previous, start, request = calls.pop(key)
            result = frame["result"]
            if previous == "initialize":
                require(result["protocolVersion"] == 2, "Expected ACP v2.")
                ready = pos
            elif previous == "session/list":
                require(ready is not None and ready < start, "Discovery before initialize.")
                pages.extend(result["sessions"])
                if listed is None and {s["sessionId"] for s in pages} == set(roots):
                    listed = pos
            elif previous == "session/resume":
                root = request["sessionId"]
                require(root in roots and root not in opened and result["sessionId"] == root and
                        Path(request["cwd"]) == workspace and not request.get("mcpServers") and
                        request["replayFrom"] == {"type": "start"}, "Unexpected opening.")
                opened[root] = (start, pos)
        else:
            require(event["direction"] == "response" and key is None and method in
                    ("session/update", "_gorynych/sessions_changed"), "Unexpected bridge traffic.")
            if method == "session/update":
                seen[params["sessionId"]].append((pos, params["update"]))
    require((not calls or before_input and all(q[0] == "session/list" for q in calls.values())) and
            set(opened) == set(roots) and name in ("zed", "pair-check") and
            (client is None or name == client), "Incomplete observer.")
    require({item["sessionId"] for item in pages} == set(roots) and
            all(Path(item["cwd"]) == workspace for item in pages), "Wrong discovery.")
    scripted = (fixture / "pilot.json").exists()
    inputs = []
    for i, root in enumerate(roots):
        rows = [r for _, r in seen[root]]
        start, end = opened[root]
        marker, = [p for p, r in seen[root] if r["sessionUpdate"] == "replay_complete"]
        history = [r for p, r in seen[root] if p < marker]
        states = [r for p, r in seen[root] if marker < p < end and r["sessionUpdate"] == "state_update"]
        require(listed is not None and listed < start < marker < end and all(p > start for p, _ in seen[root])
                and [role for role, _, _ in transcript(history)] == ["user_message", "agent_message"],
                "Missing previous turn or late marker.")
        require(states and states[-1]["state"] == "idle" and states[-1]["background"] == [],
                "Unconfirmed opening state.")
        post = [r for p, r in seen[root] if marker < p and (before_input or p < end)]
        require(not transcript(post) and not any(r["sessionUpdate"] == "tool_call_update" for r in post),
                "Work before both tabs were ready.")
        if before_input:
            continue
        require(sum(1 for p, r in seen[root] if p > end and r.get("stopReason") == "end_turn") == 2 - i,
                "Unexpected turn count.")
        if scripted:
            source = [r["update"] for r in records(fixture / "pilot-events.jsonl") if r["sessionId"] == root]
        else:
            data = records(fixture / ("second-source.jsonl" if i else "source.jsonl"))
            markers = [n for n, r in enumerate(data) if r["sessionUpdate"] == "replay_complete"]
            require(len(markers) == 4, "Expected four adapter openings.")
            source = data[markers[2] + 1:markers[3]]
            require(tool_events(source) == tool_events(rows), "Changed peer tools or results.")
        require(transcript(rows) == transcript(source), "Misrouted or changed input or answer.")
        users = [(key, text) for role, key, text in transcript(rows) if role == "user_message"]
        require(len(users) == len({key for key, _ in users}) == 3, "Missing or repeated input.")
        inputs.append(users[-1][1])
    if before_input:
        return
    letter = re.search(r"message_id ([a-f0-9]{32})\]", inputs[1])
    require(letter and f"from session_id {roots[0]} " in inputs[1] and
            f"from session_id {roots[1]} " in inputs[0] and f"reply_to {letter[1]}]" in inputs[0],
            "Unlinked reply.")
    print(f"{name} saw both earlier turns, one Steer and a linked reply over one stdio connection.", flush=True)


def observe(home, test, gui):
    cutoff = time.monotonic() + 560
    prefix = home / "pilot-parent"

    def wait(ready, client=None):
        while test.poll() is None and time.monotonic() < cutoff:
            if client is not None:
                require(client.poll() is None and not prefix.with_suffix(".closed").exists(),
                        "Reader left before the checkpoint.")
            if ready():
                return
            time.sleep(.15)
        raise RuntimeError("The pair exited or the checkpoint timed out.")

    wait((home / "pilot-open.ready").exists)
    pair, _, workspace = targets(home)
    (home / "pilot.active").touch(exist_ok=False)
    command = [str(Path(__file__).resolve()), "--bridge", home.name]
    if gui:
        (workspace / "PAIR-207.txt").write_text(
            "Open both existing pilot threads. Observe only. The test drives all input.\n", encoding="utf-8")
        server = {"type": "custom", "command": sys.executable, "args": ["-B", "-u", *command],
                  "auto_import_sessions": True}
        reader = zed_window(home / "zed-pilot", workspace, {"207 reopened pair": server})
    else:
        reader = exercise_opens(command, pair)
    print(f"Reader PID {reader.pid}. Open both existing threads. No input required.", flush=True)
    try:
        wait(prefix.with_suffix(".joined").exists, reader)
        check(home, "zed" if gui else "pair-check", before_input=True)
        require(not bridge_exited(prefix), "The observer already withdrew.")
        (home / "pilot-open.continue").touch(exist_ok=False)
        wait((home / "pilot-done.ready").exists, reader)
        # Deliver the final state to this separate client as well.

        def complete():
            if not prefix.with_suffix(".jsonl").is_file():
                return False
            try:
                frames = records(prefix.with_suffix(".jsonl"))
            except json.JSONDecodeError:
                return False
            return sum(r["rpc"].get("params", {}).get("update", {}).get("stopReason") == "end_turn"
                       for r in frames) >= 3

        wait(complete, reader)
        if gui:
            print("Both tabs received their replies. Close only this test window.", flush=True)
            wait(lambda: reader.poll() is not None)
        else:
            reader.stdin.close()
        require(reader.wait(15) == 0, "Editor process failed.")
        cutoff = min(cutoff, time.monotonic() + 15)
        wait(lambda: prefix.with_suffix(".closed").exists() or gui and bridge_exited(prefix))
    finally:
        (home / "pilot.finished").touch()
        if not gui:
            reader.stdin.close()
    (home / "pilot-done.continue").touch(exist_ok=False)


def run(gui, live):
    require(os.name == "nt" and all(path.is_file() for path in (RUNNER, SERVICE, FAKE)),
            "Build the Windows Release tests first.")
    if gui:
        require((Path(os.environ["LOCALAPPDATA"]) / "Programs/Zed Gorynych/Zed.exe").is_file(), "Zed not found.")
    if live:
        entry = Path(os.environ.get("GORYNYCH_CODEX_DIALOGUE_ENTRY", ""))
        require(os.environ.get("GORYNYCH_LIVE") == "1" and entry.is_absolute() and entry.is_file(),
                "The live pair needs GORYNYCH_LIVE=1 and an explicit Codex adapter.")
    home = run_folder(uuid.uuid4().hex)
    home.mkdir(parents=True)
    results = REPO / "TestResults" / ("pilot-editor-" + home.name)
    results.mkdir(parents=True)
    print(f"Evidence {home}\nRunner {results}", flush=True)
    env = dict(observer_environment(), GORYNYCH_TEST_PEER_WINDOWS=home.name, GORYNYCH_TEST_PEER_PARENT="codex-pair",
               GORYNYCH_TEST_NATIVE_EXE=str(SERVICE), GORYNYCH_TEST_FAKE_CLAUDE=str(FAKE), DOTNET_PROCESSOR_COUNT="2")
    if live:
        env.update(GORYNYCH_LIVE="1", GORYNYCH_LIVE_RESUMED_PAIR="codex-pair")
    method = "NativeProcessPilotPeersResumeLive" if live else "NativeProcessPilotPeersSteerOnOneHost"
    cmd = [RUNNER, "--filter", "FullyQualifiedName~" + method, "--report-trx",
           "--report-trx-filename", "test.trx", "--results-directory", results]
    with (results / "test.log").open("xb") as log, subprocess.Popen(
            cmd, cwd=REPO, env=env, stdout=log, stderr=subprocess.STDOUT) as test:
        try:
            observe(home, test, gui)
            require(test.wait(120) == 0, "Coordinator test failed.")
        finally:
            if test.poll() is None:
                (home / "abort").touch()
    cases = ET.parse(results / "test.trx").findall(".//{*}UnitTestResult")
    require(len(cases) == (1 if live else 2) and all(t.get("outcome") == "Passed"
            and t.get("testName", "").partition(" ")[0] == method for t in cases), "Incomplete test run.")
    check(home, "zed" if gui else "pair-check")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--open", action="store_true", help="Open a disposable Zed window.")
    parser.add_argument("--live", action="store_true", help="Create two new isolated native Codex test conversations.")
    parser.add_argument("--check", type=Path, help="Check a previous observation offline.")
    parser.add_argument("--bridge", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.check or args.bridge:
        require(not (args.open or args.live or args.check and args.bridge), "Conflicting options.")
        if args.check:
            require(args.check.resolve() == run_folder(args.check.name), "Use a private test folder.")
            check(args.check.resolve())
        else:
            bridge(run_folder(args.bridge))
    else:
        run(args.open, args.live)


if __name__ == "__main__":
    main()
