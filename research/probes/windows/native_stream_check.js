// Windows, Node 22+. Run only on an isolated pilot build. The source process
// sends only initialize and _session/read to the actual adapter.
// It has no forwarding path for other RPCs. The driver receives no model turn.
"use strict";
const fs = require("node:fs");
const path = require("node:path");
const os = require("node:os");
const {spawn} = require("node:child_process");
const {createHash, randomUUID} = require("node:crypto");
const {createInterface} = require("node:readline");
const {once} = require("node:events");
const {performance} = require("node:perf_hooks");

function requireTest(value, detail) {
    if (!value) throw Object.assign(new Error(detail), {fixture: true});
}
function launch(exe, args, settings) {
    const child = spawn(exe, args, {windowsHide: true, stdio: ["pipe", "pipe", "ignore"], ...settings});
    child.stdin.on("error", () => {});
    return child;
}
function lines(input) {
    return createInterface({input, crlfDelay: Infinity});
}
async function send(output, frame) {
    if (!output.write(JSON.stringify({jsonrpc: "2.0", ...frame}) + "\n"))
        await once(output, "drain");
}
function counter() {
    // Match address, order, entity fields and payloads. Control capabilities
    // and top-level metadata can differ across the two ACP connections.
    const hash = createHash("sha256");
    const start = performance.now();
    const counts = {rows: 0, bytes: 0, largest: 0, markers: 0, users: 0, answers: 0, terminals: 0, tools: 0};
    const marked = new Set();
    function observe(id, update) {
        const {sessionUpdate: kind} = update;
        if (kind === "cursor_update" || kind === "usage_update" || kind === "session_info_update") return;
        if (kind === "replay_complete") {
            requireTest(!marked.has(id), "duplicate marker");
            marked.add(id);
            counts.markers++;
        }
        if (kind === "user_message") counts.users++;
        if (kind === "agent_message") counts.answers++;
        if (kind === "terminal_update") counts.terminals++;
        if (kind === "tool_call_update") counts.tools++;
        const body = {...update};
        delete body._meta;
        if (["tool_call_update", "terminal_update", "subagent_update"].includes(kind)) delete body.capabilities;
        if (kind === "subagent_update" && !marked.has(id)) delete body.state;
        const row = JSON.stringify([id, body]);
        const size = Buffer.byteLength(row);
        if (!counts.rows) counts.firstMs = Math.round(performance.now() - start);
        counts.rows++;
        counts.bytes += size;
        counts.largest = Math.max(counts.largest, size);
        hash.update(row + "\n");
    }
    return {observe, marked, finish: () => ({...counts, ms: Math.round(performance.now() - start), tag: hash.digest("hex")})};
}
const key = "gorynych/streamCheck";
const init = {protocolVersion: 2, info: {name: "native-stream-check", version: "1"}, capabilities: {}};
function request(id, method, params) {
    return {id, method, params};
}

