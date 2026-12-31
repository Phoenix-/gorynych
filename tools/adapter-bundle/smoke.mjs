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
    return check;
  };
  const node = checked("node").path;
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
  const steerId = "gorynych/steeringMessageId";
  for (const bin of ["claude-agent-acp", "codex-acp"]) {
    const { path, version } = checked(bin);
    await initialize(path, { protocolVersion: 1, clientCapabilities: {} });
    const v2 = await initialize(path, {
      protocolVersion: 2, info: { name: "gorynych-smoke", version: "1" },
      capabilities: { _meta: { [steerId]: true } },
    });
    assert.ok(v2.capabilities?.session, bin + " lacks ACP v2 sessions");
    assert.equal(v2._meta?.steering?.supported, true, bin + " lacks steering");
    // Only the current Claude release still lacks confirmed native input IDs.
    // Keep that gap visible and require the negotiated extension on the next pin.
    if (bin === "claude-agent-acp" && version === "0.119.2-gorynych.2" &&
        v2._meta?.[steerId] === undefined && !process.argv.includes("--require-native-steer")) {
      console.warn(bin, version, "has no native Steer IDs. Native sessions cannot steer this adapter.");
    } else {
      assert.equal(v2._meta?.[steerId], true, bin + " lacks " + steerId);
      console.log(bin, "confirmed ACP v2 Steer IDs");
    }
  }

  async function initialize(path, params) {
    const child = spawn(node, [path], { cwd, timeout: 15000, stdio: ["pipe", "pipe", "inherit"],
      env: { ...env, CODEX_PATH: node, CLAUDE_CODE_EXECUTABLE: node } });
    const closed = once(child, "close");
    try {
      const lines = createInterface({ input: child.stdout });
      child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params }) + "\n");
      let response;
      for await (const line of lines) {
        const message = JSON.parse(line);
        if (message.id === 1) { response = message; break; }
      }
      assert.equal(response?.result?.protocolVersion, params.protocolVersion, JSON.stringify(response));
      return response.result;
    } finally {
      child.stdin.end();
      await closed;
    }
  }
} finally {
  rmSync(cwd, { recursive: true, force: true, maxRetries: 3 });
}
