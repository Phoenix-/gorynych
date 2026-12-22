import { copyFileSync, existsSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { join } from "node:path";

// Two npm archives omit the license files from their source repositories.
const supplements = [
  ["@openai/codex", "0.179.0", "codex", "https://github.com/openai/codex/tree/rust-v0.179.0", ["LICENSE", "NOTICE"]],
  ["standardwebhooks", "1.3.0", "standardwebhooks",
    "https://github.com/standard-webhooks/standard-webhooks/tree/daee8284cfe9d4e435ec16e3e68a8f30084d6aaf/libraries", ["LICENSE"]],
];

export function writeNotices(root, nodeVersion, packages) {
  const lines = [
    "# Third-party notices for the Gorynych adapter bundle", "",
    "Each component retains its own terms. Gorynych's MIT license covers Gorynych's own code.", "",
    "Node.js " + nodeVersion + " includes its [license and notices](LICENSE).", "",
    "The [Claude Agent SDK](node_modules/@anthropic-ai/claude-agent-sdk/LICENSE.md) is subject to " +
      "[Anthropic's terms](https://code.claude.com/docs/en/legal-and-compliance). " +
      "This distribution uses the user's separately installed Claude Code and Codex executables.", "",
    "## Supplemental files from the original repositories", "",
  ];
  for (const [name, version, prefix, source, files] of supplements) {
    const dir = "node_modules/" + name;
    if (packages[dir]?.version !== version) throw Error("Review supplemental licenses for " + name);
    for (const file of files) {
      const target = join(root, dir, file);
      if (existsSync(target)) throw Error("Unexpected existing license: " + target);
      copyFileSync(join(import.meta.dirname, prefix + "." + file), target);
    }
    lines.push("- [" + name + " " + version + "](" + source + ")");
  }
  lines.push("", "## Installed npm packages", "");
  for (const [dir, pkg] of Object.entries(packages)) {
    if (!dir || !existsSync(join(root, dir))) continue;
    const names = readdirSync(join(root, dir)).filter(file =>
      /^(licen[sc]e|copying|notice)([.-]|$)/i.test(file) && statSync(join(root, dir, file)).isFile());
    if (!names.some(n => !/^notice/i.test(n))) throw Error("Missing license for " + dir);
    const links = names.map(name => {
      const file = dir + "/" + name;
      if (!readFileSync(join(root, file), "utf8").trim()) throw Error("Empty " + file);
      return "[" + name + "](" + encodeURI(file) + ")";
    });
    const label = dir === "node_modules/@anthropic-ai/claude-agent-sdk" ? "Anthropic terms" : pkg.license;
    lines.push("- " + dir.split("node_modules/").at(-1) + " " + pkg.version + " (" + label + ") " + links.join(", "));
  }
  writeFileSync(join(root, "THIRD-PARTY-NOTICES.md"), lines.join("\n") + "\n");
}
