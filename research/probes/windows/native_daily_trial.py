"""Verify the retired two-root pilot before a local #207 handoff.

A late Steer already present in native history can leave the old coordinator
faulted. A normal 'back' cannot drain it. A single reviewed exception permits
retiring that exact pair with the sealed database preserved for inspection.
Nothing here updates a receipt, replays a letter or starts the old service.
"""

from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import sys
import tempfile
import time

from native_cutover import Trial, connected_views
from native_cutover_process import active_pair, alive, host_pids, pipe_present, quiet
from native_cutover_store import (absolute_directory, copy_leaf, digest, metadata, now, ordinary,
                                  read_json, verify_return_source, verify_tree, write_json)
from native_switch_review import require


def verify_letter(db, machine, roots, proof):
    db.execute("PRAGMA query_only=ON")
    db.execute("PRAGMA trusted_schema=OFF")
    require(db.execute("PRAGMA quick_check").fetchall() == [("ok",)], "Unexpected pilot SQLite state")
    require(db.execute("SELECT COUNT(*) FROM mailbox_assignments").fetchone() == (0,),
            "Review the pilot assignments")
    seen, confirmed, late = set(), {}, None
    records = db.execute("""SELECT sequence,message_id,sender,recipient,delivered,payload_json
        FROM mailbox_entries ORDER BY sequence""")
    for seq, key, src, dst, delivered, payload in records:
        letter = json.loads(payload)
        require(seq == len(seen) + 1 == letter["sequence"] and letter["id"] == key and key not in seen
                and re.fullmatch("[a-f0-9]{32}", key) and src == letter["sender"] and dst == letter["recipient"]
                and delivered in (0, 1) and letter["delivered"] is bool(delivered) and letter["started"] is True
                and letter.get("error") is None and not letter.get("handoffUncertain"), "Pilot mail changed")
        seen.add(key)
        sender, target = json.loads(src), json.loads(dst)
        require(sender[:2] == target[:2] == [machine, "codex-acp"] and len(sender) == len(target) == 3
                and {sender[2], target[2]} == set(roots), "Unexpected pilot endpoints")
        attempt = letter["acpSubmission"]
        require(attempt["agent"] == "codex-acp", "Different adapter in the pilot queue")
        if delivered:
            require(isinstance(attempt.get("messageId"), str) and attempt["messageId"].strip(),
                    "A delivered letter lacks its native receipt")
            confirmed[key] = (src, dst)
            continue
        require(late is None and key == proof["letter"] and letter["delivery"] == "steer"
                and letter["replyTo"] == proof["reply"] and confirmed.get(proof["reply"]) == (dst, src)
                and target[2] == proof["recipient"] and set(attempt) == {"agent", "key"},
                "Unreviewed pending mail")
        late = (letter, sender[2])
    require(late is not None and len(confirmed) == proof["delivered"]
            and late[0]["sequence"] == len(seen), "Unexpected pilot delivery counts")
    return late


def verify_native_input(path, proof, letter, sender):
    """Match one exact received user envelope, never a quote, tool output or timestamp alone."""
    prefix = (f"[Message · from session_id {sender} · message_id {letter['id']} · reply_to {letter['replyTo']}]\n"
              + letter["text"] + "\n\n")
    found = 0
    ordinary(path)
    with path.open("rb") as stream:
        first = json.loads(stream.readline())
        require(first.get("type") == "session_meta" and first["payload"]["id"] == proof["recipient"],
                "Unexpected native rollout")
        needle = letter["id"].encode("ascii")
        for raw in stream:
            if needle not in raw:
                continue
            row = json.loads(raw)
            msg = row.get("payload") or {}
            if row.get("type") != "response_item" or msg.get("role") != "user":
                continue
            blocks = msg.get("content") or []
            if not any((item.get("text") or "").startswith(prefix) for item in blocks):
                continue
            require(msg.get("type") == "message" and isinstance(msg.get("id"), str) and msg["id"].strip()
                    and len(blocks) == 1 and blocks[0].get("type") == "input_text"
                    and hashlib.sha256(blocks[0]["text"].encode("utf-8")).hexdigest() == proof["envelope"],
                    "Changed pilot receipt evidence")
            found += 1
    require(found == 1, "Missing or repeated native input")


