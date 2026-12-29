// The comparison can inspect active sessions. Exercise its source boundary
// with scripted ACP on both sides, without an installed harness or service.
"use strict";
const assert = require("node:assert/strict");
const {spawnSync} = require("node:child_process");
const {join} = require("node:path");
const {createInterface} = require("node:readline");
const {test} = require("node:test");

const ids = ["original-a", "original-b"], roots = ["alias-a", "alias-b"];
const start = sessionId => ({sessionId, replayFrom: {type: "start"}});
const call = (method, params) => ({method, params});
const refusal = {code: -32603, message: "Session history changed while it was being read. Retry the read."};

async function adapter(scenario) {
    const send = frame => console.log(JSON.stringify({jsonrpc: "2.0", ...frame}));
    let reads = 0;
    for await (const line of createInterface({input: process.stdin})) {
        const {id, method, params} = JSON.parse(line);
        if (id === 1) {
            assert.equal(method, "initialize");
            send({id, result: {protocolVersion: 2}});
            continue;
        }
        assert.equal(method, "_session/read");
        const sessionId = ids[scenario === "complete" && reads >= 3 ? 1 : 0];
        assert.deepEqual(params, start(sessionId));
        reads++;
        if (reads <= 2 || (scenario === "exhaust" && reads <= 4)) {
            send({id, error: refusal});
            continue;
        }
        const update = row => send({method: "session/update", params: {sessionId, update: row}});
        if (scenario === "child") update({sessionUpdate: "subagent_update", sessionId: "child"});
        update({sessionUpdate: "agent_message", messageId: "m", content: []});
        if (scenario === "partial" && reads === 3) {
            send({id, error: refusal});
            continue;
        }
        update({sessionUpdate: "replay_complete"});
        send({id, result: {}});
    }
}

function run(scenario, requests) {
    const input = [call("initialize", {protocolVersion: 2}), ...requests]
        .map((frame, i) => JSON.stringify({jsonrpc: "2.0", id: i + 1, ...frame}) + "\n").join("");
    const worker = spawnSync(process.execPath, [join(__dirname, "native_stream_check.js")], {
        input, encoding: "utf8", timeout: 15000, windowsHide: true,
        env: {...process.env, SCRIPTED_STREAM_SOURCE: scenario,
            GORYNYCH_STREAM_INNER: JSON.stringify({roots, ids, entry: __filename, cwd: __dirname})},
    });
    assert.ifError(worker.error);
    const frames = worker.stdout.trim().split(/\r?\n/).map(line => JSON.parse(line));
    assert.equal(frames[0].result.protocolVersion, 2);
    return {status: worker.status, frames: frames.slice(1)};
}

if (process.env.SCRIPTED_STREAM_SOURCE) {
    adapter(process.env.SCRIPTED_STREAM_SOURCE).catch(() => process.exit(1));
} else {
    test("only the two aliases can read from start, with no tool setup or session writes", () => {
        const denied = ["session/create", "session/new", "session/prompt", "session/cancel", "_session/steering",
            "_session/read", "session/fork", "session/update"].map(method => call(method, start(roots[0])));
        denied.push(...[start(ids[0]), start("other"), {...start(roots[0]), replayFrom: {type: "cursor"}},
            {...start(roots[1]), mcpServers: [{}]}].map(params => call("session/resume", params)));
        const {status, frames} = run("complete", [...denied,
            ...roots.map(root => call("session/resume", {...start(root), mcpServers: []}))]);
        assert.equal(status, 0);
        const codes = frames.slice(0, denied.length).map(f => f.error?.code);
        assert.deepEqual(codes, denied.map(() => -32601));
        const rows = frames.filter(f => f.method === "session/update").map(f => f.params.sessionId);
        assert.deepEqual(rows, roots.flatMap(root => [root, root, root]));
        const receipts = frames.filter(f => f.result).map(f => f.result._meta["gorynych/streamCheck"].changed);
        assert.deepEqual(receipts, [2, 0]);
    });

    for (const reason of ["partial", "child", "exhaust"])
        test("no successful comparison after " + reason, () => {
            const {status, frames} = run(reason, [call("session/resume", start(roots[0]))]);
            assert.equal(status, 1);
            assert.ok(frames.every(f => f.method === "session/update" && f.params.update.state !== "idle"));
            assert.equal(frames.length, {partial: 1, child: 3, exhaust: 0}[reason]);
        });
}
