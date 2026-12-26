"""Compare exposed ACP user identities on a frozen, single-root capture."""
import argparse
from pathlib import Path

from history_overlay import rows


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def inputs(events, replay=False):
    """This fixture contains one text block per input and empty replay headers."""
    result = []
    pending = None
    ended = False
    for event in events:
        kind = event["sessionUpdate"]
        if kind == "replay_complete":
            require(not ended and pending is None, "invalid replay boundary")
            ended = True
        if kind not in ("user_message", "user_message_chunk"):
            continue
        key = event["messageId"]
        require(not ended and isinstance(key, str) and key, "invalid user ID or late input")
        if kind == "user_message":
            require(replay and pending is None and event["content"] == [], "unexpected header")
            pending = key
        else:
            require(not replay or pending == key, "chunk and header disagree")
            result.append((key, event["content"]))
            pending = None
    require(pending is None and len({k for k, _ in result}) == len(result), "ambiguous input")
    return result, ended


def compare(directory):
    def events(name):
        return rows(directory / (name + ".jsonl"))

    pairs = list(events("pairs"))
    require([p["kind"] for p in pairs] == ["prompt", "steer", "prompt"], "unexpected fixture")
    require(len({(p["adapter"], p["root"]) for p in pairs}) == 1
            and all(p["adapter"] and p["root"] for p in pairs), "mixed scope")
    live, _ = inputs(events("live"))
    source, _ = inputs(events("source"))
    require([k for k, _ in live] == [p["service"] for p in pairs], "live binding mismatch")
    require([k for k, _ in source] == [p["native"] for p in pairs], "source binding mismatch")
    # Identity comes from explicit bindings. Compare bodies only after joining.
    bindings = {p["native"]: p["service"] for p in pairs}
    require([(bindings[k], body) for k, body in source] == live, "changed body")
    require(source[1][1] == source[2][1], "repeated text control missing")
    results = []
    for i in (1, 2):
        cold, _ = inputs(events(f"cold-{i}"), replay=True)
        client, ended = inputs(events(f"client-{i}"), replay=True)
        require(cold == source and ended and len(client) == len(source), "incomplete replay")
        require([b for _, b in client] == [b for _, b in source], "changed replay content")
        restored = [(bindings[k], b) for k, b in cold]
        results.append({
            "unchanged_public_ids": sum(a == b for a, b in zip(live, client)),
            "adapter_ids_on_client": sum(a == b for a, b in zip(source, client)),
            "old_ids_with_binding": sum(a == b for a, b in zip(live, restored)),
        })
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    print(compare(parser.parse_args().directory))
