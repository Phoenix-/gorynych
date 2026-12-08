# Claude ACP v2 edit with permission

The two Git patch frames are an excerpt of the [upstream v0.115.0 edit-with-permission snapshot](https://github.com/agentclientprotocol/claude-agent-acp/blob/v0.115.0/src/tests/acp-scenarios/__snapshots__/v2/edit-with-permission.jsonl).
They retain the upstream test placeholders and cover both the tool update and permission subject.

The complete [upstream v0.115.0 session-load-replay snapshot](https://github.com/agentclientprotocol/claude-agent-acp/blob/v0.115.0/src/tests/acp-scenarios/__snapshots__/v2/session-load-replay.jsonl)
covers terminal output, terminal exit, and a final tool update that references the exited terminal.

The Codex diff is the first tool update in the [upstream v2.13.0 edit fixture](https://github.com/agentclientprotocol/codex-acp/blob/v2.13.0/src/__tests__/CodexACPAgent/data/diff-v2-edit.json).
