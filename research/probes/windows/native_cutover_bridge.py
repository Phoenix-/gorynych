"""Two-root ACP v2 stdio gate for a single operator-owned pilot. No transcript or prompt log."""

import json
import os
from pathlib import Path
import subprocess
import sys
import threading
import time
import uuid

if __name__ == "__main__" and sys.flags.isolated:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from native_cutover_process import (Endpoint, Pair, NO_WINDOW, alive, isolation, native_args,
                                    process_key, protect_old, status)
from native_cutover_store import digest, read_json
from native_switch_review import require

WRITES = {"session/prompt", "_session/steering"}
VIEWS = ("idle", "running", "requires_action", "unknown")


def publish(path, value):
    """Only this process writes its own evidence file. Never store JSON-RPC payloads."""
    temporary = path.with_suffix(".tmp")
    with temporary.open("x", encoding="utf-8") as target:
        json.dump(value, target)
    for attempt in range(10):
        try:
            os.replace(temporary, path)
            return
        except PermissionError:
            if attempt == 9:
                raise
            time.sleep(.025)


class Openings:
    def __init__(self, pair):
        self.pair = pair
        self.opening = {}
        self.open = {}
        self.writes = {}
        self.sent = self.accepted = self.declined = self.unknown = 0

    def request(self, frame, enabled):
        args = frame.get("params") or {}
        method = frame.get("method")
        root = args.get("sessionId")
        key = frame.get("id")
        if method is None:
            # Editor replies to agent requests, e.g. a permission decision.
            return "id" in frame and ("result" in frame or "error" in frame)
        if method == "initialize":
            return args.get("protocolVersion") == 2
        if method in ("session/list", "$/cancel_request"):
            return True
        if root not in self.pair.roots:
            return False
        if method == "session/resume":
            if (type(key) not in (int, str) or key in self.opening or root in self.opening.values()
                    or args.get("replayFrom") != {"type": "start"} or args.get("mcpServers")
                    or Path(args.get("cwd", "")) != self.pair.roots[root]):
                return False
            self.opening[key] = root
            self.open[root] = dict(complete=False, answered=False, activity="unknown", background=None)
            return True
        if method == "session/close":
            self.open.pop(root, None)
            return True
        if method in WRITES or method == "session/cancel":
            if not enabled or not self.open.get(root, {}).get("answered"):
                return False
            if method in WRITES:
                if type(key) not in (int, str) or key in self.writes or args.get("idempotencyKey") is not None:
                    return False
                self.writes[key] = method
                self.sent += 1
            return True
        return False

    def incoming(self, frame):
        """Return whether an observable boundary changed. Ignore child updates for root admission."""
        if frame.get("method") == "session/update":
            args = frame["params"]
            item = self.open.get(args.get("sessionId"))
            if item is None:
                return False
            row = args["update"]
            if row["sessionUpdate"] == "replay_complete":
                require(not item["complete"], "Unexpected additional replay")
                item["complete"] = True
                return True
            if row["sessionUpdate"] == "state_update" and item["complete"]:
                activity = row.get("state")
                background = row.get("background")
                item.update(activity=activity if activity in VIEWS else "unknown",
                            background=len(background) if isinstance(background, list) else None)
                return True
            return False
        if "method" in frame or "id" not in frame:
            return False
        key = frame["id"]
        root = self.opening.pop(key, None)
        if root is not None:
            item = self.open.get(root)
            if item is not None:
                result = frame.get("result")
                if isinstance(result, dict) and result.get("sessionId") == root and item["complete"]:
                    item["answered"] = True
                else:
                    self.open.pop(root, None)
            return True
        if key in self.writes:
            method = self.writes.pop(key)
            result = frame.get("result")
            if not isinstance(result, dict):
                self.unknown += 1
            elif method == "session/prompt" and isinstance(result.get("messageId"), str) and result["messageId"].strip():
                self.accepted += 1
            elif method == "_session/steering" and result.get("outcome") == "injected":
                self.accepted += 1
            elif method == "_session/steering" and result.get("outcome") == "promptRequired":
                self.declined += 1
            else:
                self.unknown += 1
            return True
        return False

    def view(self):
        return dict(roots=self.open, sent=self.sent, accepted=self.accepted, uncertain=self.unknown,
                    inFlight=len(self.writes), declined=self.declined)


