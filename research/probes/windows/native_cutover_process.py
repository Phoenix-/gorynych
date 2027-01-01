"""Launch and inspect a dedicated local Codex pilot and its operator-owned peer coordinator."""

from dataclasses import dataclass
import json
import os
from pathlib import Path
import queue
import re
import subprocess
import threading
import time
import uuid

from native_cutover_store import absolute_directory, ordinary
from native_switch_review import require

ADAPTER = "codex-acp"
QUIET = ("turnRunning", "agentTurn", "promptsOnTheirWay", "pendingRequests")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


@dataclass(frozen=True)
class Endpoint:
    exe: Path
    pipe: str
    data: Path

    def command(self, verb):
        return [str(self.exe), verb, "--pipe", self.pipe, "--data", str(self.data)]


@dataclass(frozen=True)
class Pair:
    first: str
    cwd1: Path
    second: str
    cwd2: Path

    @property
    def roots(self):
        return {self.first: self.cwd1, self.second: self.cwd2}

    def validate(self):
        require(len(self.roots) == 2, "Two different roots required")
        for root, path in self.roots.items():
            value = uuid.UUID(root)
            require(str(value) == root and value.int and absolute_directory(path) == path, "Invalid native target")


def isolation(env=None):
    child = dict(os.environ if env is None else env)
    child["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1"
    return child


def command(args, env, *, capture=False, timeout=90):
    # Neither a command line nor its stderr is safe to include in a failure report.
    try:
        process = subprocess.run(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE if capture else subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, env=env, creationflags=NO_WINDOW, timeout=timeout)
    except (OSError, subprocess.SubprocessError):
        raise ValueError("Management command did not finish. Check ownership before continuing.") from None
    require(process.returncode != 4, "Safe stop refused active work")
    require(process.returncode == 0, "Management command failed. Check service and host state.")
    return process.stdout


def status(endpoint, env, expected_pid=None):
    """Ask the current process directly with the management client's ACP handshake.

    The human-facing CLI summary drops the AHP client count. Redirected
    output can also use a legacy console encoding on Windows. The standard
    pipe response keeps the original UTF-8 data and session boundaries.
    """
    import ctypes
    from ctypes import wintypes
    import io
    import msvcrt

    require(re.fullmatch(r"[a-zA-Z0-9._-]+", endpoint.pipe), "Unexpected pipe name")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.GetNamedPipeServerProcessId.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.ULONG)]
    path = "\\\\.\\pipe\\" + endpoint.pipe
    with open(path, "r+b", buffering=0) as pipe:
        actual = wintypes.ULONG()
        require(kernel.GetNamedPipeServerProcessId(msvcrt.get_osfhandle(pipe.fileno()), ctypes.byref(actual))
                and (expected_pid is None or actual.value == expected_pid), "Wrong service process")
        reader = io.BufferedReader(pipe)

        def call(key, method, params):
            body = json.dumps(dict(jsonrpc="2.0", id=key, method=method, params=params)).encode() + b"\n"
            require(pipe.write(body) == len(body), "Cannot send status query")
            while True:
                result = read_line(reader, 15, limit=16 * 1024 * 1024)
                if "id" not in result:
                    continue
                require(result.get("id") == key and isinstance(result.get("result"), dict), "Missing status reply")
                return result["result"]

        call(1, "initialize", {"protocolVersion": 1, "clientInfo": {"name": "gorynych-status", "version": "1"}})
        state = call(2, "_gorynych/status", {})
    require(state["processId"] == actual.value and Path(state["dataDirectory"]) == endpoint.data
            and Path(state["processPath"]) == endpoint.exe and state["hosts"] is True
            and not state["restarting"] and state["build"], "Wrong source, host mode or generation")
    require(type(state["clients"]) is int and state["clients"] >= 1 and
            isinstance(state["sessionDetails"], list), "Incomplete status")
    ahp = state.get("ahp")
    require(ahp is None or (type(ahp["port"]) is int and ahp["port"] > 0 and not ahp["error"]),
            "Review AHP listener before stopping")
    return state


