"""Verify isolated resumed-peer runs from the adapter traces. No service or model is started."""

import argparse
import copy
import json
import re
from pathlib import Path

from native_peer_trace import messages, read, require, tool_events, transcript
from native_steer_trace import capture, check_pair


def seed(data):
    calls, acks, rows = data
    require([c["method"] for c in calls] == ["initialize", "session/new", "session/prompt"], "seed calls")
    require(len({c["pid"] for c in calls}) == 1, "seed process changed")
    prompt = calls[2]["params"]
    root = prompt["sessionId"]
    ack, = acks
    body, = prompt["prompt"]
    require(root and ack["sessionId"] == root and body["type"] == "text" and
            messages(rows, "user_message") == [(ack["messageId"], body["text"])], "seed input")
    require(not tool_events(rows) and "READY" == messages(rows, "agent_message")[-1][1].strip(), "seed answer")
    end, = [r for r in rows if r.get("stopReason") is not None]
    require(end["state"] == "idle" and end["stopReason"] == "end_turn" and end["background"] == [],
            "seed still active")
    return root, transcript(rows), calls[0]["pid"]


def split_trace(trace, roots):
    calls, acks, _, steers = trace
    starts = [i for i, call in enumerate(calls) if call["method"] == "initialize"]
    require(len(starts) == 2 and starts[0] == 0, "expected pilot and replacement host")
    cut = starts[1]
    require(len({c["pid"] for c in calls[:cut]}) == len({c["pid"] for c in calls[cut:]}) == 1
            and calls[0]["pid"] != calls[cut]["pid"], "adapter was not replaced")
    for start, batch in ((True, calls[:cut]), (False, calls[cut:])):
        for call in batch:
            if call["method"] in ("initialize", "session/list"):
                continue
            require(call["method"] == "session/resume" or start and call["method"] in
                    ("session/prompt", "_session/steering"), "unexpected adapter operation")
            require(call["params"]["sessionId"] in roots, "foreign address")
    require(all(row["sessionId"] in roots for row in acks + steers), "foreign receipt")
    return calls[:cut], calls[cut:]


def input_text(params):
    block, = params["prompt"]
    require(block["type"] == "text" and "idempotencyKey" not in params, "expected a plain prompt")
    return block["text"]