def load_plan(plan):
    previous = Endpoint(Path(plan["previous"]), plan["originalPipe"], Path(plan["originalData"]))
    endpoint = Endpoint(Path(plan["service"]), plan["pipe"], Path(plan["run"]) / "runtime")
    pair = Pair(plan["first"], Path(plan["cwd1"]), plan["second"], Path(plan["cwd2"]))
    pair.validate()
    require(previous.pipe != endpoint.pipe and previous.exe != endpoint.exe and
            not endpoint.data.is_relative_to(previous.data), "Conflicting installations")
    return previous, endpoint, pair


def main(run):
    config = read_json(run / "bridge.json")
    previous, endpoint, pair = load_plan(config)
    owner = config["controller"]
    service = config["instance"]
    entry = Path(config["entry"])
    require(Path(config["run"]) == run and digest(endpoint.exe) == config["serviceHash"]
            and digest(entry) == config["entryHash"], "Pilot package changed")
    protect_old(previous)
    env = isolation()

    def permitted():
        return (not (run / "closed").exists() and alive(owner) and alive(service)
                and alive(config["coordinator"]))

    require(permitted(), "Pilot window has ended")
    status(endpoint, env, service[0])
    path = run / "views" / (uuid.uuid4().hex + ".json")
    state = Openings(pair)
    observer = process_key(os.getpid())
    lock = threading.Lock()
    finished = threading.Event()
    bridge = subprocess.Popen(native_args(endpoint, pair, entry), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.DEVNULL, env=env, cwd=run, creationflags=NO_WINDOW)

    def save(connected=True):
        publish(path, dict(**state.view(), reader=observer, service=service, connected=connected))

    def send(data):
        sys.stdout.buffer.write(data)
        sys.stdout.buffer.flush()

    def read_editor():
        try:
            # This private descriptor avoids blocking interpreter shutdown if Zed stays up.
            with os.fdopen(os.dup(sys.stdin.fileno()), "rb") as stream:
                for raw in stream:
                    frame = json.loads(raw)
                    require(frame.get("jsonrpc") == "2.0", "Malformed editor input")
                    method = frame.get("method")
                    with lock:
                        if finished.is_set() or not permitted():
                            break
                        write = method in WRITES or method == "session/cancel"
                        enabled = write and (run / "enabled").is_file() and not (run / "drain").exists()
                        if enabled:
                            protect_old(previous)
                        if not state.request(frame, enabled):
                            if "id" in frame and method:
                                error = dict(code=-32601, message="Open the two selected pilot sessions and enable input first.")
                                send((json.dumps(dict(jsonrpc="2.0", id=frame["id"], error=error)) + "\n").encode())
                            continue
                        if write or method in ("session/close", "session/resume"):
                            save()
                    bridge.stdin.write(raw)
                    bridge.stdin.flush()
        except (OSError, ValueError, TypeError, KeyError, AttributeError):
            pass
        finally:
            finished.set()

    def withdraw():
        try:
            while not finished.wait(.25) and permitted():
                pass
        finally:
            finished.set()
            bridge.stdin.close()

    try:
        save()
        threading.Thread(target=withdraw, daemon=True).start()
        threading.Thread(target=read_editor, daemon=True).start()
        for raw in bridge.stdout:
            frame = json.loads(raw)
            with lock:
                changed = state.incoming(frame)
                send(raw)
                if changed:
                    save()
    finally:
        finished.set()
        with lock:
            save(connected=False)
        bridge.stdout.close()
        bridge.wait(timeout=30)


if __name__ == "__main__":
    try:
        main(Path(sys.argv[1]).resolve(strict=True))
    except Exception:
        # A JSON parser or an OS error can contain data from the private session.
        print("Pilot bridge unavailable. Check the operator console.", file=sys.stderr)
        sys.exit(1)
