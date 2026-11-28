#!/usr/bin/env node
// Builds the native app's installer (#93) from a published app folder:
// writes the install manifest and the payload list, then runs makensis on
// vibe-usage.nsi. See native/README.md「安装包」.
//
//   node native/installer/build.mjs --app <published folder> --out <setup.exe>
//        [--kind release|external-test] [--version X.Y.Z] [--makensis <path>]
//        [--define NAME=VALUE ...]   (test builds: MIN_BUILD, TEST_EXIT_AFTER_*)
//        [--allow-partial]           (local syntax checks with a dummy folder)
//
// The version defaults to <Version> in native/src/VibeUsage.App/VibeUsage.App.csproj.

import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, "..", "..");

const PRODUCTS = { release: "Vibe Usage", "external-test": "Vibe Usage Test" };
// The backend looks for these at the install root (Tauri layout).
const REQUIRED = ["vibe-usage-app.exe", "vibe_ffi.dll", "cli-bootstrap.mjs", "node\\node.exe"];
// Written by the installer itself, or its staging folder.
const RESERVED = ["install-manifest.txt", "uninstall.exe", ".install-staging"];

function fail(message) {
  console.error(`[installer] ${message}`);
  process.exit(1);
}

function parseArgs(argv) {
  const opts = { kind: "release", defines: [], allowPartial: false };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const value = () => {
      if (i + 1 >= argv.length) fail(`${arg} needs a value`);
      return argv[++i];
    };
    if (arg === "--app") opts.app = value();
    else if (arg === "--out") opts.out = value();
    else if (arg === "--kind") opts.kind = value();
    else if (arg === "--version") opts.version = value();
    else if (arg === "--makensis") opts.makensis = value();
    else if (arg === "--define") opts.defines.push(value());
    else if (arg === "--allow-partial") opts.allowPartial = true;
    else fail(`unknown argument ${arg}`);
  }
  if (!opts.app || !opts.out) fail("usage: build.mjs --app <folder> --out <setup.exe> [--kind release|external-test]");
  if (!PRODUCTS[opts.kind]) fail(`--kind is release or external-test, not ${opts.kind}`);
  return opts;
}

function appVersion() {
  const csproj = fs.readFileSync(path.join(root, "native", "src", "VibeUsage.App", "VibeUsage.App.csproj"), "utf8");
  const match = csproj.match(/<Version>([^<]+)<\/Version>/);
  if (!match) fail("no <Version> in VibeUsage.App.csproj");
  return match[1].trim();
}

