"""Cross-check a private Steer trace without running a model or a service."""

import argparse
import copy
import json
import re
from pathlib import Path

from native_peer_trace import messages, read, require, tool_events, transcript


def capture(directory):
    steers = directory / "steers.jsonl"
    replies = [json.loads(line) for line in steers.read_text(encoding="utf-8-sig").splitlines()] if steers.exists() else []
    return (*read(directory), replies)


def check_stream(data, steering):
    calls, acks, rows, replies = data
    methods = [row["method"] for row in calls]
    expected = ["initialize", "session/new", "session/prompt",
                "_session/steering" if steering else "session/prompt",
                "initialize", "session/list", "session/resume"]
    require(methods == expected, "extra, missing or reordered requests")
    require(len({c["pid"] for c in calls[:4]}) == len({c["pid"] for c in calls[4:]}) == 1
            and calls[0]["pid"] != calls[-1]["pid"], "expected a replacement adapter")
    first, second = calls[2]["params"], calls[3]["params"]
    root = first["sessionId"]
    resume = calls[-1]["params"]
    require(root and second["sessionId"] == resume["sessionId"] == root
            and not resume["mcpServers"] and resume["replayFrom"] == {"type": "start"},
            "unexpected target or replay position")
    require(len(acks) == (1 if steering else 2) and len(replies) == int(steering), "receipt count")
    ids = [row["messageId"] for row in acks]
    if steering:
        require(replies[0]["outcome"] == "injected" and not replies[0].get("error"),
                "no injection receipt")
        require(second["_meta"] == {"steering": {"idleBehavior": "promptRequired"}},
                "steer metadata")
        ids.append(replies[0]["id"])
    require(all(ids) and len(set(ids)) == 2, "ambiguous input IDs")
    expected = []
    for key, params in zip(ids, [first, second], strict=True):
        block, = params["prompt"]
        require(block["type"] == "text" and "idempotencyKey" not in params, "expected plain input")
        expected.append((key, block["text"]))
    cut, = (i for i, row in enumerate(rows) if row["sessionUpdate"] == "replay_complete")
    ends = [i for i, row in enumerate(rows) if row["sessionUpdate"] == "state_update"
            and row.get("stopReason") is not None]
    require(len(ends) == len(acks) and ends[-1] < cut, "turn count")
    live, cold = rows[:ends[-1]+1], rows[ends[-1]+1:cut]
    for i in ends:
        require(rows[i]["state"] == "idle" and rows[i]["stopReason"] == "end_turn"
                and rows[i]["background"] == [], "turn incomplete")
    require(not transcript(rows[cut+1:]) and not tool_events(rows[cut+1:]), "work after marker")
    require(messages(live, "user_message") == expected and transcript(live) == transcript(cold),
            "message IDs, content or order changed")
    tools = tool_events(live)
    require(tools == tool_events(cold), "replayed tool mismatch")
    if steering:
        at = next(i for i, row in enumerate(live) if row.get("messageId") == ids[1])
        require(any(row.get("state") == "running" for row in live[:at]), "no active turn")
    else:
        require(messages(live[:ends[0]+1], "user_message") == expected[:1], "no idle wake")
    return root, expected, messages(live, "agent_message"), tools


def check_user(data):
    _, inputs, answers, tools = check_stream(data, True)
    code = inputs[1][1].split("exactly ")[1].split(" ")[0]
    require(not tools and re.fullmatch("EDIT[0-9a-f]{10}", code) and code not in inputs[0][1]
            and answers[-1][1].strip() == code, "user correction was not answered")


def check_pair(sender, target, stream=check_stream):
    a, left, replies, outgoing = stream(sender, False)
    b, right, answers, incoming = stream(target, True)
    require(a != b and [t[2] for t in outgoing] == ["send_message"] and
            [t[2] for t in incoming] == ["list_agents", "reply_message"], "unexpected peers")
    _, origin, _, send, first = outgoing[0]
    _, recipient, _, _, listing = incoming[0]
    _, responder, _, reply, second = incoming[1]
    require(origin != recipient == responder and listing.startswith("You are " + b + ".")
            and a in listing, "incorrect list or server binding")
    require(send["session_id"] == b and send["delivery"] == "steer" and
            reply["message_id"] == first["messageId"] and reply["delivery"] == "queue",
            "wrong recipient or reply identity")
    key, response = first["messageId"], second["messageId"]
    require(key != response and first["status"] == second["status"] == "accepted"
            and first["delivery"] == "steer" and second["delivery"] == "queue",
            "mail acceptance")
    require(right[1][1].startswith(
        f"[Message \u00b7 from session_id {a} \u00b7 message_id {key}]\n{send['text']}\n\n")
        and left[1][1].startswith(
        f"[Message \u00b7 from session_id {b} \u00b7 message_id {response} \u00b7 reply_to {key}]\n{reply['text']}\n\n"),
        "incorrect envelope or reply chain")
    token = re.match(r"The new code is (RECEIVED[0-9a-f]{8})\.", send["text"])[1]
    require(token not in right[0][1] and reply["text"] == "OK-" + token
            and replies[-1][1].strip() == answers[-1][1].strip() == reply["text"], "wrong final answer")


def verify(data):
    if len(data) == 1:
        check_user(*data)
    else:
        check_pair(*data)


def controls(data):
    def reject(change):
        altered = copy.deepcopy(data)
        change(altered)
        try:
            verify(altered)
        except (ValueError, AssertionError, StopIteration, KeyError, TypeError, IndexError):
            return
        raise AssertionError("altered trace passed")

    reject(lambda d: d[-1][3][0].update(id="unproven"))
    reject(lambda d: d[-1][0].append(d[-1][0][3]))
    reject(lambda d: d[-1][0][3]["params"].update(sessionId="other"))
    reject(lambda d: d[-1][0][3]["params"]["prompt"][0].update(text="other"))
    reject(lambda d: d[-1][2].reverse())
    reject(lambda d: d[-1][2][-1].update(sessionUpdate="replay_complete"))
    if len(data) == 2:
        reject(lambda d: d[0][1].reverse())
        reject(lambda d: d.reverse())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("first", type=Path, help="User or sender directory")
    parser.add_argument("second", type=Path, nargs="?", help="Recipient directory")
    parser.add_argument("--check-guards", action="store_true")
    args = parser.parse_args()
    traces = [capture(d) for d in (args.first, args.second) if d]
    verify(traces)
    if args.check_guards:
        controls(traces)
    print(f"Checked {len(traces)} root(s), one Steer, stable live and cold messages, no extra sends.")
