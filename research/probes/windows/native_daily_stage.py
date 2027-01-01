"""Assemble this machine's private #207 Windows candidate in a fresh directory.

Use the project's package manifest format. A local Claude build is a separate
executable override. Its files must never replace a released npm lock slot.
No service management, settings writes to an existing profile or model calls.
"""

import argparse
import hashlib
import os
from pathlib import Path
import re
import sys

from native_cutover_store import (absolute_directory, copy_leaf, digest, read_json,
                                  separate, tree, write_json)
from native_switch_review import require

ENTRY = "Gorynych.Service.exe"
BUNDLE = "adapters/e6d5ac17ee3ecee6"
BUNDLE_HASH = "babb8813a065d17964193c5563ea250f226857321d7e4a61c8616c6156602a70"
CLAUDE = "node_modules/@agentclientprotocol/claude-agent-acp"
# JS from native-steer-pilot-207 commit 276c49c. Only these three executable
# modules differ in the runtime portion of the published Claude tree.
PATCH = {
    "dist/steering.js": "8cab6b3c5cf70b46f7b7a732d97fd1896c067a956a55e508e2fe22ea63bf10a2",
    "dist/v2/agent.js": "d1a1beb2a1d4c28d3e76f47c03b792a40dee45c5e54a30d420a13ee4e659d98c",
    "dist/v2/session.js": "50345a5bcddeee061e082edf075bbb35a88f69399d736e82c6588617d2f37182",
}
EXTRAS = {
    "LICENSE": "0562f98ca03256d376d126531b4c5776a5ca0a3619c38d12378b361951b3af74",
    "outside/Gorynych.Outside.exe": "f27822c2fe988de56574d213b8a210350f1d9ea8440c8f98f391654a012425d3",
    "tools/gorynych-adopt-claude.exe": "3bb8bca87952204b3b723c12c050b059a4de3262fa8534dc4c96d35515cbdb4b",
    "tools/aspnetcorev2_inprocess.dll": "c98618a0ad2b82cd8319990582dc39d93860aefa624f9ff9f28061e6ec10cedb",
}
MANIFEST = "gorynych-package.json"


def folder_hash(entries):
    value = hashlib.sha256()
    for path, checksum in sorted(entries.items()):
        value.update(path.encode("utf-8") + b"\0" + bytes.fromhex(checksum))
    return value.hexdigest()


def folder_index(directory):
    files, _ = tree(directory)
    return {path: digest(directory / path) for path in files}


def copy_files(source, dest, files, overrides=None):
    """No overwrites, symlinks, hardlinks or untrusted relative names."""
    absolute_directory(source)
    absolute_directory(dest)
    for name, checksum in files.items():
        relative = Path(name)
        require(relative.parts and not relative.anchor and ".." not in relative.parts and
                relative.as_posix() == name and ":" not in name, "Invalid source path")
        item = dest / relative
        item.parent.mkdir(parents=True, exist_ok=True)
        absolute_directory(item.parent)
        src = (overrides or {}).get(name, source / relative)
        absolute_directory(src.parent)
        copied, same = copy_leaf(src, item)
        require(same and copied["sha256"] == checksum, "File changed during private staging")


def settings(installation, *, peers=True, allowed=None):
    require(installation.is_absolute(), "Use an absolute installation directory")
    config = dict(agents=["claude-acp", "codex-acp"], hosts="on", nativeSessions=True,
                  acpV2=True, upstreamAcpV2=True, journalShadow=False, ahp="off",
                  claudeAcpExecutable=str(installation / LOCAL / CLAUDE / "dist/index.js"))
    if not peers:
        config["noPeers"] = True
    if allowed is not None:
        require(peers and len(allowed) == len(set(allowed)) > 0, "Empty or repeated peer selection")
        config["nativePeerRoots"] = list(allowed)
    return config


LOCAL = "adapters/claude-" + folder_hash(PATCH)[:16]


