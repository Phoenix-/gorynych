"""Read the two adapter catalogs through an isolated installed-style #207 package.

Uses the same two ordinary ACP bridges as Zed. The only upstream operations
allowed here are initialize and session/list. Persist just IDs as hashes,
archive counts and totals after both adapters and shutdown have succeeded.
"""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import uuid

from native_archive import ARCHIVE, HOLDS, PROVIDERS, identity, read_catalog
from native_cutover_process import (Endpoint, NO_WINDOW, command, identities, isolation,
                                    pipe_present, quiet, read_line, status, wait_down)
from native_cutover_store import absolute_directory, read_json, separate, write_json
from native_daily_stage import ENTRY, settings, validate
from native_switch_review import require

INIT = {"protocolVersion": 2, "info": {"name": "gorynych-local-list", "version": "1"}, "capabilities": {}}
METHODS = {"initialize", "session/list"}


@contextmanager
def bridge(endpoint, provider, env):
    require(provider in (*PROVIDERS, "omp"), "Unexpected provider")
    args = [*endpoint.command("acp"), "--agent", provider]
    with subprocess.Popen(args, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, cwd=endpoint.data, creationflags=NO_WINDOW) as child:
        request_id = 0

        def request(method, params, *, refused=False):
            nonlocal request_id
            require(method in METHODS, "List-only bridge")
            request_id += 1
            query = dict(jsonrpc="2.0", id=request_id, method=method, params=params)
            child.stdin.write(json.dumps(query).encode("utf-8") + b"\n")
            child.stdin.flush()
            end = time.monotonic() + 120
            while True:
                left = end - time.monotonic()
                require(left > 0, "Catalog request timeout")
                response = read_line(child.stdout, left)
                require(response.get("jsonrpc") == "2.0", "Malformed ACP frame")
                if "id" not in response:
                    require(response.get("method") != "session/update", "Unexpected history during list")
                    continue
                require(response["id"] == request_id and "method" not in response, "Unexpected ACP request")
                if refused:
                    require("result" not in response and response.get("error", {}).get("code") == -32602,
                            "Unavailable provider did not reject initialize")
                    return None
                require("error" not in response and isinstance(response.get("result"), dict),
                        f"ACP operation failed for {provider} during {method}")
                return response["result"]

        try:
            yield request
        finally:
            try:
                child.stdin.close()
                code = child.wait(timeout=20)
            except (OSError, subprocess.TimeoutExpired):
                # Stop only our own stateless list client. Never terminate
                # a service, adapter, editor or another process by name.
                if child.poll() is None:
                    child.kill()
                child.wait(timeout=10)
                raise ValueError("Isolated catalog reader stalled on EOF") from None
        require(code == 0, "Unexpected list client exit")


def inventory(request, provider, flags):
    result = request("initialize", INIT)
    require(result.get("protocolVersion") == 2, "Expected ACP v2")
    flags_v2 = result["capabilities"]["_meta"]
    require(flags_v2.get("gorynych/archive") is True and flags_v2.get("gorynych/sessionsChanged") is True
            and result["_meta"]["steering"]["supported"] is True, "Missing editor capabilities")
    cursors, ids, hidden = set(), set(), set()
    pages, cursor = 0, None
    while True:
        params = {"_meta": {"gorynych/includeArchived": True}}
        if cursor is not None:
            params["cursor"] = cursor
        page = request("session/list", params)
        pages += 1
        require(isinstance(page.get("sessions"), list), "Missing session page")
        for item in page["sessions"]:
            key = item.get("sessionId")
            require(isinstance(key, str) and key and isinstance(item.get("cwd"), str)
                    and Path(item["cwd"]).is_absolute(), "Missing native root identity")
            token = identity(key)
            require(token not in ids, "Repeated native session in one listing")
            ids.add(token)
            meta = item.get("_meta", {})
            require(meta.get("gorynych/agent") == provider, "Wrong provider")
            archived = (provider, key) in flags
            require(meta.get("gorynych/archived") is archived, "Missing or inconsistent archive flag")
            if archived:
                hidden.add(token)
        cursor = page.get("nextCursor")
        if cursor is None:
            break
        require(isinstance(cursor, str) and cursor not in cursors, "Invalid listing cursor")
        cursors.add(cursor)
    return ids, dict(pages=pages, count=len(ids), archived=len(hidden), visible=len(ids - hidden))


