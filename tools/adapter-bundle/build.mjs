// Run after npm ci --omit=optional --ignore-scripts --no-bin-links.
import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { cpSync, mkdirSync, readFileSync, mkdtempSync, rmSync, readdirSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { writeNotices } from "./notices.mjs";

const destination = resolve(process.argv[2]);
const localZip = process.argv[3] && resolve(process.argv[3]);
process.chdir(import.meta.dirname);
const version = "26.12.1";
const archive = "node-v" + version + "-win-x64";
const sha256 = "b3efd5c70cba3308ed46e7e699a9b8aac075bbc6b027fcb39c84c31acc25e2b4";
const lock = readFileSync("package-lock.json", "utf8").replaceAll("\r", "");
const revision = createHash("sha256").update(version + "\n" + lock).digest("hex").slice(0, 16);
const pins = readFileSync("../../src/Gorynych.Acp/Hosting/CheckedVersions.cs", "utf8");
function checkPin(name, value) {
  if (!pins.includes(name + ' = "' + value + '"')) throw Error("Set " + name + " to " + value);
}
checkPin("AdapterBundle", revision);
checkPin("BundledNode", version);
const root = join(destination, "adapters", revision);
mkdirSync(join(destination, "adapters"), { recursive: true });
mkdirSync(root);
const temp = mkdtempSync(join(tmpdir(), "gorynych-node-"));
try {
  const zip = localZip ?? join(temp, "node.zip");
  if (!localZip) execFileSync("curl.exe", ["-fsSL", "--retry", "3", "-o", zip,
    "https://nodejs.org/dist/v" + version + "/" + archive + ".zip"]);
  if (createHash("sha256").update(readFileSync(zip)).digest("hex") !== sha256)
    throw Error("Node.js archive checksum mismatch");
  execFileSync("tar.exe", ["-xf", zip, "-C", root, "--strip-components", "1",
    archive + "/node.exe", archive + "/LICENSE"]);
} finally {
  rmSync(temp, { recursive: true });
}

// Keep runtime sources and notices. No npm shims, platform CLIs or type declarations.
for (const scope of ["@openai", "@anthropic-ai"]) {
  for (const name of readdirSync(join("node_modules", scope))) {
    if (/^(codex|claude-agent-sdk)-(win32|darwin|linux)-/.test(name))
      throw Error("Unexpected native CLI package " + name + ". Run npm ci --omit=optional.");
  }
}
cpSync("node_modules", join(root, "node_modules"), {
  recursive: true,
  filter: path => !/(?:\.map|\.[cm]?ts|\.package-lock\.json)$/i.test(path),
});
const { packages } = JSON.parse(lock);
for (const [bin, pin] of [["claude-agent-acp", "BundledClaudeAcp"], ["codex-acp", "BundledCodexAcp"]]) {
  checkPin(pin, packages["node_modules/@agentclientprotocol/" + bin].version);
}
writeNotices(root, version, packages);