def review_mail(trial, proof, scratch, *, history=None):
    """Use a private closed snapshot only, with the original bytes pinned on both sides."""
    source = absolute_directory(trial.mail)
    absolute_directory(scratch)
    path = source / "gorynych.db"

    def snapshot():
        names = {p.name for p in source.iterdir()}
        require(names == {".closed", path.name}, "Changing or unexpected pilot queue files")
        ordinary(source / ".closed")
        result = metadata(ordinary(path)), digest(path)
        require(result[1] == proof["mail"], "Unreviewed pilot queue")
        return result

    before = snapshot()
    with tempfile.TemporaryDirectory(prefix="mail-review-", dir=scratch) as dest:
        copy = Path(dest) / path.name
        item, stable = copy_leaf(path, copy)
        require(stable and item["sha256"] == before[1] and snapshot() == before, "Pilot queue changed")
        with closing(sqlite3.connect(copy.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
            letter, sender = verify_letter(db, trial.plan["machine"], trial.pair.roots, proof)
        root = proof["recipient"]
        require(re.fullmatch(r"[a-f0-9-]{36}", root), "Invalid pilot recipient")
        folder = absolute_directory(history if history is not None else Path.home() / ".codex/sessions")
        paths = list(folder.glob("????/??/??/*-" + root + ".jsonl"))
        require(len(paths) == 1, "Require a single rollout for the reviewed recipient")
        absolute_directory(paths[0].parent)
        verify_native_input(paths[0], proof, letter, sender)
    require(before == snapshot(), "Pilot queue changed during review")
    return {"confirmed": proof["delivered"], "unconfirmed": 1, "foundInHistory": 1}


def validate_view(view, generation):
    require(view["service"] == generation and view["inFlight"] == 0 and view["uncertain"] == 0
            and view["sent"] == view["accepted"] + view["declined"], "Reconcile outstanding editor input")


def inspect_trial(run, proof, env=None):
    trial = Trial(run, env)
    trial.verify()
    require(proof.get("version") == 1 and digest(run / "plan.json") == proof["plan"]
            and digest(run / "checked-return/verification.json") == proof["returnPackage"],
            "Unexpected pilot or return package")
    check = read_json(run / "checked-return/verification.json")
    for name, checksum in check["files"].items():
        require(digest(run / name) == checksum, "Pilot handoff file changed")
    bridge = read_json(run / "bridge.json")
    trial.instance = read_json(run / "instance.json")
    require(trial.instance == bridge["instance"] and read_json(run / "launch-intent.json")["coordinator"]
            == bridge["coordinator"] and (run / "enabled").is_file(), "Wrong pilot generation")
    trial.protected()
    return trial, bridge, check["host"]


def check_views(trial, bridge, host):
    """Require both current idle transcripts and no direct readers left on the host."""
    require(alive(bridge["controller"]) and alive(bridge["coordinator"]) and alive(host),
            "Original pilot, console and two tabs required before draining")
    facts = trial.current()
    active_pair(facts, trial.pair)
    connected = []
    for path in (trial.run / "views").glob("*.json"):
        view = read_json(path)
        validate_view(view, trial.instance)
        if view["connected"]:
            require(alive(view["reader"]), "Missing bridge")
            connected.append(view["reader"][0])
    require(len(set(connected)) == len(connected) == facts["clients"] - 1
            and host_pids(facts) == [host[0]], "Extra client or changed host")
    require(connected_views(trial.run, trial.instance, trial.pair) == set(trial.pair.roots),
            "Both pilot tabs must have finished their turns, background work and approvals")


def operator_only():
    require(os.name == "nt" and sys.version_info >= (3, 13) and sys.stdin.isatty()
            and not any(os.environ.get(k) for k in ("CODEX_THREAD_ID", "CODEX_SESSION_ID", "GORYNYCH_TEST_REQUIRE_ISOLATION")),
            "Use the staged launcher in a separate operator console")


def prior_source(trial, host, stop):
    trial.protected()
    index = read_json(trial.run / "backup.json")
    verify_tree(trial.copy, index)
    return verify_return_source(trial.old.data, index, pipe=trial.old.pipe,
                                workspaces=trial.pair.roots.values(), host=host[0],
                                started=read_json(trial.run / "launch-intent.json")["started"], stopped=stop)


def verify_detached(trial, bridge, host):
    """The pilot owner must have voluntarily released its direct and editor clients."""
    require(not alive(bridge["controller"]) and not alive(bridge["coordinator"]),
            "Exit the private pilot console first")
    require(alive(host), "Pilot host changed before retirement")
    for path in (trial.run / "views").glob("*.json"):
        view = read_json(path)
        validate_view(view, trial.instance)
        require(not view["connected"] and not alive(view["reader"]), "A pilot bridge remains open")
    facts = trial.current()
    quiet(facts)
    require(host_pids(facts) == [host[0]], "Unexpected pilot host")


def await_detach(trial, bridge, host):
    print("Close only the private pilot Zed. In the OLD pilot> console press Ctrl+C once.")
    input("After both have exited, return here and press Enter. ")
    for i in range(60):
        try:
            verify_detached(trial, bridge, host)
            return
        except ValueError:
            if i == 59:
                raise
            time.sleep(.5)


def verify_retired(trial, bridge, host):
    from native_cutover_process import protect_old
    retirement = read_json(trial.run / "retired.json")
    require(not alive(bridge["controller"]) and not alive(bridge["coordinator"])
            and (trial.run / "closed").is_file() and (trial.run / "disconnected.json").is_file()
            and retirement["owned"][:2] == [trial.instance, host]
            and not any(map(alive, retirement["owned"])) and not pipe_present(trial.pilot.pipe),
            "Pilot shutdown is incomplete")
    protect_old(trial.pilot)
    trial.protected()
    return retirement


def retire_pair(run, proof, work):
    """Operator-only exit for a reviewed fault. The admission fence stays closed on uncertainty."""
    operator_only()
    trial, bridge, host = inspect_trial(run, proof)
    packet = review_mail(trial, proof, work)
    seal = work / "admission.json"
    if not seal.is_file():
        check_views(trial, bridge, host)
        require(not any((run / marker).exists() for marker in
                        ("disconnected.json", "closed", "retired.json")), "Unexpected previous retirement")
        print(f"Confirmed {packet['confirmed']} deliveries and one exact late Steer already in native history.")
        print("That letter stays unconfirmed in the private pilot backup. Nothing will resend it.")
        print("Both tabs are idle. Do not send further input in either tab.")
        require(input("Type SWITCH to close admission and retire this pilot: ").strip() == "SWITCH",
                "Switch cancelled by operator")
        check_views(trial, bridge, host)
        (run / "drain").touch(exist_ok=True)
        for _ in range(2):
            check_views(trial, bridge, host)
            time.sleep(.35)
        review_mail(trial, proof, work)
        check_views(trial, bridge, host)
        write_json(seal, {"observed": now(), "service": trial.instance, "host": host, "mail": proof["mail"]})

    record = read_json(seal)
    require(record["service"] == trial.instance and record["host"] == host and record["mail"] == proof["mail"]
            and (run / "drain").is_file(), "Unexpected admission evidence")
    if not (run / "retired.json").is_file():
        if alive(bridge["controller"]) or alive(bridge["coordinator"]):
            await_detach(trial, bridge, host)
        verify_detached(trial, bridge, host)
        review_mail(trial, proof, work)
        path = run / "disconnected.json"
        note = {"delivered": packet["confirmed"], "unconfirmed": packet["unconfirmed"],
                "inHistory": packet["foundInHistory"], "held": [None, None],
                "source": "faulted pilot, preserved without redelivery", "mail": proof["mail"]}
        if not path.exists():
            write_json(path, {**note, "closed": now()})
        saved = read_json(path)
        require(all(saved.get(k) == v for k, v in note.items()), "Changed closing evidence")
        (run / "closed").touch(exist_ok=True)
        verify_detached(trial, bridge, host)
        trial.finish_retirement()
    retirement = verify_retired(trial, bridge, host)
    review_mail(trial, proof, work)
    return prior_source(trial, host, retirement["stopped"])
