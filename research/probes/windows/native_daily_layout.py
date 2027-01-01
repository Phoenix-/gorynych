"""Reversible same-volume directory changes for the manual, offline #207 switch."""

from dataclasses import dataclass
import os
from pathlib import Path

from native_cutover_store import absolute_directory, ordinary
from native_switch_review import require

ORDER = ("program", "data", "channel")


def directory_id(path):
    if not os.path.lexists(path):
        return None
    absolute_directory(path)
    info = ordinary(path, directory=True)
    require(info.st_ino, "Stable folder IDs required")
    return [info.st_dev, info.st_ino]


@dataclass(frozen=True)
class Layout:
    # Old program goes away first, new program appears last. No executable
    # at the logon task path can start between the two data directories.
    live: dict[str, Path]
    incoming: Path
    saved: Path

    def folders(self):
        require(set(self.live) == set(ORDER), "Unexpected transfer layout")
        result = {key: self.live[key] for key in ORDER}
        for key in ORDER:
            result["next-" + key] = self.incoming / key
            result["old-" + key] = self.saved / key
        for path in result.values():
            absolute_directory(path.parent)
            require(path.name and ".." not in path.parts, "Use a canonical transfer path")
            require(sum(1 for other in result.values() if path.is_relative_to(other)) == 1,
                    "Overlapping data, program or backup paths")
        return result

    @staticmethod
    def operations():
        return ([(key, "old-" + key) for key in ORDER]
                + [("next-" + key, key) for key in reversed(ORDER)])

    def plan(self):
        folders = self.folders()
        start = {key: directory_id(path) for key, path in folders.items()}
        require(all(bool(val) == (not key.startswith("old-")) for key, val in start.items()),
                "Missing source or occupied backup")
        values = [tuple(val) for val in start.values() if val]
        require(len(set(values)) == len(values) and
                all(val[0] == directory_id(self.saved)[0] for val in values),
                "Use independent folders on one disk")
        return start

    def position(self, start, *, keep_channel=False):
        folders = self.folders()
        actual = {key: directory_id(path) for key, path in folders.items()}
        expected = dict(start)
        if keep_channel:
            # Zed may have added drafts or local titles since activation.
            # Its present channel and the original snapshot never move on
            # this path, even when recovering an interrupted return.
            expected["old-channel"] = start["channel"]
            expected["channel"] = start["next-channel"]
            expected["next-channel"] = None
        if expected == actual:
            return 0
        for i, (src, dst) in enumerate(self.steps(keep_channel), start=1):
            require(expected[src] and expected[dst] is None, "Invalid source identities")
            expected[dst], expected[src] = expected[src], None
            if expected == actual:
                return i
        raise ValueError("Unexpected folder change. Preserve all copies and review them.")

    def steps(self, keep_channel):
        return [(src, dst) for src, dst in self.operations() if not keep_channel or "channel" not in (src, dst)]

    def change(self, start, target, guard, *, move=os.rename, keep_channel=False):
        operations = self.steps(keep_channel)
        require(type(target) is int and 0 <= target <= len(operations), "Invalid transfer target")
        current = self.position(start, keep_channel=keep_channel)
        folders = self.folders()
        while current != target:
            forward = current < target
            src, dst = operations[current] if forward else reversed(operations[current - 1])
            guard()
            require(self.position(start, keep_channel=keep_channel) == current and not os.path.lexists(folders[dst]),
                    "Layout changed during transfer")
            # Move only previously recorded ordinary folders, never replace.
            move(folders[src], folders[dst])
            current += 1 if forward else -1
            require(self.position(start, keep_channel=keep_channel) == current, "Unexpected move outcome")
        return current

    def activate(self, start, guard, *, move=os.rename):
        require(self.position(start) == 0, "Review interrupted switch before retry")
        try:
            self.change(start, len(self.operations()), guard, move=move)
        except (Exception, KeyboardInterrupt):
            # No service has been launched yet. Walk the same verified
            # sequence in reverse. Preserve every new file for diagnosis.
            self.change(start, 0, guard)
            raise
