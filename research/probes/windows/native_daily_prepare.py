"""Prepare a private offline #207 handoff without changing any live folder or process."""

import argparse
import os
from pathlib import Path
import re
import sys

if __name__ == "__main__" and sys.flags.isolated:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from native_archive import ARCHIVE, HOLDS, PROVIDERS, identity, read_catalog, rehearse
from native_cutover_store import absolute_directory, copy_leaf, digest, now, read_json, separate, write_json
from native_daily_layout import Layout
from native_daily_operator import Handoff, check_task, references
from native_daily_stage import MANIFEST, copy_files, folder_hash, folder_index, settings, validate
from native_daily_trial import inspect_trial, prior_source, review_mail
from native_daily_zed import prepare_channel
from native_switch_review import require

PROGRAMS = ("native_switch_review", "native_cutover_store", "native_cutover_process", "native_cutover_bridge",
            "native_cutover", "native_archive", "native_zed_copy", "native_daily_trial", "native_daily_stage",
            "native_daily_zed", "native_daily_layout", "native_daily_operator", "native_daily_catalog")
ACTIONS = {"check": "Check-Daily", "switch": "Start-Daily", "return": "Return", "verify": "Verify"}


def launcher(directory, interpreter, action, fingerprint):
    require(action in ACTIONS and re.fullmatch("[0-9a-f]{64}", fingerprint), "Invalid handoff command")
    require(interpreter.is_absolute() and not any(k in str(interpreter) for k in ('"', "%", "!", "\n", "\r")),
            "Unsupported command path")
    line = f'"{interpreter}" -I -B -u "%~dp0bin\\native_daily_operator.py" {action} "%~dp0." {fingerprint}'
    script = ("@echo off\r\nsetlocal DisableDelayedExpansion\r\ntitle Gorynych 207\r\n"
              + line + "\r\nset result=%errorlevel%\r\npause\r\nexit /b %result%\r\n")
    with (directory / (ACTIONS[action] + ".cmd")).open("xb") as file:
        file.write(script.encode("ascii"))


def transfer_reference(report, catalog, backup, seed, incoming, installed):
    """Retain the two digest lists and the audit. No test databases enter live service data."""
    providers = read_catalog(report)
    audit = read_json(report / "catalog.json")
    require(set(audit["providers"]) == set(PROVIDERS) and audit["build"], "No verified generation")
    for agent, rows in providers.items():
        stats = audit["providers"][agent]
        require(rows and stats["count"] == len(rows) and stats["pages"] > 0
                and stats["visible"] + stats["archived"] == len(rows), "Incomplete provider audit")
    files = ("catalog.json", *(agent + ".sha256" for agent in PROVIDERS))
    copy_files(report, catalog, {name: digest(report / name) for name in files})
    require(read_catalog(catalog) == providers and read_json(catalog / "catalog.json") == audit,
            "Catalog changed during staging")
    rehearse(backup, catalog, seed)
    require(audit["held"] == len(read_json(seed / HOLDS)["roots"]), "Disagreeing parent stops")
    archived = read_json(seed / ARCHIVE)["roots"]
    for agent in PROVIDERS:
        selected = {identity(root) for provider, root in archived if provider == agent}
        require(audit["providers"][agent]["archived"] == len(selected & providers[agent]),
                "Disagreeing archive flags")
    copy_files(seed, incoming, {path.as_posix(): digest(seed / path) for path in (ARCHIVE, HOLDS)})
    write_json(incoming / "settings.json", settings(installed))
    return audit


def preserve(folder, backup, expected):
    originals = folder_index(folder)
    require(folder_hash(originals) == expected, "Source package changed. Review it before staging.")
    copy_files(folder, backup, originals)
    require(folder_index(backup) == originals and folder_index(folder) == originals, "Incomplete package backup")


