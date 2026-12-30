"""Private Gorynych copies for the local two-root pilot. This module never manages a service."""

from contextlib import closing
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import stat
import time

from native_switch_review import require, review, snapshot

DB = "gorynych.db"
BLOCK = 1024 * 1024


def now():
    return datetime.now(timezone.utc).isoformat()


def ordinary(path, *, directory=False):
    """Refuse symlinks, Windows junctions and non-regular leaves before copying."""
    info = path.lstat()
    require(not getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            and (stat.S_ISDIR if directory else stat.S_ISREG)(info.st_mode),
            "Expected an ordinary local directory or file")
    return info


def absolute_directory(path):
    require(path.is_absolute() and ".." not in path.parts, "Use a full local path")
    for parent in (*reversed(path.parents), path):
        ordinary(parent, directory=True)
    return path.resolve(strict=True)


def digest(path):
    ordinary(path)
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def read_json(path):
    ordinary(path)
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, value):
    with path.open("x", encoding="utf-8", newline="\n") as out:
        json.dump(value, out, sort_keys=True, indent=2)
        out.write("\n")
        out.flush()
        os.fsync(out.fileno())


def tree(folder):
    """Enumerate regular files and empty directories without following links."""
    files, dirs = [], []
    todo = [folder]
    while todo:
        path = todo.pop()
        ordinary(path, directory=True)
        for item in path.iterdir():
            key = item.relative_to(folder).as_posix()
            if stat.S_ISDIR(item.lstat().st_mode):
                ordinary(item, directory=True)
                dirs.append(key)
                todo.append(item)
            else:
                ordinary(item)
                files.append(key)
    return sorted(files), sorted(dirs)


def metadata(info):
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns


def copy_leaf(src, dst):
    """Copy the observed length only. Never chase a growing log."""
    before = ordinary(src)
    h = hashlib.sha256()
    remaining = before.st_size
    with src.open("rb") as source, dst.open("xb") as target:
        require(metadata(before) == metadata(os.fstat(source.fileno())), "Source changed at open")
        while remaining:
            block = source.read(min(BLOCK, remaining))
            require(block, "Source shortened")
            target.write(block)
            h.update(block)
            remaining -= len(block)
    os.utime(dst, ns=(before.st_atime_ns, before.st_mtime_ns))
    require(digest(dst) == h.hexdigest() and ordinary(dst).st_nlink == 1, "Copy verification failed")
    return {"bytes": before.st_size, "sha256": h.hexdigest()}, metadata(before) == metadata(ordinary(src))


def online_image(src, dst):
    """Use SQLite's online backup API to include committed WAL pages. Never use immutable on src."""
    ordinary(src)
    deadline = time.monotonic() + 180

    def progress(_code, _remaining, _count):
        require(time.monotonic() < deadline, "Online copy timed out")

    with dst.open("xb"):
        pass
    with closing(sqlite3.connect(src.as_uri() + "?mode=ro", uri=True)) as reader:
        reader.execute("PRAGMA query_only=ON")
        reader.execute("PRAGMA trusted_schema=OFF")
        with closing(sqlite3.connect(dst)) as writer:
            reader.backup(writer, pages=512, progress=progress, sleep=0.1)
    return verify_image(dst)


def verify_image(path):
    ordinary(path)
    require(not list(path.parent.glob(path.name + "-*")), "Unexpected SQLite sidecar")
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("PRAGMA temp_store=MEMORY")
        require(db.execute("PRAGMA integrity_check").fetchall() == [("ok",)]
                and db.execute("PRAGMA foreign_key_check").fetchone() is None, "Invalid database copy")
    return {"bytes": path.stat().st_size, "sha256": digest(path)}


def separate(source, destination):
    source = absolute_directory(source)
    target = absolute_directory(destination.parent) / destination.name
    require(not target.is_relative_to(source) and not source.is_relative_to(target),
            "Use independent source and backup directories")