def list_both(endpoint, env, flags):
    def read(provider):
        with bridge(endpoint, provider, env) as send:
            return inventory(send, provider, flags)

    with ThreadPoolExecutor(max_workers=2) as pool:
        reports = list(pool.map(read, PROVIDERS))
    require(reports[0][0].isdisjoint(reports[1][0]), "Adapter identities overlap")
    with bridge(endpoint, "omp", env) as send:
        send("initialize", INIT, refused=True)
    return dict(zip(PROVIDERS, reports, strict=True))


def fixture_data(folder):
    """Claim only the empty directory created by this isolated listing or rehearsal."""
    absolute_directory(folder.parent)
    folder.mkdir(mode=0o700)
    # Same identity note as DataFolder.Claim. It must precede settings
    # on a non-default pipe. The service still applies its own DACL.
    with (folder / ".gorynych-data").open("x", encoding="utf-8", newline="\n") as marker:
        marker.write("Gorynych's data folder: the service keeps its sessions, tokens and logs here, for this user alone.\n")


def require_no_work(facts):
    quiet(facts)
    require(not facts["sessionDetails"], "Listing opened a session")
    native = facts["_meta"]["gorynych/nativeSessions"]
    require(native["archive"] is True and native["peers"] == "on", "Native service failed to initialize")
    for field in ("openings", "pending", "inFlight", "uncertain", "rejected"):
        require(native[field] == 0, "Unexpected peer activity during a read-only listing")
    return native


def inspect(package, sha256, output, seed=None, baseline=None):
    require(os.name == "nt" and sys.version_info >= (3, 13), "Private listing requires Python 3.13+ on Windows")
    require(output.is_absolute() and ".." not in output.parts and not output.exists(), "Use a fresh output directory")
    for root in (package, seed, baseline):
        if root is not None:
            separate(root, output)
    validate(package, sha256)
    output.mkdir(mode=0o700)
    data = output / "data"
    fixture_data(data)
    flags = set()
    if seed is not None:
        for path in (ARCHIVE, HOLDS):
            value = read_json(seed / path)
            (data / path.parent).mkdir(mode=0o700)
            write_json(data / path, value)
            if path == ARCHIVE:
                flags = set(map(tuple, value["roots"]))
    write_json(data / "settings.json", settings(package))
    endpoint = Endpoint(package / ENTRY, "gyn207-" + uuid.uuid4().hex, data)
    env = isolation()
    require(not pipe_present(endpoint.pipe), "Isolated pipe already occupied")
    facts = None
    started = time.monotonic()
    try:
        # Both ordinary acp bridges race a cold launch, with no controller.
        reports = list_both(endpoint, env, flags)
    finally:
        if pipe_present(endpoint.pipe):
            for i in range(50):
                facts = status(endpoint, env)
                if facts["clients"] == 1:
                    break
                time.sleep(.1)
            quiet(facts)
            owned = identities(facts, descendants=True)
            command([str(endpoint.exe), "shutdown", "--pipe", endpoint.pipe], env)
            wait_down(endpoint, owned)
    require(facts is not None, "Missing isolated service after listing")
    service = require_no_work(facts)
    if seed is not None:
        require(service["held"] == len(read_json(seed / HOLDS)["roots"]), "Incorrect stop count")
    require(not (data / "gorynych.db").exists() and not (data / "journal").exists(), "Unexpected legacy store")
    prior = read_catalog(baseline) if baseline is not None else None
    for provider, (ids, counts) in reports.items():
        require(ids, "Unexpected empty adapter catalog")
        if prior is not None:
            require(prior[provider] <= ids, "A previously listed root is missing")
            counts["new"] = len(ids - prior[provider])
    for provider, (ids, _) in reports.items():
        with (output / (provider + ".sha256")).open("x", encoding="ascii", newline="\n") as out:
            for value in sorted(ids):
                out.write(value + "\n")
    summary = {"providers": {agent: rec for agent, (_, rec) in reports.items()}, "held": service["held"],
               "service": sha256, "build": facts["build"], "durationMs": round((time.monotonic() - started) * 1000)}
    write_json(output / "catalog.json", summary)
    return summary


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True, type=Path)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--seed", type=Path)
    parser.add_argument("--baseline", type=Path)
    args = parser.parse_args()
    try:
        print(json.dumps(inspect(args.package, args.sha256.lower(), args.output, args.seed, args.baseline)))
    except (OSError, ValueError, KeyError, TypeError) as exc:
        # An erroneous adapter frame can include user data.
        if type(exc) is ValueError and exc.args and isinstance(exc.args[0], str):
            print(str(exc)[:180], file=sys.stderr)
        else:
            print(f"Catalog check failed ({type(exc).__name__})", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