def check_payload(files, sha256):
    require(files.get(ENTRY) == sha256 and re.fullmatch("[a-f0-9]{64}", sha256),
            "Wrong native service binary")
    for path, checksum in EXTRAS.items():
        require(files.get(path) == checksum, "Unexpected helper build")
    released = {k[len(BUNDLE)+1:]: v for k, v in files.items() if k.startswith(BUNDLE + "/")}
    require(folder_hash(released) == BUNDLE_HASH, "Wrong release adapter bundle")
    custom = {k[len(LOCAL)+1:]: v for k, v in files.items() if k.startswith(LOCAL + "/")}
    expected = patched_files(released)
    require(expected == custom, "Changed Claude adapter or dependency")
    require(len(files) == len(EXTRAS) + 1 + len(released) + len(custom)
            + int("aspnetcorev2_inprocess.dll" in files), "Unrecognized distribution files")


def patched_files(files):
    # Keep the distribution's exact dependency closure and notices. This
    # executable override uses the installed Node on PATH.
    changes = {f"{CLAUDE}/{key}": sha for key, sha in PATCH.items()}
    require(changes.keys() <= files.keys(), "Incomplete release package")
    return {**files, **changes}


def validate(directory, sha256, *, manifest_sha=None):
    absolute_directory(directory)
    if manifest_sha is not None:
        require(digest(directory / MANIFEST) == manifest_sha, "Unexpected installer manifest")
    manifest = read_json(directory / MANIFEST)
    require(manifest["product"] == "gorynych" and manifest["schemaVersion"] == 1
            and manifest["entry"] == ENTRY and manifest["os"] == "windows" and manifest["arch"] == "x64",
            "Wrong service package")
    files = folder_index(directory)
    require(files.pop(MANIFEST) == digest(directory / MANIFEST) and manifest["files"] == files,
            "Distribution verification failed")
    check_payload(files, sha256)
    return manifest


def assemble(installed, publish, claude, output, sha256, commit):
    require(os.name == "nt" and sys.version_info >= (3, 13), "Private build requires Python 3.13+ on Windows")
    require(output.is_absolute() and ".." not in output.parts and not output.exists(), "Use a fresh output directory")
    require(re.fullmatch("[a-f0-9]{40}", commit) and re.fullmatch("[a-f0-9]{64}", sha256),
            "Expected full service commit and SHA-256")
    for root in (installed, publish, claude):
        separate(root, output)
    released = folder_index(installed / BUNDLE)
    require(folder_hash(released) == BUNDLE_HASH, "Installed adapters have changed")
    for name, checksum in PATCH.items():
        require(digest(claude / name) == checksum, "Unrecognized Claude build")
    require(digest(publish / ENTRY) == sha256, "Service build differs from the accepted AOT")
    output.mkdir(mode=0o700)
    main = {ENTRY: sha256}
    dll = publish / "aspnetcorev2_inprocess.dll"
    if dll.exists():
        main[dll.name] = digest(dll)
    copy_files(publish, output, main)
    copy_files(installed, output, EXTRAS)
    (output / BUNDLE).mkdir(parents=True)
    (output / LOCAL).mkdir(parents=True)
    copy_files(installed / BUNDLE, output / BUNDLE, released)
    copy_files(output / BUNDLE, output / LOCAL, patched_files(released),
               {f"{CLAUDE}/{item}": claude / item for item in PATCH})
    files = folder_index(output)
    check_payload(files, sha256)
    manifest = dict(schemaVersion=1, product="gorynych", version="1.0.0+" + commit, os="windows",
                    arch="x64", entry=ENTRY, files=files)
    write_json(output / MANIFEST, manifest)
    require(read_json(output / MANIFEST) == manifest, "Incomplete package")
    return len(files), digest(output / MANIFEST)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--installed", required=True, type=Path)
    parser.add_argument("--publish", required=True, type=Path)
    parser.add_argument("--claude", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--sha256", required=True)
    parser.add_argument("--commit", required=True)
    args = parser.parse_args()
    count, checksum = assemble(args.installed, args.publish, args.claude, args.output, args.sha256.lower(), args.commit)
    print(f"Verified package, files={count} manifest={checksum}")


if __name__ == "__main__":
    main()
