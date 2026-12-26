import json
import tempfile
import unittest
from pathlib import Path

from history_overlay import assemble, facts, identity, inventory


class OverlayTests(unittest.TestCase):
    scope = ("codex-acp", "root")
    headers = [{"sessionUpdate": "user_message", "messageId": key, "content": "same"}
               for key in ("one", "two")]

    def links(self, *pairs):
        return [v for _, v in assemble(self.scope, self.headers, pairs)]

    def test_partial_and_repeated_evidence(self):
        pair = (self.scope, "new", "two")
        self.assertEqual(self.links(), [None, None])
        self.assertEqual(self.links(pair, pair), [None, "new"])
        self.assertEqual(self.links((("codex-acp", "other"), "new", "two")), [None, None])

    def test_ambiguous_evidence(self):
        one = (self.scope, "service", "one")
        self.assertEqual(self.links(one, (self.scope, "service", "two")), [None, None])
        self.assertEqual(self.links(one, (self.scope, "other", "one")), [None, None])
        self.assertEqual(self.links((self.scope, "two", "one")), [None, None])

    def test_duplicate_and_wrong_role(self):
        agent = {"sessionUpdate": "agent_message", "messageId": "two"}
        replay = [self.headers[0], self.headers[0], agent]
        evidence = [(self.scope, "a", "one"), (self.scope, "b", "two")]
        self.assertEqual(assemble(self.scope, replay, evidence), [(r, None) for r in replay])

    def test_unanchored_legacy_end_and_v2_companion(self):
        old = {"sessionUpdate": "session_info_update", "_meta": {"gorynych/agentTurn": "ended"}}
        new = {"sessionUpdate": "user_message_chunk", "messageId": "id", "content": "excluded",
               "_meta": {"gorynych/promptId": "p", "gorynych/agentTurn": "started"},
               "_gorynychJournal": {"version": 2, "turnState": {"state": "running",
                                                               "sessionUpdate": "state_update"}}}
        result = list(facts([old, new]))
        self.assertEqual([r[2] for r in result], [None, "id", "p"])
        self.assertNotIn("excluded", str(result))

    def test_identity_across_cold_restarts(self):
        with tempfile.TemporaryDirectory() as folder:
            directory = Path(folder)
            journal = directory / "journal"
            journal.mkdir()

            def save(name, data):
                path = directory / (name + ".jsonl")
                path.write_text("".join(json.dumps(row) + "\n" for row in data), encoding="utf-8")
                return path

            pairs = [{"adapter": self.scope[0], "root": self.scope[1], "service": f"s{i}",
                      "native": f"n{i}", "kind": kind}
                     for i, kind in enumerate(("prompt", "steer", "prompt"))]
            save("pairs", pairs)
            receipt = {"state": "Handed", "messageId": "s1",
                       "native": {"adapter": self.scope[0], "sessionId": self.scope[1], "messageId": "n1"}}
            (journal / "test.prompt-receipts.json").write_text(json.dumps({"key": receipt}), encoding="utf-8")
            transcript = save("native", [{"type": "session_meta", "payload": {"id": self.scope[1]}}] + [
                {"type": "event_msg", "payload": {"type": "item_completed",
                 "item": {"type": "UserMessage", "client_id": row["native"]}}} for row in pairs])

            def messages(key):
                for row in pairs:
                    yield {"sessionUpdate": "user_message", "messageId": row[key]}
                    yield {"sessionUpdate": "user_message_chunk", "messageId": row[key],
                           "content": {"text": "same"}}

            save("live", messages("service"))
            for name in ("source", "cold-1", "cold-2", "client-1", "client-2"):
                save(name, messages("native"))
            counts = identity(directory, transcript)
            self.assertEqual(counts, {"full": 3, "receipt": 1, "empty": 0, "ambiguous": 1,
                                      "public_receipt": 1, "public_empty": 0})
            for index in (0, 2):
                pairs[index]["service"] = pairs[index]["native"]
            save("pairs", pairs)
            save("live", messages("service"))
            direct = identity(directory, transcript)
            self.assertEqual((direct["public_receipt"], direct["public_empty"]), (3, 2))
            swapped = list(messages("native"))
            save("client-2", swapped[:2] + swapped[4:] + swapped[2:4])
            with self.assertRaisesRegex(ValueError, "cold inputs"):
                identity(directory, transcript)

    def test_bad_file_and_existing_output(self):
        with tempfile.TemporaryDirectory() as folder:
            directory = Path(folder)
            (directory / "bad.jsonl").write_text("{}\n", encoding="utf-8")
            self.assertEqual(inventory(directory)[0]["rejected"], 1)
            with self.assertRaises(FileExistsError):
                inventory(directory)