def check_stream(data, steering):
    (root, prior, origin), (live_calls, cold_calls), acks, rows, steers = data
    require(origin != live_calls[0]["pid"], "still using the seed adapter")
    active = [c for c in live_calls if c.get("params", {}).get("sessionId") == root]
    cold = [c for c in cold_calls if c.get("params", {}).get("sessionId") == root]
    method = "_session/steering" if steering else "session/prompt"
    require([c["method"] for c in active] == ["session/resume", "session/resume", "session/prompt",
                                             method, "session/resume"] and
            [c["method"] for c in cold] == ["session/resume"], "unexpected per-root calls")
    opens = [c["params"] for c in active + cold if c["method"] == "session/resume"]
    server, = opens[1]["mcpServers"]
    name = server["name"]
    require(re.fullmatch("pair_[0-9a-f]{10}", name) and server == {"name": name, "type": "stdio"},
            "unexpected or unredacted server")
    require(all(o["replayFrom"] == {"type": "start"} for o in opens) and
            [o["mcpServers"] for o in opens] == [[], [server], [], []], "unexpected tool lifetime")
    ids = [r["messageId"] for r in acks if r["sessionId"] == root]
    receipts = [r for r in steers if r["sessionId"] == root]
    require(len(ids) == (1 if steering else 2) and len(receipts) == int(steering), "receipt count")
    if steering:
        receipt, = receipts
        require(receipt["outcome"] == "injected" and not receipt.get("error"), "Steer was not injected")
        require(active[3]["params"]["_meta"] == {"steering": {"idleBehavior": "promptRequired"}},
                "steer metadata")
        ids.append(receipt["id"])
    require(all(ids) and len(set(ids)) == 2 and all(r[1] not in ids for r in prior), "reused input ID")
    inputs = [(key, input_text(c["params"])) for key, c in zip(ids, active[2:4], strict=True)]

    # A replay_complete marks the history end. Commands, cursor and
    # state updates can still follow it before the RPC reply.
    first, second, third, fourth = [i for i, row in enumerate(rows) if row["sessionUpdate"] == "replay_complete"]
    require(transcript(rows[:first]) == transcript(rows[first + 1:second]) == prior and
            not tool_events(rows[:second]), "earlier messages changed")
    finishes = [i for i, r in enumerate(rows) if r["sessionUpdate"] == "state_update"
                and r.get("stopReason") is not None]
    require(len(finishes) == (1 if steering else 2) and second < finishes[0] <= finishes[-1] < third,
            "wrong number of turns")
    for i in finishes:
        end = rows[i]
        require(end["state"] == "idle" and end["stopReason"] == "end_turn" and end["background"] == [],
                "turn incomplete")
    current = rows[second + 1:finishes[-1] + 1]
    require(messages(current, "user_message") == inputs, "wrong live insertion")
    if steering:
        seen = next(i for i, row in enumerate(current) if row.get("messageId") == ids[1])
        require(any(row.get("state") == "running" for row in current[:seen]), "missing active turn")
    else:
        require(messages(rows[second + 1:finishes[0] + 1], "user_message") == inputs[:1], "missing idle wake")
    tools = tool_events(current)
    require(tools and all(row[1] == name for row in tools), "tool belongs to another opening")
    for history in (rows[finishes[-1] + 1:third], rows[third + 1:fourth]):
        require(transcript(history) == prior + transcript(current), "changed history or message IDs")
        require(tool_events(history) == tools, "changed tool history")
    require(not transcript(rows[fourth + 1:]) and not tool_events(rows[fourth + 1:]), "work after final replay")
    return root, inputs, messages(current, "agent_message"), tools


def check_openings(openings, trace, roots, other_rows=None):
    """Match the adapter response to the prefix it had emitted for that root."""
    calls = [row for row in trace[0] if row["method"] == "session/resume"]
    require(len(openings) == len(calls) == 4 * len(roots), "missing resume receipt")
    require(all(o["sessionId"] in roots and "error" not in o and
                type(o["through"]) is int and o["through"] > 0 for o in openings),
            "foreign or failed receipt")
    for root, rows in zip(roots, (trace[2], other_rows)):
        results = [r for r in openings if r["sessionId"] == root]
        requests = [r for r in calls if r["params"]["sessionId"] == root]
        require([r["pid"] for r in results] == [r["pid"] for r in requests], "wrong process for receipt")
        markers = [i for i, row in enumerate(rows) if row["sessionUpdate"] == "replay_complete"]
        require(len(results) == len(markers) == 4, "incomplete local replay")
        # Each replay begins with the original user ID. The restarted
        # adapter counts its root updates from zero again.
        starts = [i for i, row in enumerate(rows) if row["sessionUpdate"] == "user_message"
                  and row["messageId"] == rows[0]["messageId"]]
        require(len(starts) == 4 and starts[0] == 0, "missing original input at start of replay")
        for i in range(4):
            end = results[i]["through"] + (starts[i] if i == 3 else 0)
            limit = starts[i + 1] if i < 3 else len(rows)
            require(starts[i] < markers[i] < end <= limit, "reply outside the opening")
            tail = rows[markers[i] + 1:end]
            states = [s for s in tail if s["sessionUpdate"] == "state_update"]
            require(states and states[-1]["state"] == "idle" and states[-1]["background"] == [],
                    "no confirmed idle at the adapter reply")
            require(not transcript(tail) and not tool_events(tail), "work before opening reply")