def quiet(facts, *, alone=True):
    # The status request and a running AHP listener each count as one internal ACP client.
    ahp = facts.get("ahp")
    if alone:
        require(not ahp or not ahp["clients"] and not ahp["open"], "An AHP editor or chat remains open")
        require(facts["clients"] == 1 + int(ahp is not None), "Close the connected clients first")
    require(not facts["pendingRequests"], "A question or approval needs attention")
    require(not facts["maintenance"]["stopInProgress"] and not facts["maintenance"]["stoppingAgents"],
            "Service is changing availability")
    for session in facts["sessionDetails"]:
        require(not any(session[key] for key in QUIET) and not session["blockers"]
                and (not alone or session["users"] == 0), "Active work, approval or attached reader")
    for adapter in facts["agents"]:
        for host in adapter["hosts"]:
            require(not host["turns"] and not host["stopping"], "Adapter is busy")


def host_pids(facts):
    return [host["processId"] for agent in facts["agents"] for host in agent["hosts"]]


def native_args(endpoint, pair, entry, pins=None):
    """Only serve receives the two one-use pin hashes. A bridge never receives one."""
    pair.validate()
    require(re.fullmatch(r"gyn207-[0-9a-f]{32}", endpoint.pipe) and endpoint.data.is_absolute(),
            "Invalid private pipe or data path")
    args = [*endpoint.command("serve" if pins is not None else "acp"), "--agents", ADAPTER,
            "--default-agent", ADAPTER, "--hosts", "on", "--upstream-acp-v2", ADAPTER,
            "--no-peers", "--no-channel", "--codex-acp-executable", str(entry),
            "--native-test-mode", "pilot"]
    for root in pair.roots:
        args += ["--native-test-write-root", root]
    if pins is None:
        args += ["--agent", ADAPTER]
    else:
        verify_pins(pins)
        for pin in pins:
            args += ["--native-test-peer-pin", pin]
    return args


def verify_pins(pins):
    require(isinstance(pins, list) and len(pins) == 2 and pins[0] != pins[1]
            and all(isinstance(p, str) and re.fullmatch(r"[A-F0-9]{64}", p) for p in pins),
            "Expected two distinct issuer pins")


def read_line(stream, timeout, *, limit=-1):
    """Read one bounded control frame or one ordinary ACP line with a deadline."""
    box = queue.Queue(1)

    def receive():
        try:
            box.put(stream.readline(limit))
        except (OSError, ValueError):
            box.put(b"")

    threading.Thread(target=receive, daemon=True).start()
    try:
        data = box.get(timeout=timeout)
    except queue.Empty:
        raise ValueError("Reply deadline reached") from None
    require(data.endswith(b"\n"), "Missing or incomplete reply")
    return json.loads(data)


def check_status(packet, pair, *, initial=False):
    require(isinstance(packet, dict) and type(packet.get("ok")) is bool, "Invalid coordinator response")
    if not packet["ok"]:
        err = packet.get("error")
        raise ValueError("Coordinator refused " + (err if isinstance(err, str) and
                         re.fullmatch("[a-z_]{1,48}", err) else "unknown_error"))
    state = packet["state"]
    require(state in ("prepared", "bound", "ready", "stopped"), "Unexpected coordinator state")
    if initial:
        require(state == "prepared", "Coordinator was already used")
        verify_pins(packet.get("pins"))
    else:
        require("pins" not in packet, "Unexpected new pins")
    for key in ("attached", "pending", "uncertain", "inFlight", "delivered"):
        require(type(packet[key]) is int and packet[key] >= 0, "Invalid coordinator counter")
    connected = state in ("bound", "ready")
    require(packet["attached"] == (2 if connected else 0) and
            [r["id"] for r in packet["roots"]] == list(pair.roots), "Peer identities changed")
    for target in packet["roots"]:
        bg = target["background"]
        require(type(target.get("held", False)) is bool and target["connected"] is connected
                and (bg is None or type(bg) is int and bg >= 0)
                and target["activity"] in ("unknown", "running", "idle", "requires_action"),
                "Invalid peer observation")
    return packet