// Relative paths with backslashes, sorted. The installer reads the manifest
// as ANSI text and refuses entries with ':' or '..' (see VU_CleanLine), so
// every name has to be plain ASCII without them.
function listFiles(dir) {
  const out = [];
  const walk = (sub) => {
    for (const entry of fs.readdirSync(path.join(dir, ...sub.split("\\")), { withFileTypes: true })) {
      const rel = sub ? `${sub}\\${entry.name}` : entry.name;
      if (entry.isDirectory()) walk(rel);
      else if (entry.isFile()) out.push(rel);
      else fail(`not a file or folder: ${rel}`);
    }
  };
  walk("");
  out.sort((a, b) => a.toLowerCase().localeCompare(b.toLowerCase()));
  for (const rel of out) {
    if (!/^[\x20-\x7e]+$/.test(rel) || /["$:]|\.\./.test(rel) || rel.startsWith("#")) {
      fail(`file name the installer can't list: ${rel}`);
    }
    const top = rel.split("\\")[0].toLowerCase();
    if (RESERVED.includes(top)) fail(`the app folder must not contain ${rel}`);
  }
  return out;
}

function findMakensis(explicit) {
  if (explicit) return explicit;
  const candidates = process.platform === "win32"
    ? ["C:\\Program Files (x86)\\NSIS\\makensis.exe", "C:\\Program Files\\NSIS\\makensis.exe"]
    : [];
  for (const c of candidates) if (fs.existsSync(c)) return c;
  return "makensis";
}

const opts = parseArgs(process.argv.slice(2));
const version = opts.version ?? appVersion();
if (!/^\d+\.\d+\.\d+$/.test(version)) fail(`version must be X.Y.Z (it becomes X.Y.Z.0 in the file version): ${version}`);
const product = PRODUCTS[opts.kind];
const appDir = path.resolve(opts.app);
const outFile = path.resolve(opts.out);
if (!fs.statSync(appDir, { throwIfNoEntry: false })?.isDirectory()) fail(`no app folder at ${appDir}`);

const files = listFiles(appDir);
const missing = REQUIRED.filter((r) => !files.some((f) => f.toLowerCase() === r.toLowerCase()));
if (missing.length && !opts.allowPartial) fail(`the app folder is missing ${missing.join(", ")}`);

const genDir = path.join(path.dirname(outFile), `.installer-gen-${path.basename(outFile, ".exe")}`);
fs.rmSync(genDir, { recursive: true, force: true });
fs.mkdirSync(genDir, { recursive: true });

const manifest = path.join(genDir, "install-manifest.txt");
fs.writeFileSync(
  manifest,
  [`# Vibe Usage install manifest v1 (${product} ${version}): files installed, relative to the installation folder`, ...files]
    .map((line) => `${line}\r\n`).join(""),
  "ascii",
);

// One SetOutPath per folder, then its files, into the staging folder.
const nsisPath = (p) => p.replaceAll("$", "$$$$");
const lines = ["; generated by build.mjs", 'SetOutPath "$VuStage"', `File "/oname=install-manifest.txt" "${nsisPath(manifest)}"`];
let current = "";
for (const rel of files) {
  const dir = rel.includes("\\") ? rel.slice(0, rel.lastIndexOf("\\")) : "";
  if (dir !== current) {
    lines.push(`SetOutPath "$VuStage${dir ? `\\${dir}` : ""}"`);
    current = dir;
  }
  lines.push(`File "${nsisPath(path.join(appDir, ...rel.split("\\")))}"`);
}
const payload = path.join(genDir, "payload.nsh");
fs.writeFileSync(payload, `${lines.join("\r\n")}\r\n`, "utf8");

const totalBytes = files.reduce((sum, rel) => sum + fs.statSync(path.join(appDir, ...rel.split("\\"))).size, 0);
const estimatedKb = Math.ceil(totalBytes / 1024);

fs.mkdirSync(path.dirname(outFile), { recursive: true });
const defines = {
  VERSION: version,
  PRODUCT: product,
  KIND: opts.kind,
  PAYLOAD: payload,
  OUTFILE: outFile,
  ESTIMATED_KB: String(estimatedKb),
  ICON: path.join(root, "native", "src", "VibeUsage.App", "Assets", "AppIcon.ico"),
};
for (const d of opts.defines) {
  const eq = d.indexOf("=");
  if (eq <= 0) fail(`--define NAME=VALUE, not ${d}`);
  defines[d.slice(0, eq)] = d.slice(eq + 1);
}
const makensis = findMakensis(opts.makensis);
const args = ["-V2", "-WX", "-INPUTCHARSET", "UTF8", ...Object.entries(defines).map(([k, v]) => `-D${k}=${v}`), path.join(here, "vibe-usage.nsi")];
console.log(`[installer] ${product} ${version}: ${files.length} files, ${(totalBytes / 1048576).toFixed(1)} MB unpacked`);
const result = spawnSync(makensis, args, { stdio: "inherit" });
if (result.error) fail(`could not run ${makensis}: ${result.error.message}`);
if (result.status !== 0) fail(`makensis exited with ${result.status}`);
fs.rmSync(genDir, { recursive: true, force: true });

const size = fs.statSync(outFile).size;
const sha256 = createHash("sha256").update(fs.readFileSync(outFile)).digest("hex");
console.log(`[installer] ${outFile}`);
console.log(`[installer] ${(size / 1048576).toFixed(1)} MB (${size} bytes), sha256 ${sha256}`);
