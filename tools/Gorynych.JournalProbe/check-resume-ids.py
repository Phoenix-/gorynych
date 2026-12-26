"""Compare root ACP v2 update exports from one read and two fresh resumes."""
import argparse
from collections import Counter
import json
from pathlib import Path


def history(path):
    events = []
    end = False
    with path.open(encoding="utf-8-sig") as file:
        for line in file:
            row = json.loads(line)
            kind = row["sessionUpdate"]
            if kind == "replay_complete":
                if end:
                    raise ValueError("duplicate replay marker")
                end = True
            elif not end and kind in ("user_message", "agent_message", "user_message_chunk",
                                       "agent_message_chunk", "tool_call_update", "terminal_update"):
                field = {"tool_call_update": "toolCallId", "terminal_update": "terminalId"}.get(
                    kind, "messageId")
                if not row.get(field):
                    raise ValueError(f"missing {field}")
                events.append((kind, row[field], row))
    if not end or not events:
        raise ValueError("missing replay or marker")
    return events


def compare(directory):
    reference = history(directory / "read.jsonl")
    ids = [(kind, key) for kind, key, _ in reference]
    print(dict(Counter(kind for kind, _ in ids)))
    for name in ("resume", "repeat"):
        actual = history(directory / (name + ".jsonl"))
        if ids != [(kind, key) for kind, key, _ in actual]:
            raise ValueError(f"{name} identity or order changed")
        if actual != reference:
            raise ValueError(f"{name} payload changed")
        print(name, "equal events", len(ids))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    compare(parser.parse_args().directory)
