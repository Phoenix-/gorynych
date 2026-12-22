// Test the extracted distribution without a global runtime, real harnesses or accounts.
import { execFileSync, spawn } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { once } from "node:events";
import assert from "node:assert/strict";

const install = resolve(process.argv[2]);
const cwd = mkdtempSync(join(tmpdir(), "gorynych smoke "));
try {
  const env = { SystemRoot: process.env.SystemRoot, PATH: "", USERPROFILE: cwd, TEMP: cwd, TMP: cwd };
  const output = execFileSync(join(install, "Gorynych.Service.exe"), ["doctor", "--json"],
    { cwd, env, encoding: "utf8", timeout: 60000 });
  const { checks } = JSON.parse(output);
  const checked = name => {
    const check = checks.find(c => c.name === name);
    assert.equal(check?.status, "ok", JSON.stringify(check));
    assert.ok(check.path.startsWith(join(install, "adapters") + "\\"));
    console.log(name, check.version);
    return check.path;
  };
  const node = checked("node");
  const root = dirname(node);
  const notices = readFileSync(join(root, "THIRD-PARTY-NOTICES.md"), "utf8");
  for (const file of ["@anthropic-ai/claude-agent-sdk/LICENSE.md", "@openai/codex/NOTICE",
      "@openai/codex/LICENSE", "standardwebhooks/LICENSE"]) assert.ok(notices.includes("node_modules/" + file));
  for (const [, path] of notices.matchAll(/\]\((LICENSE|node_modules\/[^)]+)\)/g))
    assert.ok(statSync(join(root, decodeURI(path))).size > 0, path);
  // Node as the CLI runs these scripts when invoked with "auth status" or "app-server".
  writeFileSync(join(cwd, "auth"), 'console.log(JSON.stringify({ loggedIn: false }));');
  writeFileSync(join(cwd, "app-server"), `
    require("node:readline").createInterface({input: process.stdin}).on("line", line => {
      const {id} = JSON.parse(line);
      if (id != null) console.log(JSON.stringify({id, result: {userAgent:"test", data:[], nextCursor:null}}));
    });
  `);
  for (const bin of ["claude-agent-acp", "codex-acp"]) {
    const child = spawn(node, [checked(bin)], { cwd, timeout: 15000, stdio: ["pipe", "pipe", "inherit"],
      env: { ...env, CODEX_PATH: node, CLAUDE_CODE_EXECUTABLE: node } });
    const closed = once(child, "close");
    try {
      const lines = createInterface({ input: child.stdout });
      child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize",
        params: { protocolVersion: 1, clientCapabilities: {} } }) + "\n");
      let response;
      for await (const line of lines) {
        const message = JSON.parse(line);
        if (message.id === 1) { response = message; break; }
      }
      assert.equal(response?.result?.protocolVersion, 1, JSON.stringify(response));
    } finally {
      child.stdin.end();
      await closed;
    }
  }
} finally {
  rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
}