def preview(source, destination, images=None):
    """Inventory a running service. This copy is never sufficient for cutover."""
    separate(source, destination)
    files, dirs = tree(source)
    databases = [key for key in files if key.endswith(".db")]
    require(DB in databases, "Missing database")
    if images is None:
        destination.mkdir()
    else:
        # A previous online pass may already have captured the two root databases.
        absolute_directory(destination)
        expected = sorted(images)
        require(tree(destination) == (expected, []) and set(expected) <= set(databases), "Unexpected prior files")
    report = {"scope": "online preview only", "started": now(), "images": {}, "files": {},
              "changing": [], "unreadable": [], "directories": dirs}
    for key in dirs:
        (destination / key).mkdir()
    skip = {key + tail for key in databases for tail in ("", "-wal", "-shm", "-journal")}
    for key in databases:
        if images and key in images:
            saved = verify_image(destination / key)
            require(saved["sha256"] == images[key]["sha256"], "A previous online image changed")
        else:
            saved = online_image(source / key, destination / key)
        report["images"][key] = saved
    # A running service has no trustworthy clean marker, even if a stale one exists.
    for key in files:
        if key in skip or key == "sessions.clean":
            continue
        try:
            record, stable = copy_leaf(source / key, destination / key)
            report["files"][key] = record
            if not stable:
                report["changing"].append(key)
        except (OSError, ValueError):
            report["unreadable"].append(key)
    report["finished"] = now()
    return report


def frozen_copy(source, destination, roots):
    """After guarded stop, verify all bytes on both sides and inspect the copy independently."""
    separate(source, destination)
    before = snapshot(source)
    files, dirs = tree(source)
    destination.mkdir()
    for key in dirs:
        (destination / key).mkdir()
    result = {"scope": "closed copy", "started": now(), "directories": dirs, "files": {}}
    for key in files:
        item, unchanged = copy_leaf(source / key, destination / key)
        require(unchanged, "Source changed during backup")
        result["files"][key] = item
    verify_tree(source, result)
    verify_tree(destination, result)
    require(snapshot(source) == before, "Coordination changed during backup")
    review(destination, roots)
    result["finished"] = now()
    return result


def verify_tree(directory, manifest):
    absolute_directory(directory)
    expected = manifest["files"]
    require(manifest["scope"] == "closed copy" and tree(directory) ==
            (sorted(expected), manifest["directories"]), "Backup membership changed")
    for key, item in expected.items():
        path = directory / key
        require(ordinary(path).st_size == item["bytes"] and digest(path) == item["sha256"],
                "Backup content changed")


def eligible(image, roots, inventory, *, guarded):
    """The cutover stop accounts for one flag. It can never explain a session hold."""
    stops, totals, selected = inventory
    if guarded:
        require(stops and stops[0] and "codex-acp" in stops[1], "Missing cutover stop")
    else:
        require(not stops or not stops[0] and not stops[1], "Pre-existing stop")
    require(len(selected) == len(roots) == 2, "Expected two selected roots")
    for item in selected:
        # Historical assignment cards are inventory. Uncertain delivery is checked below.
        advisory = {"open spawn assignments", "open delegated assignments"}
        allowed = {"sessions"} | advisory | ({"under an adapter or global stop"} if guarded else set())
        require(item["sessions"] == 1 and not (set(item) - allowed),
                "A selected session has an outstanding obligation, hold or hidden state")
    with closing(sqlite3.connect(image.as_uri() + "?mode=ro&immutable=1", uri=True)) as db:
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        for root, cwd in roots.items():
            row = db.execute("SELECT agent,record_json FROM sessions WHERE session_id=?", (root,)).fetchone()
            require(row and row[0] == "codex-acp" and Path(json.loads(row[1])["cwd"]) == cwd,
                    "Unexpected adapter or workspace")
            for table in ("spawn_assignments", "mailbox_assignments"):
                count = db.execute(f"SELECT count(*) FROM {table} WHERE (parent_id=? OR child_id=?) "
                                   "AND delivery IS NOT 'delivered'", (root, root)).fetchone()[0]
                require(not count, "Review an unsettled assignment delivery")
        for (payload,) in db.execute("SELECT payload_json FROM machine_outbounds"):
            item = json.loads(payload)
            require(item.get("sender") not in roots and item.get("target") not in roots,
                    "Review cross-machine routing for this pair")
    return dict(total=dict(totals), selected=list(map(dict, selected)))


def precheck(source, folder, roots):
    from native_switch_review import review_image

    separate(source, folder)
    image = folder / DB
    folder.mkdir()
    data = online_image(source / DB, image)
    result = eligible(image, roots, review_image(image, tuple(roots), None), guarded=False)
    write_json(folder / "check.json", dict(checked=now(), image=data, **result))
    return result