def quiet_pair(packet, *, connected=True):
    require(not any(packet[key] for key in ("pending", "uncertain", "inFlight")),
            "The pilot queue still needs attention")
    if connected:
        require(all(r["connected"] and r["activity"] == "idle" and r["background"] == 0
                    for r in packet["roots"]), "Both connections need explicit idle without background work")


class Coordinator:
    """One direct coordinator. Commands are never retried, including on an ambiguous reply."""

    def __init__(self, executable, endpoint, pair, mailbox, env):
        pair.validate()
        require(mailbox.parent == endpoint.data.parent and mailbox != endpoint.data
                and not mailbox.exists() and not endpoint.data.exists(), "Use two fresh private directories")
        absolute_directory(mailbox.parent)
        args = [executable, "--service", endpoint.exe, "--pipe", endpoint.pipe, "--data", mailbox]
        for root, cwd in pair.roots.items():
            args.extend(["--root", root, "--cwd", cwd])
        self.pair = pair
        self.process = subprocess.Popen(args, cwd=mailbox.parent, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                        stderr=subprocess.DEVNULL, creationflags=NO_WINDOW, env=env)
        self.closed = False
        try:
            packet = check_status(read_line(self.process.stdout, 25, limit=16384), pair, initial=True)
            quiet_pair(packet, connected=False)
            require(not packet["delivered"], "Use a fresh queue")
            self.pins = packet["pins"]
        except BaseException:
            self.release()
            raise

    def ask(self, line, expected=None):
        require(not self.closed and (line in ("status", "enable", "stop")
                or re.fullmatch(r"attach [1-9][0-9]*", line)), "Invalid coordinator command")
        try:
            self.process.stdin.write((line + "\n").encode("ascii"))
            self.process.stdin.flush()
            raw = read_line(self.process.stdout, 500 if line.startswith("attach ") else 30, limit=16384)
        except BaseException:
            self.release()
            raise
        packet = check_status(raw, self.pair)
        require(not expected or packet["state"] == expected, "Unexpected coordinator phase")
        return packet

    def release(self):
        if not self.closed:
            self.closed = True
            try:
                self.process.stdin.close()
            except OSError:
                pass
            self.process.wait(timeout=35)
            self.process.stdout.close()

    def stop(self):
        try:
            packet = self.ask("stop", "stopped")
        finally:
            self.release()
        require(self.process.returncode == 0, "Coordinator did not finish cleanly")
        quiet_pair(packet, connected=False)
        return packet


def launch(endpoint, pair, entry, pins, env):
    ordinary(endpoint.exe)
    ordinary(entry)
    args = native_args(endpoint, pair, entry, pins)
    endpoint.data.mkdir()
    return subprocess.Popen(args, cwd=endpoint.data.parent, stdin=subprocess.DEVNULL,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=NO_WINDOW, env=env)


def wait_ready(endpoint, process, env):
    deadline = time.monotonic() + 40
    while time.monotonic() < deadline and process.poll() is None:
        try:
            return status(endpoint, env, process.pid)
        except (OSError, ValueError, KeyError):
            time.sleep(0.2)
    raise ValueError("Private service did not become ready")


