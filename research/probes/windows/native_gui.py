"""Manual ACP v2 exercise in a disposable Zed Gorynych profile (Windows)."""

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import uuid


def write_two_sessions(home, first, second):
    # The two conversations deliberately reuse both message IDs and the
    # question. Only the session ID determines where each answer belongs.
    def item(root, title):
        return {"sessionId": root, "cwd": str(home / "workspace"), "title": title}

    with (home / "pages.jsonl").open("w", encoding="utf-8") as pages:
        for page in [
            {"sessions": [item(first, "Amber report")], "nextCursor": ""},
            {"sessions": [item(str(uuid.uuid4()), "Outside the selection")], "nextCursor": "after/2"},
            {"sessions": [item(second, "Blue report")]},
        ]:
            print(json.dumps(page), file=pages)
    with (home / "histories.jsonl").open("w", encoding="utf-8") as history:
        for session, answer in [(first, "Amber sample 207-A"), (second, "Blue sample 207-B")]:
            for update in [
                {"sessionUpdate": "user_message", "messageId": "same",
                 "content": [{"type": "text", "text": "Read the sample report."}]},
                {"sessionUpdate": "agent_message", "messageId": "answer",
                 "content": [{"type": "text", "text": answer}]},
                {"sessionUpdate": "replay_complete"},
                {"sessionUpdate": "state_update", "state": "idle", "background": []},
            ]:
                print(json.dumps({"sessionId": session, "update": update}), file=history)


def write_pilot(home, amber, blue, locked, excluded):
    # Both writers, one viewer and a negative control appear on the same
    # native page. The operator should see only the three selected rows.
    sessions = []
    with (home / "pilot-events.jsonl").open("w", encoding="utf-8") as history:
        for root, title in zip((amber, blue, locked, excluded), ("Amber", "Blue", "Locked", "Outside")):
            sessions.append({"sessionId": root, "cwd": str(home / "workspace"), "title": title})
            for role, key, text in [("user", "input-1", "Same sample question."),
                                    ("agent", "answer-1", title + " reply 1")]:
                update = {"sessionUpdate": role + "_message", "messageId": key,
                          "content": [{"type": "text", "text": text}]}
                print(json.dumps({"sessionId": root, "update": update}), file=history)
    (home / "pilot.json").write_text(json.dumps(sessions), encoding="utf-8")


def prepare(adapter, viewer, two_sessions=False, pilot=False, *, empty=False, steer=False):
    if steer and (not pilot or empty):
        raise ValueError("Steer requires the populated pilot.")
    if empty and not pilot:
        raise ValueError("An empty selection requires the pilot.")
    if pilot and (viewer or two_sessions):
        raise ValueError("The pilot provides its own access modes.")
    repo = Path(__file__).resolve().parents[3]
    build = "bin/Release/net10.0"
    service = repo / "src/Gorynych.Service" / build / "Gorynych.Service.exe"
    fake = repo / "tests/Gorynych.FakeClaude" / build / "Gorynych.FakeClaude.exe"
    if not service.is_file() or not fake.is_file():
        raise SystemExit("Build tests/Gorynych.Tests in Release first.")

    home = Path(tempfile.mkdtemp(prefix="gorynych-gui-207-")).resolve()
    root = str(uuid.uuid4())
    pipe = "gui-test-207-" + uuid.uuid4().hex
    data = home / "service"
    profile = home / "zed"
    workspace = home / "workspace"
    for folder in (data, profile / "config", workspace):
        folder.mkdir(parents=True)
    (home / "root.txt").write_text(root, encoding="utf-8")
    if not two_sessions and not pilot:
        (home / "work.txt").write_text("interactive", encoding="utf-8")
        (home / "hold-work").touch()
    # The upstream launcher checks for a native executable on PATH. The
    # fixture ignores the path and handles all ACP traffic in its own process.
    (home / (adapter.split("-")[0] + ".exe")).touch()
    if pilot:
        second, locked, outside = (str(uuid.uuid4()) for _ in range(3))
        write_pilot(home, root, second, locked, outside)
        if steer:
            (home / "steering").write_text("chunk" if adapter == "codex-acp" else "ack-first", encoding="utf-8")
            (home / "await-cancel").write_text(root, encoding="utf-8")
        (workspace / "PILOT-207.txt").write_text(
            "Gorynych Test 207. Test workspace only. Use sample text only.\n", encoding="utf-8")
    elif two_sessions:
        second = str(uuid.uuid4())
        write_two_sessions(home, root, second)
    else:
        with (home / "source.jsonl").open("w", encoding="utf-8") as history:
            for role, text in [("user", "Sample request GYN207"), ("agent", "Verified reply ORANGE-207")]:
                print(json.dumps({
                    "sessionUpdate": role + "_message", "messageId": str(uuid.uuid4()),
                    "content": [{"type": "text", "text": text}],
                }), file=history)

    args = [
        "acp", "--agent", adapter, "--pipe", pipe, "--data", str(data),
        "--agents", adapter, "--default-agent", adapter, "--hosts", "on",
        "--no-channel", "--no-peers", "--upstream-acp-v2", adapter,
        f"--{adapter}-executable", str(fake),
    ]
    if pilot:
        args += ["--native-test-mode", "pilot"]
        if not empty:
            args += ["--native-test-write-root", root, "--native-test-write-root", second,
                     "--native-test-root", locked]
    else:
        args += ["--native-test-mode", "read-many" if two_sessions else "read" if viewer else "continue",
                 "--native-test-root", root]
    if two_sessions:
        args += ["--native-test-root", second]
    settings = {
        "feature_flags": {"acp-beta": "on"},
        "auto_update": False, "telemetry": {"diagnostics": False, "metrics": False},
        "restore_on_startup": "none", "load_direnv": "disabled", "confirm_quit": False,
        "title_bar": {"show_onboarding_banner": False},
        "agent": {"threads_sidebar": {"auto_open": True, "position": "left", "default_width": 285},
                  "default_width": 650, "enabled": True},
        "agent_servers": {"Gorynych Test 207": {
            "type": "custom", "command": str(service), "args": args, "auto_import_sessions": True,
        }},
    }
    (profile / "config/settings.json").write_text(json.dumps(settings, indent=2), encoding="utf-8")
    return home, service, pipe