// Gorynych launches this copy in the adapter slot. Only aliases are listed.
// No user ID received from Gorynych can select an arbitrary real session.
async function source(setup) {
    const {roots, ids, entry, cwd} = setup;
    // Never log native session content, even on a failed check.
    const upstream = launch(process.execPath, [entry], {env: {...process.env, APP_SERVER_LOGS: ""}});
    let finished = false;
    upstream.once("exit", () => { if (!finished) process.exit(1); });
    const stream = lines(upstream.stdout)[Symbol.asyncIterator]();
    const next = async () => {
        const raw = await stream.next();
        requireTest(!raw.done, "unexpected source exit");
        return JSON.parse(raw.value);
    };
    let sequence = 0;
    async function read(index, id) {
        const sid = ids[index];
        let call = ++sequence, changed = 0;
        const check = counter();
        const start = () => send(upstream.stdin,
            request(call, "_session/read", {sessionId: sid, replayFrom: {type: "start"}}));
        await start();
        const declared = new Set([roots[index]]);
        let inputRows = 0, inputBytes = 0;
        // The root alias keeps the test service from addressing the real writer.
        const alias = value => value === sid ? roots[index] : value;
        while (true) {
            const frame = await next();
            if (frame.id !== undefined) {
                // The live owner may append between the adapter's two
                // scans. Retry only its explicit refusal, before any output.
                // This applies to the fixture's read-only call alone.
                if (frame.id === call && !frame.method && !frame.result && frame.error?.code === -32603 &&
                    !inputRows && changed < 3 &&
                    JSON.stringify(frame.error).includes("Session history changed while it was being read. Retry the read.")) {
                    changed++;
                    call = ++sequence;
                    await start();
                    continue;
                }
                requireTest(frame.id === call && frame.result && !frame.method && !frame.error, "read failed");
                break;
            }
            if (frame.method !== "session/update") continue;
            const update = frame.params.update;
            const address = alias(frame.params.sessionId);
            requireTest(declared.has(address), "undeclared source address");
            inputRows++;
            inputBytes += Buffer.byteLength(JSON.stringify(update));
            for (const field of ["senderSessionId", "recipientSessionId", "sessionId"])
                if (field in update) update[field] = alias(update[field]);
            if (update.sessionUpdate === "subagent_update") declared.add(update.sessionId);
            if (update.sessionUpdate === "session_info_update") {
                // Keep titles and workspace metadata outside this test catalog.
                await emit(address, {sessionUpdate: "session_info_update", title: "Test tab"});
            } else await emit(address, update);
        }
        requireTest([...declared].every(address => check.marked.has(address)), "missing replay marker");
        // _session/read has no active root. Supply just the scripted idle
        // after a verified complete read so the pilot can finish opening.
        await emit(roots[index], {sessionUpdate: "state_update", state: "idle", background: []});
        const receipt = {...check.finish(), inputRows, inputBytes, changed};
        await send(process.stdout, {id, result: {_meta: {[key]: receipt}}});

        async function emit(sessionId, update) {
            check.observe(sessionId, update);
            await send(process.stdout, {method: "session/update", params: {sessionId, update}});
        }
    }
    try {
        for await (const line of lines(process.stdin)) {
            const {id, method, params} = JSON.parse(line);
            if (id === undefined) continue;
            if (method === "initialize" && sequence === 0) {
                await send(upstream.stdin, request(++sequence, "initialize", init));
                const reply = await next();
                requireTest(reply.id === sequence && reply.result?.protocolVersion === 2, "ACP v2 required");
                await send(process.stdout, {id, result: reply.result});
            } else if (method === "session/list") {
                const sessions = roots.map(sessionId => ({sessionId, cwd, title: "Test tab"}));
                await send(process.stdout, {id, result: {sessions}});
            } else if (method === "session/resume" && roots.includes(params.sessionId) &&
                       params.replayFrom?.type === "start" && !params.mcpServers?.length) {
                await read(roots.indexOf(params.sessionId), id);
            } else if (method === "session/close") {
                await send(process.stdout, {id, result: {}});
            } else {
                await send(process.stdout, {id, error: {code: -32601, message: "Read-only fixture"}});
            }
        }
    } finally { finished = true; upstream.stdin.end(); }
}

