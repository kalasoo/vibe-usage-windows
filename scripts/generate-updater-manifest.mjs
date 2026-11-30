#!/usr/bin/env node
// Generate updater manifests from the final NSIS installer.
// Counterpart of the macOS generate-appcast.sh (Sparkle appcast).
//
// --version keeps the single-manifest format for artifact-only external tests.
// Public builds use --release-version, --preview-version or --fallback-version.

import { createHash } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const fallback = process.argv[3] === "--fallback-version";
const preview = process.argv[3] === "--preview-version";
const stable = process.argv[3] === "--release-version";
const explicitVersion = stable || fallback || preview || process.argv[3] === "--version";
const version = explicitVersion ? process.argv[4] : JSON.parse(fs.readFileSync(path.join(root, "package.json"), "utf8")).version;
if (!/^\d+\.\d+\.\d+$/.test(version)) throw Error("Expected installer version X.Y.Z");

const installer = process.argv[2];
if (!installer || !fs.existsSync(installer)) {
  console.error("usage: node scripts/generate-updater-manifest.mjs <installer.exe> [notes]");
  process.exit(1);
}
const notes = process.argv[explicitVersion ? 5 : 3] ?? `Vibe Usage for Windows ${preview ? "" : "v"}${version}`;

const sha256 = createHash("sha256").update(fs.readFileSync(installer)).digest("hex");
const repo = process.env.GITHUB_REPOSITORY ?? "vibe-cafe/vibe-usage-windows";
const manifest = {
  version,
  notes,
  pub_date: new Date().toISOString(),
  url: `https://github.com/${repo}/releases/download/${fallback ? "fallback-" : preview ? "preview-" : "v"}${version}/${path.basename(installer)}`,
  sha256,
};

const out = path.join(path.dirname(installer), preview ? "preview.json" : "latest.json");
fs.writeFileSync(out, JSON.stringify(manifest, null, 2));
if (stable || fallback) fs.copyFileSync(out, path.join(path.dirname(installer), "preview.json"));
console.log(`[manifest] wrote ${out}`);
console.log(JSON.stringify(manifest, null, 2));
