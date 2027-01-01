"""Check the two private NativeProcessPeersLive traces without contacting an agent."""

import argparse
import copy
import json
import re
from pathlib import Path


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def read(folder):
    def packets(name):
        with (folder / f"{name}.jsonl").open(encoding="utf-8-sig") as file:
            return [json.loads(row) for row in file]
    return packets("calls"), packets("acks"), packets("source")


def transcript(rows):
    # A header followed by chunks and a chunk-only stream can describe
    # the same message. Preserve the order across both roles.
    parts = {}
    for row in rows:
        kind = row["sessionUpdate"]
        role = kind.removesuffix("_chunk")
        if role not in ("user_message", "agent_message"):
            continue
        key = role, row["messageId"]
        require(key[1] and (key not in parts or kind != role), "replacement message")
        blocks = [row["content"]] if kind != role else row.get("content") or []
        parts.setdefault(key, [])
        for block in blocks:
            require(block["type"] == "text", "non-text input or answer")
            parts[key].append(block["text"])
    return [(side, key, "".join(items)) for (side, key), items in parts.items()]


def messages(rows, role):
    return [(key, text) for side, key, text in transcript(rows) if side == role]


def tool_events(rows):
    # Merge ACP patches only within this interval. In particular a live
    # completion cannot rescue a missing result in a cold transcript.
    calls = {}
    for row in rows:
        if row["sessionUpdate"] == "tool_call_update":
            calls.setdefault(row["toolCallId"], {}).update(row)
    result = []
    for key, row in calls.items():
        match = re.fullmatch(r"(pair_[0-9a-f]{10}): (\w+)", row.get("title") or "")
        if not match:
            continue
        require(row.get("status") == "completed", "incomplete tool")
        server, tool = match.groups()
        args = row["rawInput"]
        output = row["rawOutput"]
        if isinstance(output, dict):
            require(args["tool"] == tool and args["server"] == server, "tool identity")
            require(not output.get("error") and not output["result"].get("isError"), "tool error")
            args = args["arguments"]
            output = output["result"]["content"]
        require(len(output) == 1 and output[0]["type"] == "text", "tool output")
        text = output[0]["text"]
        result.append((key, server, tool, args, text if tool == "list_agents" else json.loads(text)))
    return result


def conversation(data, parent):
    calls, acks, rows = data
    methods = [row["method"] for row in calls]
    prompts = [row["params"] for row in calls if row["method"] == "session/prompt"]
    require(methods.count("session/new") == methods.count("session/resume") == 1 and
            methods.count("initialize") == 2 and "session/cancel" not in methods, "unexpected openings")
    resume = methods.index("session/resume")
    require("session/prompt" not in methods[methods.index("initialize", 1):] and
            len(prompts) == len(acks) and len(acks) in ((2,) if parent else (1, 2)), "extra or missing dispatch")
    root = prompts[0]["sessionId"]
    require(all(p["sessionId"] == root and "idempotencyKey" not in p for p in prompts), "prompt route")
    params = calls[resume]["params"]
    require(params["sessionId"] == root and params["mcpServers"] == [] and
            params["replayFrom"]["type"] == "start", "cold opening")
    inputs = []
    for prompt, ack in zip(prompts, acks, strict=True):
        block, = prompt["prompt"]
        require(block["type"] == "text" and ack["messageId"], "expected text prompt and ACK")
        inputs.append((ack["messageId"], block["text"]))
    require(len({key for key, _ in inputs}) == len(inputs), "reused input ID")

    start = 0
    turns = []
    for i, row in enumerate(rows):
        if row["sessionUpdate"] == "state_update" and row.get("stopReason") is not None:
            require(row["state"] == "idle" and row["stopReason"] == "end_turn" and
                    row["background"] == [], "turn not complete")
            turns.append(rows[start:i + 1])
            start = i + 1
    markers = [i for i, r in enumerate(rows) if r["sessionUpdate"] == "replay_complete"]
    require(len(turns) == len(inputs) and len(markers) == 1 and markers[0] >= start, "turn or marker count")
    replay = rows[start:markers[0]]
    tail = rows[markers[0] + 1:]
    require(not transcript(tail) and not tool_events(tail), "work after replay")
    require(messages(replay, "user_message") == inputs, "cold input or ID")
    require(transcript(rows[:start]) == transcript(replay), "cold transcript mismatch")
    live_tools = []
    for turn, entry in zip(turns, inputs, strict=True):
        require(messages(turn, "user_message") == [entry], "live input or ID")
        live_tools.extend(tool_events(turn))
    require(live_tools == tool_events(replay), "live and replayed MCP calls differ")
    return root, inputs, turns, replay, live_tools


