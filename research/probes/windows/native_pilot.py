"""Check the pilot through the generated editor command on Windows."""

import argparse
import asyncio
from collections import Counter, defaultdict
import json
import os
from pathlib import Path
import subprocess

from native_gui import fixture_environment, prepare
from native_pilot_check import check as check_fixture, check_steer


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


async def exercise(bridge, workspace, restart, empty, steer=False):
    # This fixture has one request in flight. Updates can precede its answer
    # or arrive on another tab. The same message ID occurs in multiple tabs.
    updates = defaultdict(list)
    sequence = 0

    async def receive():
        row = await bridge.stdout.readline()
        require(row, "The stdio bridge disconnected.")
        frame = json.loads(row)
        if frame.get("method") == "session/update":
            params = frame["params"]
            updates[params["sessionId"]].append(params["update"])
        return frame

    async def request(method, params, *, refused=False):
        nonlocal sequence
        sequence += 1
        frame = dict(jsonrpc="2.0", id=sequence, method=method, params=params)
        bridge.stdin.write((json.dumps(frame) + "\n").encode())
        await bridge.stdin.drain()
        while True:
            answer = await receive()
            if "id" in answer:
                require(answer["id"] == sequence and "method" not in answer, "Unexpected RPC on the test connection.")
                require(("error" in answer) == refused, f"Unexpected response to {method} ({answer})")
                return answer.get("result")

    async def wait_until(condition):
        while not condition():
            require("id" not in await receive(), "Unsolicited request or duplicate response.")

    def history(root):
        return [(u["sessionUpdate"], u["messageId"], u["content"][0]["text"]) for u in updates[root]
                if u["sessionUpdate"] in ("user_message", "agent_message")]

    init = await request("initialize", {
        "protocolVersion": 2, "info": {"name": "pilot-check", "version": "1"},
        "capabilities": {"_meta": {"gorynych/serviceGroups": True}},
    })
    require(init["protocolVersion"] == 2, "Expected ACP v2.")
    listed = (await request("session/list", {}))["sessions"]
    roots = {s["title"]: s["sessionId"] for s in listed}
    existing = () if empty else ("Amber", "Blue", "Locked")
    require(len(listed) == len(set(roots.values())) == len(existing) and set(roots) == set(existing),
            "Incorrect pilot selection.")
    expected = {}
    for title, root in roots.items():
        reply = await request("session/resume", dict(sessionId=root, cwd=workspace, replayFrom={"type": "start"}))
        mode = (reply.get("_meta") or {}).get("gorynych/interactivity")
        require((mode == "read-only") == (title == "Locked"), f"Wrong access for {title}.")
        if steer:
            require(reply["_meta"]["gorynych/steering"] == (title != "Locked"), "Wrong steering grant.")
        expected[root] = [("user_message", "input-1", "Same sample question."),
                          ("agent_message", "answer-1", title + " reply 1")]
        require(history(root) == expected[root], f"Wrong initial history for {title}.")
        require(sum(u["sessionUpdate"] == "replay_complete" for u in updates[root]) == 1, "Missing replay boundary.")

    if steer:
        require(init["_meta"]["steering"]["supported"] and init["capabilities"]["_meta"]["gorynych/steeringEcho"],
                "Editor connection did not negotiate a steering echo.")
        amber = roots["Amber"]
        start = len(updates[amber])
        initial = await request("session/prompt", dict(sessionId=amber, prompt=[dict(type="text", text="start 207")]))
        await wait_until(lambda: any(u.get("state") == "running" for u in updates[amber][start:]))
        change = dict(prompt=[dict(type="text", text="update 207")],
                      _meta={"steering": {"idleBehavior": "promptRequired"}, "gorynych/promptId": "edit-207"})
        await request("_session/steering", dict(sessionId=roots["Locked"], **change), refused=True)
        idle = await request("_session/steering", dict(sessionId=roots["Blue"], **change))
        require(idle == {"outcome": "promptRequired", "reason": "noRunningTurn"}, "Unexpected idle start.")
        result = await request("_session/steering", dict(sessionId=amber, **change))
        require(result == {"outcome": "injected"}, "No native Steer or private metadata escaped.")
        await wait_until(lambda: any(u.get("stopReason") == "end_turn" for u in updates[amber][start:]))
        live = [u for u in updates[amber][start:] if u["sessionUpdate"] in
                ("user_message", "user_message_chunk", "agent_message")]
        require(len(live) == 3 and live[0]["messageId"] == initial["messageId"] == "input-2"
                and live[0]["content"][0]["text"] == "start 207", "Unexpected turn.")
        body = live[1]["content"]
        key = live[1]["messageId"]
        require(key and key != live[0]["messageId"] and (body[0] if isinstance(body, list) else body)["text"] == "update 207"
                and live[2]["content"][0]["text"] == f"received {key}", "Wrong echo or answer.")
        require(all(not set(u.get("_meta") or {}).intersection(
            ("gorynych/promptId", "gorynych/steered", "gorynych/steeringMessageId")) for u in live),
            "The adapter supplied private correlation metadata to the editor.")
        for root in roots.values():
            await request("session/close", dict(sessionId=root))
        require(set(updates) == set(expected) and all(history(root) == expected[root] and
                not any(u["sessionUpdate"] == "user_message_chunk" for u in updates[root])
                for root in roots.values() if root != amber), "A different tab received input.")
        return roots, existing, ()

    sample = "same pilot input"
    created = ("New sample 5", "New sample 6") if empty else ("New sample 5",)

    async def send(title):
        root = roots[title]
        locked = title == "Locked"
        start = len(updates[root])
        result = await request("session/prompt", dict(sessionId=root, prompt=[dict(type="text", text=sample)]),
                               refused=locked)
        if locked:
            return
        n = len(expected[root]) // 2 + 1
        require(result["messageId"] == f"input-{n}", "Unexpected adapter ID.")
        await wait_until(lambda: any(u.get("stopReason") == "end_turn" for u in updates[root][start:]))
        expected[root] += [("user_message", result["messageId"], sample),
                           ("agent_message", f"answer-{n}", f"{title} reply {n}")]
        require(history(root) == expected[root], f"Incorrect delivery in {title}.")

    def verify_tabs():
        require(set(updates) == set(expected), "Unexpected tab on the bridge.")
        for title, root in roots.items():
            require(history(root) == expected[root], f"Incorrect history in {title}.")

    for title in created:
        opened = await request("session/new", dict(cwd=workspace, additionalDirectories=[], mcpServers=[]))
        new = opened["sessionId"]
        require(new and new not in expected, "The new tab reused a session.")
        roots[title] = new
        expected[new] = []
    for title in (*existing, *created):
        await send(title)
    listed = (await request("session/list", {}))["sessions"]
    require(Counter(s["sessionId"] for s in listed) == Counter(roots.values()), "Unexpected published tabs.")
    verify_tabs()
    before = (await request("_gorynych/status", {}))["processId"]
    updates.clear()
    await restart()
    await wait_until(lambda: all(any(u.get("state") == "idle" for u in updates[root]) for root in expected))
    require((await request("_gorynych/status", {}))["processId"] != before, "The service did not restart.")
    verify_tabs()
    require(all(u["sessionUpdate"] != "replay_complete" for rows in updates.values() for u in rows),
            "An internal replay marker reached the editor.")
    if not empty:
        await send("Locked")
    for title in created:
        await request("session/prompt", dict(sessionId=roots[title], idempotencyKey="pilot-test-key",
                                             prompt=[dict(type="text", text=sample)]), refused=True)
        await send(title)
    verify_tabs()
    for root in roots.values():
        await request("session/close", dict(sessionId=root))
    return roots, existing, created


