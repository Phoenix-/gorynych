// Isolated #207 experiment on the Codex ACP 2.17.0 fork (28a88dd).
// Build in memory. Never change the checkout or install this test adapter.
import { readFile, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { join, resolve } from "node:path";

const [checkout, output] = process.argv.slice(2);
if (!checkout || !output?.endsWith(".mjs")) throw Error("Expected CHECKOUT OUTPUT.mjs");
const root = resolve(checkout);
const { build } = createRequire(join(root, "package.json"))("esbuild");
const server = join(root, "src", "CodexAcpServer.ts");
const source = await readFile(server, "utf8");
const original = "return this.insertPromptV2(request, randomUUID(), signal);";
if (source.split(original).length !== 2) throw Error("Expected one unkeyed prompt branch");
const contents = source.replace(original, `
    const proposed = params._meta?.["gorynych/messageId"];
    if (typeof proposed !== "string" ||
        !/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i.test(proposed))
        throw Error("Expected a service-issued UUID in the isolated prompt probe");
    return this.insertPromptV2(request, proposed, signal);`);
const result = await build({
    absWorkingDir: root, entryPoints: ["src/index.ts"], bundle: true, write: false,
    platform: "node", format: "esm", external: ["@openai/codex"],
    banner: { js: `import { createRequire as __createRequire } from 'module';
const require = __createRequire(import.meta.url);
if (process.env.GORYNYCH_TEST_PROMPT_ID !== "1") throw Error("Test-only adapter");` },
    plugins: [{
        name: "test-prompt-id",
        setup(build) {
            build.onLoad({filter: /CodexAcpServer\.ts$/}, args =>
                args.path === server ? {contents, loader: "ts"} : undefined);
        }
    }]
});
if (!result.outputFiles[0].text.includes("Expected a service-issued UUID"))
    throw Error("Prompt branch was not replaced");
await writeFile(output, result.outputFiles[0].contents, {flag: "wx"});