def fixture_environment(home):
    env = dict(os.environ, ZED_STATELESS="1", GORYNYCH_TEST_REQUIRE_ISOLATION="1",
               GORYNYCH_TEST_NATIVE_FIXTURE=str(home), PATH=str(home) + os.pathsep + os.environ["PATH"])
    env.pop("GORYNYCH_TEST_NATIVE_RECORDING", None)
    env.pop("GORYNYCH_TEST_NATIVE_TREE_RECORDING", None)
    env.pop("GORYNYCH_LIVE", None)
    return env


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adapter", choices=["claude-acp", "codex-acp"], default="claude-acp")
    parser.add_argument("--pilot", nargs="?", const="mixed", choices=("mixed", "empty", "steer"),
                        help="Start with two writers and a viewer, an empty selection or an active Steer exercise.")
    parser.add_argument("--viewer", action="store_true", help="Check the read-only composer.")
    parser.add_argument("--two-sessions", action="store_true", help="List two read-only conversations on one bridge.")
    parser.add_argument("--background-seconds", type=int, default=5, metavar="1..45",
                        help="Hold the terminal open for a manual service restart (default 5).")
    parser.add_argument("--open", action="store_true", help="Open the disposable profile in Zed Gorynych.")
    args = parser.parse_args()
    if args.pilot and (args.viewer or args.two_sessions):
        parser.error("--pilot selects its own access modes.")
    if not 1 <= args.background_seconds <= 45:
        parser.error("--background-seconds must be between 1 and 45")
    if os.name != "nt":
        raise SystemExit("This manual probe requires Windows.")
    zed = Path(os.environ["LOCALAPPDATA"]) / "Programs/Zed Gorynych/Zed.exe"
    if args.open and not zed.is_file():
        raise SystemExit(f"Zed Gorynych not found at {zed}")

    home, service, pipe = prepare(args.adapter, args.viewer, args.two_sessions,
                                  pilot=bool(args.pilot), empty=args.pilot == "empty", steer=args.pilot == "steer")
    print(f"Fixture: {home}\nPipe: {pipe}", flush=True)
    if not args.open:
        return
    # A separate user-data directory alone can still reuse an existing
    # editor process. Never send this workspace to the user's running editor.
    env = fixture_environment(home)
    workspace = home / "workspace"
    titles = "'Amber report' and 'Blue report'" if args.two_sessions else "'same question'"
    if args.pilot:
        print(f"Test workspace: {workspace} (PILOT-207.txt).", flush=True)
    if args.pilot == "steer":
        print("Stay in Restricted Mode. Open Amber. Send 'start 207', queue 'update 207', then click Steer once. "
              "Wait for 'received' followed by the input ID. Close this test window.", flush=True)
    elif args.pilot == "empty":
        print("Stay in Restricted Mode. Create two tabs with Gorynych Test 207 and send one line in each. "
              "After restart send the same second line in both.", flush=True)
    elif args.pilot:
        print("Stay in Restricted Mode. Open Amber, Blue and Locked. Send the same line in Amber and Blue. "
              "Create one Gorynych Test 207 tab. Send one line there before and one after restart.", flush=True)
    else:
        print(f"Stay in Restricted Mode. Open {titles} in the threads sidebar.", flush=True)
    if not args.viewer and not args.two_sessions and not args.pilot:
        print(f"Send one test line and choose Reject once. Background output follows in {args.background_seconds}s.",
              flush=True)
    restart = "Pilot restart" if args.pilot else "Optional restart"
    if args.pilot != "steer":
        print(f'{restart} in PowerShell: & "{service}" restart --pipe {pipe} --no-wait', flush=True)
    with subprocess.Popen([zed, "--user-data-dir", home / "zed", "--foreground", workspace],
                          cwd=workspace, env=env) as editor:
        while editor.poll() is None:
            try:
                editor.wait(timeout=0.5)
            except subprocess.TimeoutExpired:
                if (home / "paused").exists() and not (home / "release").exists():
                    try:
                        editor.wait(timeout=args.background_seconds)
                    except subprocess.TimeoutExpired:
                        (home / "release").touch()
    # Use only the pipe created above, even if the editor never connected.
    subprocess.run([service, "shutdown", "--pipe", pipe], cwd=workspace, env=env, timeout=30, check=False)
    print(f"Fixture and local call log retained under {home}")
    if args.pilot:
        checker = Path(__file__).with_name("native_pilot.py")
        layout = {"empty": "--empty ", "steer": "--steer "}.get(args.pilot, "")
        print(f'Check after the full exercise: python "{checker}" {layout}--check "{home}"')


if __name__ == "__main__":
    main()
