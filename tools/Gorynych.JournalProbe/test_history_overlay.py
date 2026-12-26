import tempfile
import unittest
from pathlib import Path

from history_overlay import assemble, facts, inventory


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

    def test_bad_file_and_existing_output(self):
        with tempfile.TemporaryDirectory() as folder:
            directory = Path(folder)
            (directory / "bad.jsonl").write_text("{}\n", encoding="utf-8")
            self.assertEqual(inventory(directory)[0]["rejected"], 1)
            with self.assertRaises(FileExistsError):
                inventory(directory)