async def wait_for_exit(process, seconds):
    try:
        return await asyncio.wait_for(process.wait(), seconds)
    except (asyncio.TimeoutError, asyncio.CancelledError):
        if process.returncode is None:
            process.kill()
        await process.wait()
        raise


async def run(adapter, empty, steer=False):
    home, service, pipe = prepare(adapter, False, pilot=True, empty=empty, steer=steer)
    print(f"{adapter} fixture in {home}", flush=True)
    settings = json.loads((home / "zed/config/settings.json").read_text(encoding="utf-8"))
    server = settings["agent_servers"]["Gorynych Test 207"]
    args = server["args"]
    fake = Path(__file__).resolve().parents[3] / "tests/Gorynych.FakeClaude/bin/Release/net10.0/Gorynych.FakeClaude.exe"
    prefix = ["acp", "--agent", adapter, "--pipe", pipe, "--data", str(home / "service")]
    override = f"--{adapter}-executable"
    require(server["command"] == str(service) and args[:len(prefix)] == prefix
            and args.count("--pipe") == args.count("--data") == args.count(override) == 1
            and args[args.index(override) + 1] == str(fake) and "--no-peers" in args,
            "The generated command does not select the isolated script.")
    workspace = str(home / "workspace")
    options = dict(cwd=workspace, env=fixture_environment(home), creationflags=subprocess.CREATE_NO_WINDOW)

    async def control(op):
        p = await asyncio.create_subprocess_exec(service, op, "--pipe", pipe, **options)
        require(await wait_for_exit(p, 40) == 0, f"{op} failed on the test pipe.")

    with (home / "bridge.log").open("wb") as log:
        proc = await asyncio.create_subprocess_exec(service, *args, stdin=asyncio.subprocess.PIPE,
                                                   stdout=asyncio.subprocess.PIPE, stderr=log, **options)
        try:
            roots, existing, created = await asyncio.wait_for(
                exercise(proc, workspace, lambda: control("restart"), empty, steer), 90)
        finally:
            proc.stdin.close()
            try:
                require(await wait_for_exit(proc, 15) == 0, "The stdio bridge failed.")
            finally:
                await control("shutdown")

    if steer:
        check_steer(home)
        print(f"{adapter} verified the active tab, idle fallback and viewer refusal.")
        return
    calls = [json.loads(row) for row in (home / "calls.jsonl").read_text(encoding="utf-8-sig").splitlines()]
    counts = Counter(c["method"] for c in calls)
    writes = [c["params"] for c in calls if c["method"] == "session/prompt"]

    def destinations(method):
        return Counter(c["params"]["sessionId"] for c in calls if c["method"] == method)

    opened = Counter(roots.values())
    first = Counter(roots[title] for title in existing)
    require(len({c["pid"] for c in calls}) == counts["initialize"] == 1 and counts["session/new"] == len(created)
            and destinations("session/resume") == first + opened and destinations("session/close") == opened
            and counts["session/cancel"] == 0, f"Unexpected calls ({counts})")
    targets = [roots[t] for t in (*existing, *created, *created) if t != "Locked"]
    require([p["sessionId"] for p in writes] == targets and all("idempotencyKey" not in p for p in writes),
            "Unexpected prompt routing or retry.")
    check_fixture(home, empty)
    print(f"{adapter} passed with {len(roots)} tabs, one restart, {len(writes)} prompts and no cancels.")


if __name__ == "__main__":
    profiles = ("claude-acp", "codex-acp")
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--check", type=Path, metavar="FOLDER",
                      help="Check a completed pilot fixture offline without starting any process.")
    mode.add_argument("--adapter", choices=profiles, help="Limit the check to one scripted profile.")
    layout = parser.add_mutually_exclusive_group()
    layout.add_argument("--empty", action="store_true", help="Use the empty selection and two new tabs.")
    layout.add_argument("--steer", action="store_true", help="Correct an active turn without starting another.")
    args = parser.parse_args()
    if args.check is not None:
        try:
            if args.steer:
                check_steer(args.check)
                print("Verified one prompt, one addressed correction and one answer without another start.")
                raise SystemExit(0)
            check_fixture(args.check, args.empty)
        except (OSError, ValueError, KeyError, TypeError) as error:
            raise SystemExit(f"Pilot verification failed. {error}") from None
        print("Verified one service restart, four addressed prompts, matching stored turns and no cancels.")
        raise SystemExit(0)
    if os.name != "nt":
        raise SystemExit("This check uses Windows named pipes.")
    for name in (args.adapter,) if args.adapter else profiles:
        asyncio.run(run(name, args.empty, args.steer))