def verify(data):
    seeds, traces, other_rows, receipts = data
    require(len(traces) == len(receipts), "missing process receipts")
    first, second = [seed(rows) for rows in seeds]
    require(first[0] != second[0], "same root")
    if other_rows is not None:
        trace, = traces
        both = split_trace(trace, {first[0], second[0]})
        check_openings(receipts[0], trace, (first[0], second[0]), other_rows)
        peer = (second, both, trace[1], other_rows, trace[3])
        sender = (first, both, *trace[1:])
    else:
        a, b = traces
        check_openings(receipts[0], a, (first[0],))
        check_openings(receipts[1], b, (second[0],))
        sender = (first, split_trace(a, {first[0]}), *a[1:])
        peer = (second, split_trace(b, {second[0]}), *b[1:])
    check_pair(sender, peer, check_stream)


def controls(data):
    def reject(change, receipts=False):
        altered = copy.deepcopy(data)
        if receipts:
            change(altered[3][-1])
        else:
            change(*altered[:3])
        try:
            verify(altered)
        except (ValueError, AssertionError, StopIteration, KeyError, TypeError, IndexError):
            return
        raise AssertionError("altered trace passed")

    def calls(traces, method):
        return [r for r in traces[-1][0] if r["method"] == method]

    def truncate_binding(results):
        root = results[0]["sessionId"]
        bind = [r for r in results if r["sessionId"] == root][1]
        bind["through"] = results[0]["through"]

    reject(lambda r: r.pop(), receipts=True)
    reject(lambda r: r[-1].update(pid=r[0]["pid"]), receipts=True)
    reject(truncate_binding, receipts=True)
    reject(lambda r: r[-1].update(through=1), receipts=True)
    reject(lambda r: r[1].update(error=-32603), receipts=True)
    reject(lambda seeds, *_: seeds.reverse())
    reject(lambda seeds, *_: seeds[0][1][0].update(messageId="wrong"))
    reject(lambda _, t, x: t[0][0].append(t[0][0][-1]))
    reject(lambda _, t, x: calls(t, "session/resume")[0]["params"].update(mcpServers=[{}]))
    reject(lambda _, t, x: calls(t, "session/resume")[-1]["params"].update(mcpServers=[{}]))
    reject(lambda _, t, x: calls(t, "_session/steering")[0]["params"].update(sessionId="other"))
    reject(lambda _, t, x: calls(t, "_session/steering")[0]["params"]["prompt"][0].update(text="other"))
    reject(lambda _, t, x: t[-1][3][0].update(id="unproven"))
    reject(lambda _, t, x: t[-1][1][0].update(sessionId="other"))
    reject(lambda _, t, x: t[0][2].reverse())
    reject(lambda _, t, x: (x or t[-1][2]).append({"sessionUpdate": "replay_complete"}))
    reject(lambda _, t, x: next(r for r in (x or t[-1][2]) if r.get("stopReason")).update(background=["work"]))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sender_seed", type=Path)
    parser.add_argument("target_seed", type=Path)
    parser.add_argument("sender", type=Path, help="Common directory when both roots share a host")
    parser.add_argument("target", type=Path, nargs="?", help="Only when using two services")
    parser.add_argument("--check-guards", action="store_true")
    args = parser.parse_args()
    directories = [path for path in (args.sender, args.target) if path]
    traces = [capture(path) for path in directories]
    receipts = [[json.loads(row) for row in
                 (path / "opens.jsonl").read_text(encoding="utf-8-sig").splitlines()]
                for path in directories]
    second_rows = None
    if not args.target:
        second_rows = [json.loads(row) for row in
                       (args.sender / "second-source.jsonl").read_text(encoding="utf-8-sig").splitlines()]
    saved = ([read(args.sender_seed), read(args.target_seed)], traces, second_rows, receipts)
    verify(saved)
    if args.check_guards:
        controls(saved)
    print("Verified two earlier turns, four openings per root, a Steer, its linked reply and both cold histories.")
