import json
from pathlib import Path
import tempfile
import unittest

from check_input_identity import compare


class IdentityTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.pairs = [dict(adapter="adapter", root="root", kind=kind, native=f"n{i}", service=f"s{i}")
                      for i, kind in enumerate(("prompt", "steer", "prompt"))]
        self.write("pairs", self.pairs)
        self.write("live", self.events("service"))
        self.write("source", self.events("native"))
        for i in (1, 2):
            self.write(f"cold-{i}", self.events("native", True))
            self.write(f"client-{i}", self.events("native", True) + [{"sessionUpdate": "replay_complete"}])

    def events(self, field, replay=False):
        result = []
        for pair in self.pairs:
            key = pair[field]
            if replay:
                result.append(dict(sessionUpdate="user_message", messageId=key, content=[]))
            result.append(dict(sessionUpdate="user_message_chunk", messageId=key,
                               content=dict(type="text", text="same")))
        return result

    def write(self, name, events):
        (self.directory / (name + ".jsonl")).write_text(
            "".join(json.dumps(row) + "\n" for row in events), encoding="utf-8")

    def test_exposed_and_adapter_identity_are_distinct(self):
        self.write("client-2", self.events("service", True) + [{"sessionUpdate": "replay_complete"}])
        first, second = compare(self.directory)
        self.assertEqual((first["unchanged_public_ids"], second["unchanged_public_ids"]), (0, 3))
        self.assertEqual(first["old_ids_with_binding"], 3)

    def test_repeated_text_cannot_mask_changed_binding(self):
        self.pairs[1]["native"], self.pairs[2]["native"] = "n2", "n1"
        self.write("pairs", self.pairs)
        with self.assertRaisesRegex(ValueError, "source binding"):
            compare(self.directory)

    def test_incomplete_client_and_cross_scope(self):
        self.write("client-1", self.events("native", True))
        with self.assertRaisesRegex(ValueError, "incomplete"):
            compare(self.directory)
        self.pairs[1]["root"] = "other"
        self.write("pairs", self.pairs)
        with self.assertRaisesRegex(ValueError, "mixed scope"):
            compare(self.directory)
