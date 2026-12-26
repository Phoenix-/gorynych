// Observe cold retry behavior without a harness, account or network.
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";

const adapter = process.argv[2];
if (!adapter) throw Error("Expected path to a built Claude ACP checkout");
const { PromptKeys } = await import(pathToFileURL(resolve(adapter, "dist/v2/prompt-keys.js")).href);
const logger = { error() {} };
let sends = 0;
async function submit({ uuid, stored }) {
    const prior = await stored?.();
    if (prior !== undefined) return { messageId: prior };
    sends++;
    return { messageId: uuid };
}

const first = await new PromptKeys("root", async () => [], logger).once("batch", submit);
for (const mode of ["retained", "unavailable", "empty"]) {
    const keys = new PromptKeys("root", async () => {
        if (mode === "unavailable") throw Error("Simulated history read failure");
        return mode === "retained" ? [first.messageId] : [];
    }, logger);
    keys.queryStarted(true);
    const before = sends;
    let result;
    try {
        result = await keys.once("batch", submit);
    } catch (error) {
        if (mode !== "unavailable" || sends !== before) throw error;
    }
    console.log(mode, { extraSends: sends - before, sameId: result?.messageId === first.messageId });
}