async function driver() {
    const {GORYNYCH_TEST_NATIVE_EXE: exe, GORYNYCH_CODEX_DIALOGUE_ENTRY: entry,
        GORYNYCH_TEST_STREAM_CLI: cli, GORYNYCH_TEST_STREAM_FIRST: first, GORYNYCH_TEST_STREAM_SECOND: second} = process.env;
    requireTest(process.platform === "win32" && [entry, exe, cli].every(p => p && path.isAbsolute(p) && fs.statSync(p).isFile()),
        "select the three test binaries");
    requireTest(first && second && first !== second, "two distinct source IDs required");
    const pipe = "gyn207-" + randomUUID();
    const home = fs.mkdtempSync(path.join(os.tmpdir(), "gyn207-read-"));
    const data = path.join(home, "service");
    const cwd = path.join(home, "workspace");
    fs.mkdirSync(data);
    fs.mkdirSync(cwd);
    const roots = [randomUUID(), randomUUID()];
    const options = {cwd, env: {...process.env,
        PATH: path.dirname(cli) + path.delimiter + process.env.PATH,
        GORYNYCH_TEST_REQUIRE_ISOLATION: "1",
        GORYNYCH_STREAM_INNER: JSON.stringify({roots, ids: [first, second], entry, cwd})}};
    const args = ["acp", "--agent", "codex-acp", "--pipe", pipe, "--data", data, "--agents", "codex-acp",
        "--default-agent", "codex-acp", "--hosts", "on", "--upstream-acp-v2", "codex-acp",
        "--no-channel", "--no-peers", "--codex-acp-executable", __filename, "--native-test-mode", "pilot",
        ...roots.flatMap(root => ["--native-test-root", root])];
    console.log("Test directory " + path.basename(home));
    const readers = [];
    let identity, hostId;
    try {
        for (let reader = 1; reader <= 2; reader++) {
            const bridge = launch(exe, args, options);
            readers.push(bridge);
            // Test watchdog for a stuck pipe. A progressing replay can
            // exceed this interval any number of times.
            const guard = setTimeout(() => bridge.kill(), 120000);
            bridge.once("exit", () => clearTimeout(guard));
            const stream = lines(bridge.stdout)[Symbol.asyncIterator]();
            const check = async (id, method, params, progress) => {
                await send(bridge.stdin, request(id, method, params));
                while (true) {
                    const {value, done} = await stream.next();
                    guard.refresh();
                    requireTest(!done, "bridge closed during " + method);
                    const reply = JSON.parse(value);
                    if (reply.id !== undefined) {
                        requireTest(reply.id === id && !reply.method, "unexpected response");
                        if (reply.error) {
                            const {tag, ...received} = progress?.finish() ?? {};
                            console.log(JSON.stringify({method, code: reply.error.code, received}));
                            throw new Error("RPC failed");
                        }
                        return reply.result;
                    }
                    if (reply.method === "session/update") {
                        if (progress) progress.observe(reply.params.sessionId, reply.params.update);
                        else requireTest(["state_update", "usage_update", "session_info_update"].includes(
                            reply.params.update.sessionUpdate), "history outside requested opening");
                    }
                }
            };
            const hello = await check(1, "initialize", {...init, _meta: {"gorynych/requests": false}});
            requireTest(hello.protocolVersion === 2, "wrong protocol");
            const status = await check(2, "_gorynych/status", {});
            requireTest(Number.isInteger(status.processId), "missing process identity");
            identity ??= status.processId;
            requireTest(status.processId === identity, "different generation");
            for (let i = 0; i < roots.length; i++) {
                const expectedSession = roots[i];
                const measure = counter();
                const result = await check(i + 3, "session/resume",
                    {sessionId: expectedSession, replayFrom: {type: "start"}}, measure);
                const reached = measure.finish();
                const expected = result?._meta?.[key];
                const match = !!expected && expected.tag === reached.tag;
                const withoutTag = ({tag, ...other}) => other;
                console.log(JSON.stringify({reader, index: i + 1, match,
                    source: expected && withoutTag(expected), client: withoutTag(reached)}));
                requireTest(match && measure.marked.has(expectedSession), "output mismatch");
                const current = await check(5 + i, "_gorynych/status", {});
                const hosts = current.agents?.[0]?.hosts;
                requireTest(current.processId === identity && hosts?.length === 1 &&
                    hosts[0].current && hosts[0].hostId, "need one current host");
                hostId ??= hosts[0].hostId;
                requireTest(hostId === hosts[0].hostId, "host changed between openings");
            }
        }
    } finally {
        for (const p of readers) p.stdin.end();
        for (const p of readers) if (p.exitCode === null && !p.signalCode)
            await once(p, "exit", {signal: AbortSignal.timeout(15000)}).catch(() => p.kill());
        const stop = launch(exe, ["shutdown", "--pipe", pipe], options);
        stop.stdin.end();
        stop.stdout.resume();
        const [code] = await once(stop, "exit", {signal: AbortSignal.timeout(45000)});
        requireTest(code === 0, "test shutdown failed");
        requireTest(!fs.readdirSync(data, {recursive: true}).some(p => /[.](jsonl|db|sqlite)$/i.test(p)), "unexpected storage");
        console.log("Stopped isolated service without a journal");
    }
}
if (process.argv.includes("--version")) console.log("read-only-source 1.0");
else {
    const opts = process.env.GORYNYCH_STREAM_INNER;
    const run = opts ? source(JSON.parse(opts)) : driver();
    run.catch(error => {
        if (!opts) console.error(error.fixture ? error.message : error.name + " in isolated replay test");
        if (opts) process.exit(1);
        process.exitCode = 1;
    });
}
