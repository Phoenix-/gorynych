// Diagnostic for the Claude fork fixture. Reads existing sessions, changes only in-memory records.
import { isDeepStrictEqual } from "node:util";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";

const [modules, dir, source, fork] = process.argv.slice(2);
if (!fork || source === fork) throw Error("Expected node_modules, cwd, source UUID and fork UUID");
const load = name => import(pathToFileURL(resolve(modules, name)).href);
const { getSessionMessages } = await load("@anthropic-ai/claude-agent-sdk/sdk.mjs");
const { loadFullSessionHistory, readHistoryAcrossCompactions } =
    await load("@agentclientprotocol/claude-agent-acp/dist/resumed-session.js");

const baseline = await readHistoryAcrossCompactions(source,
    await getSessionMessages(source, { dir }), undefined, dir);
const chain = await getSessionMessages(fork, { dir });
const records = await loadFullSessionHistory(fork, dir);
const before = await readHistoryAcrossCompactions(fork, chain, undefined, dir, { records });
const positions = new Map();
const aliases = new Map();
for (const [i, row] of records.entries()) {
    if (!row.uuid) continue;
    if (positions.has(row.uuid)) throw Error("Duplicate UUID");
    positions.set(row.uuid, i);
    if (row.forkedFrom) {
        if (row.forkedFrom.sessionId !== source || !row.forkedFrom.messageUuid)
            throw Error("Unrelated fork record");
        aliases.set(row.uuid, row.forkedFrom.messageUuid);
    }
}
let edges = 0;
const candidate = records.map((row, i) => {
    if (row.subtype !== "compact_boundary" || row.type !== "system" ||
        row.logicalParentUuid !== null || row.parentUuid != null) return row;
    const tail = row.compactMetadata?.preservedSegment?.tailUuid;
    if (!tail || !(positions.get(tail) < i) || !aliases.has(row.uuid) || !aliases.has(tail))
        throw Error("Missing fork or preserved tail evidence");
    edges++;
    return { ...row, logicalParentUuid: tail };
});
if (edges !== 1) throw Error("Expected a single candidate");
const after = await readHistoryAcrossCompactions(fork, chain, undefined, dir, { records: candidate });
if (after.length !== baseline.length || after.length <= before.length) throw Error("Unexpected coverage");
let mapped = 0;
for (const [i, row] of after.entries()) {
    const expected = baseline[i];
    if (!row.uuid || (aliases.get(row.uuid) ?? row.uuid) !== expected.uuid ||
        row.type !== expected.type || !isDeepStrictEqual(row.message, expected.message))
        throw Error("Mismatch at " + i);
    if (aliases.has(row.uuid)) mapped++;
}
console.log({ before: before.length, after: after.length, mapped, sameId: after.length - mapped });