def process_key(pid):
    """Distinguish a live Windows process from reuse of its numeric PID."""
    import ctypes
    from ctypes import wintypes

    require(os.name == "nt" and type(pid) is int and 0 < pid < 2**32, "Windows process required")
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(wintypes.FILETIME)] * 4
    kernel.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
    handle = kernel.OpenProcess(0x1000 | 0x100000, False, pid)  # QueryLimitedInformation and Synchronize
    if not handle:
        if ctypes.get_last_error() == 87:  # no process with this ID
            return None
        raise ValueError("Cannot verify process ownership")
    try:
        frames = [wintypes.FILETIME() for _ in range(4)]
        require(kernel.GetProcessTimes(handle, *frames), "Cannot verify process time")
        result = kernel.WaitForSingleObject(handle, 0)
        require(result in (0, 258), "Cannot check process")
        if result == 0:
            return None
        return [pid, frames[0].dwHighDateTime << 32 | frames[0].dwLowDateTime]
    finally:
        kernel.CloseHandle(handle)


def alive(key):
    return isinstance(key, list) and len(key) == 2 and process_key(key[0]) == key


def child_pids():
    """Use the same Windows parent snapshot as Service/ProcessInspector. Keep only numeric IDs."""
    import ctypes
    from ctypes import wintypes

    class Entry(ctypes.Structure):
        _fields_ = [("size", wintypes.DWORD), ("uses", wintypes.DWORD), ("pid", wintypes.DWORD),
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
    require(handle and handle != wintypes.HANDLE(-1).value, "Cannot check descendants")
    try:
        children = {}
        row = Entry(size=ctypes.sizeof(Entry))
        require(kernel.Process32FirstW(handle, ctypes.byref(row)), "Cannot enumerate descendants")
        while True:
            children.setdefault(row.parent, []).append(row.pid)
            if not kernel.Process32NextW(handle, ctypes.byref(row)):
                require(ctypes.get_last_error() == 18, "Incomplete process snapshot")
                return children
    finally:
        kernel.CloseHandle(handle)


def identities(facts, *, descendants=False):
    pids = [facts["processId"], *host_pids(facts)]
    keys = [process_key(pid) for pid in pids]
    require(all(keys), "Service or host changed")
    if descendants:
        # Private shutdown lacks the descendant wait of the installed stop command.
        # Check creation times too. Never signal any of these processes.
        children, seen = child_pids(), set(pids)
        pending = list(keys)
        while pending:
            parent, created = pending.pop()
            for pid in children.get(parent, ()):
                if pid in seen:
                    continue
                seen.add(pid)
                key = process_key(pid)
                if key is not None and key[1] >= created:
                    keys.append(key)
                    pending.append(key)
                elif key is None:
                    pending.append([pid, created])
        require(all(alive(key) for key in keys[:len(pids)]), "Service or host changed during inspection")
    return keys


def pipe_present(name):
    """A busy pipe is also occupied. Never start a service to probe one."""
    import ctypes
    from ctypes import wintypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
    if kernel.WaitNamedPipeW("\\\\.\\pipe\\" + name, 1):
        return True
    error = ctypes.get_last_error()
    require(error in (2, 121, 231), "Cannot verify private pipe")
    return error != 2


def wait_down(endpoint, keys, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if not any(map(alive, keys)) and not pipe_present(endpoint.pipe):
            return
        time.sleep(0.2)
    raise ValueError("A service, host or pipe is still active")


def protect_old(endpoint):
    from native_cutover_store import read_json

    marker = read_json(endpoint.data / "maintenance.json")
    require(marker.get("stoppedAll") is True and isinstance(marker.get("agents"), list)
            and ADAPTER in marker["agents"] and not pipe_present(endpoint.pipe),
            "Original service must be stopped and protected")


def active_pair(facts, pair):
    """A live dashboard is an additional veto. Its user count does not prove a subscription."""
    quiet(facts, alone=False)
    sessions = facts["sessionDetails"]
    require(len(sessions) == 2 and {s["sessionId"] for s in sessions} == set(pair.roots)
            and all(s["agent"] == ADAPTER and s["open"] and s["state"] == "idle" for s in sessions)
            and len(host_pids(facts)) == 1 and len({s["hostId"] for s in sessions}) == 1,
            "Expected both selected roots idle on one host")