def verify(parent, child):
    a, prompts, parent_turns, a_replay, parent_tools = conversation(parent, True)
    b, work, child_turns, b_replay, child_tools = conversation(child, False)
    require(a != b, "ambiguous pair")
    require([v[2] for v in parent_tools] == ["send_message", "read_report"] and
            [v[2] for v in child_tools] == ["read_assignment", "update_assignment"], "tool sequence")
    require(tool_events(parent_turns[0]) == parent_tools[:1] and
            tool_events(child_turns[-1]) == child_tools, "tool in wrong turn")
    (_, sending, _, send, receipt), (_, reading, _, lookup, report) = parent_tools
    (_, worker, _, query, task), (_, writing, _, change, done) = child_tools
    require(sending == reading and worker == writing and sending != worker, "server mix-up")
    require(send["session_id"] == b and send.get("delivery", "queue") == "queue" and
            send["text"] in prompts[0][1] and receipt["status"] == "accepted" and
            receipt["delivery"] == "queue", "acceptance")
    key = receipt["messageId"]
    require(key and key == query.get("assignment_id", query.get("assignmentId")) ==
            change.get("assignment_id", change.get("assignmentId")), "assignment address")
    require(work[-1][1].startswith(
        f"[Delegation · from parent session_id {a} · assignment_id {key} · message_id {key}]\n{send['text']}\n\n"),
        "assignment envelope")
    for state in (task, done):
        require(state["source"] == "delegation" and state["assignmentId"] == key and
                state["parent"] == a and state["child"] == b and state["delivery"] == "delivered",
                "assignment identity")
    require(task["status"] == "open" and task["revision"] == 1 and done["status"] == "completed" and
            change.get("outcome", change.get("status")) == "completed" and done["revision"] == 2 and
            change.get("expected_revision", 1) == 1 and task["generation"] == done["generation"] ==
            change.get("generation", task["generation"]) and done["summary"] == change["summary"], "wrong transition")
    identity = report["identity"]
    rid = report["reportId"]
    require(rid and lookup["report_id"] == rid and identity["assignmentId"] == key and
            identity["assignmentGeneration"] == task["generation"] and identity["parent"] == a and
            identity["child"] == b and identity["cause"] == "delegation", "report identity")
    require(prompts[-1][1].startswith(
        f"[Message · from session_id {b} · message_id report-{rid} · reply_to {key}]\n") and
        f"read_report with report_id {rid} " in prompts[-1][1], "notice envelope")
    result = "\n".join(text for _, text in messages(child_turns[-1], "agent_message"))
    require(result and result == report["text"] and report["totalBytes"] == len(result.encode()) and
            report["outcome"] == "ended" and report["deliveryStatus"] == "retained" and
            not report["incompleteReason"] and not report["nextCursor"],
            "report content")
    challenge = re.search(r"Compute (\d+) \+ (\d+)\..*?only (PAIR[0-9a-f]{6})-SUM", send["text"])
    require(challenge, "missing challenge")
    left, right, word = challenge.groups()
    answer = f"{word}-{int(left) + int(right)}"
    for stream in (child_turns[-1], parent_turns[-1], b_replay, a_replay):
        require(any(answer in text for _, text in messages(stream, "agent_message")), "missing result")
    return {"prompts": [len(prompts), len(work)], "tools": [len(parent_tools), len(child_tools)],
            "replayedAnswers": [len(messages(r, "agent_message")) for r in (a_replay, b_replay)],
            "reportBytes": report["totalBytes"], "summaryIsReport": done["summary"] == result,
            "result": answer, "coldPrompts": 0}


def check_guards(parent, child):
    # Corrupt copies only. Mutate the report in both presentations so a
    # successful cross-check would require trusting the tool over the child.
    def replace_report(data):
        for row in data[2]:
            if row["sessionUpdate"] != "tool_call_update" or not row.get("rawOutput"):
                continue
            output = row["rawOutput"]
            if isinstance(output, dict):
                output = (output.get("result") or {}).get("content")
            if not isinstance(output, list) or not output:
                continue
            block = output[0]
            if '"reportId"' not in block.get("text", ""):
                continue
            value = json.loads(block["text"])
            value["text"] = "wrong"
            value["totalBytes"] = 5
            block["text"] = json.dumps(value)

    faults = (("cold send", "extra or missing dispatch"), ("ACK", "cold input or ID"),
              ("marker", "turn or marker count"), ("answer", "report content"),
              ("cold ID", "cold transcript mismatch"), ("cold text", "cold transcript mismatch"),
              ("order", "cold transcript mismatch"))
    for fault, expected in faults:
        inputs, target = copy.deepcopy((parent, child))
        if fault == "cold send":
            inputs[0].append(next(r for r in inputs[0] if r["method"] == "session/prompt"))
        elif fault == "ACK":
            target[1][-1]["messageId"] = "wrong"
        elif fault == "marker":
            inputs[2][:] = [r for r in inputs[2] if r["sessionUpdate"] != "replay_complete"]
        elif fault == "answer":
            replace_report(inputs)
        else:
            rows = inputs[2]  # The parent always has two turns.
            begin = 1 + max(i for i, r in enumerate(rows) if r.get("stopReason") == "end_turn")
            marker = next(i for i, r in enumerate(rows) if r["sessionUpdate"] == "replay_complete")
            replay = rows[begin:marker]
            key = messages(replay, "agent_message")[-1][0]
            if fault == "cold ID":
                for row in replay:
                    if row["sessionUpdate"] in ("agent_message", "agent_message_chunk") and row["messageId"] == key:
                        row["messageId"] = "changed"
            elif fault == "cold text":
                # The correct token is still present in the answer.
                rows.insert(marker, {"sessionUpdate": "agent_message_chunk", "messageId": key,
                                     "content": {"type": "text", "text": "!"}})
            else:
                # Swap roles in the replay without changing either role's own sequence.
                rows[begin:marker] = sorted(replay, key=lambda r: r["sessionUpdate"].startswith("user_message"))
        try:
            verify(inputs, target)
        except ValueError as exc:
            if str(exc) != expected:
                raise
        else:
            raise ValueError(f"accepted a corrupted {fault}")
    return len(faults)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("parent", type=Path)
    parser.add_argument("child", type=Path)
    parser.add_argument("--check-guards", action="store_true")
    args = parser.parse_args()
    pair = read(args.parent), read(args.child)
    result = verify(*pair)
    if args.check_guards:
        result["rejectedCorruptions"] = check_guards(*pair)
    print(json.dumps(result))


if __name__ == "__main__":
    main()