def stage(package, report, reviewed, proof, keep, name):
    require(os.name == "nt" and sys.version_info >= (3, 13), "Use Python 3.13 or newer on Windows")
    require(re.fullmatch("daily-[a-z0-9-]{1,48}", name), "Unexpected handoff name")
    local = absolute_directory(Path(os.environ["LOCALAPPDATA"]))
    live, editor, zed = references(local, absolute_directory(Path(os.environ["APPDATA"])))
    require(os.environ["COMPUTERNAME"] == reviewed["machine"], "Reviewed on a different machine")
    require(digest(zed) == reviewed["zed"] and digest(editor) == reviewed["editorSettings"]
            and digest(live["data"] / "settings.json") == reviewed["oldSettings"], "Unexpected settings or editor")
    trial, _, host = inspect_trial(local / "GorynychPilot207/pair", proof)
    require(trial.old.data == live["data"] and trial.old.exe.parent == live["program"], "Wrong previous install")
    check_task(trial.old)
    package = absolute_directory(package)
    report = absolute_directory(report)
    require(digest(report / "catalog.json") == reviewed["report"] and
            read_json(report / "catalog.json")["service"] == reviewed["service"], "Different package audit")
    validate(package, reviewed["service"], manifest_sha=reviewed["manifest"])
    base = local / "GorynychDaily207" / name
    base.parent.mkdir(mode=0o700, exist_ok=True)
    absolute_directory(base.parent)
    for folder in (package, report, trial.run, *live.values()):
        separate(folder, base)
    base.mkdir(mode=0o700)
    incoming = base / "incoming"
    for folder in ("scratch", "bin", "previous", "catalog", "incoming", "incoming/data", "incoming/program",
                   "original-package"):
        (base / folder).mkdir(mode=0o700)
    scratch = base / "scratch"
    print("Checking the pilot evidence and frozen service data.", flush=True)
    review_mail(trial, proof, scratch)
    prior_source(trial, host, now())
    print("Preserving the current package and editor settings.", flush=True)
    preserve(live["program"], base / "original-package", reviewed["oldInstall"])
    copied, stable = copy_leaf(editor, base / "editor-settings.backup")
    require(stable and copied["sha256"] == reviewed["editorSettings"], "Editor configuration changed")
    print("Copying the verified service into private staging.", flush=True)
    copy_files(package, incoming / "program", folder_index(package))
    validate(incoming / "program", reviewed["service"], manifest_sha=reviewed["manifest"])
    audit = transfer_reference(report, base / "catalog", trial.copy, base / "seed", incoming / "data",
                               live["program"])
    print("Checking both editor databases on a detached copy.", flush=True)
    editor_plan = prepare_channel(live["channel"], incoming / "channel", scratch, catalog=base / "catalog",
                                  seed=base / "seed", keep=keep, roots=trial.pair.roots)
    script_dir = Path(__file__).resolve().parent
    copy_files(script_dir, base / "bin", {n + ".py": digest(script_dir / (n + ".py")) for n in PROGRAMS})
    plan = {**reviewed, "version": 1, "path": str(base), "pilot": proof, "pipe": trial.old.pipe,
            "programs": folder_index(base / "bin"), "catalogFiles": folder_index(base / "catalog"),
            "seedFiles": folder_index(base / "seed"), "layout": Layout(live, incoming, base / "previous").plan(),
            "newData": folder_index(incoming / "data"), "editor": editor_plan, "build": audit["build"]}
    write_json(base / "plan.json", plan)
    fingerprint = digest(base / "plan.json")
    print("Checking the complete plan before creating any launcher.", flush=True)
    Handoff(base, fingerprint).check(require_idle=False)
    for action in ("check", "return", "verify", "switch"):
        launcher(base, Path(sys.executable), action, fingerprint)
    print("Prepared", base, fingerprint, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", required=True, type=Path)
    parser.add_argument("--catalog", required=True, type=Path)
    parser.add_argument("--reviewed", required=True, type=Path)
    parser.add_argument("--pilot-proof", required=True, type=Path)
    parser.add_argument("--keep-local", nargs=2, action="append", default=[], metavar=("AGENT", "HASH"))
    parser.add_argument("--name", required=True)
    args = parser.parse_args()
    stage(args.package, args.catalog, read_json(args.reviewed), read_json(args.pilot_proof),
          [tuple(pair) for pair in args.keep_local], args.name)


if __name__ == "__main__":
    main()
