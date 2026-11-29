import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import test from "node:test";

const tauri = JSON.parse(readFileSync("package.json")).version;
const native = /<Version>([^<]+)<\/Version>/.exec(readFileSync("native/src/VibeUsage.App/VibeUsage.App.csproj", "utf8"))[1];
function plan(event, ref, shell = "", kind = "", version = "") {
  const args = ["scripts/windows-release-plan.mjs", event, ref, shell, kind, version, "42"];
  return JSON.parse(execFileSync(process.execPath, args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }));
}

test("a tag builds one selected shell and must match its checked-in version", () => {
  assert.deepEqual(plan("push", "v" + tauri).map(b => [b.shell, b.kind]), [["tauri", "release"]]);
  assert.deepEqual(plan("push", "v" + native, "native").map(b => [b.shell, b.kind]), [["native", "release"]]);
  assert.throws(() => plan("push", "v" + native));
  assert.throws(() => plan("push", "v" + tauri, "native"));
  assert.throws(() => plan("push", "v0.7.11", "typo"));
});

test("manual tag runs stay candidates, with increasing versions across the round trip", () => {
  assert.equal(plan("workflow_dispatch", "v0.7.11", "native", "release-candidate", "1.0.0")[0].kind, "release-candidate");
  const matrix = plan("workflow_dispatch", "branch", "", "rehearsal", "0.8.9");
  assert.deepEqual(matrix.map(b => [b.shell, b.version]), [["native", "0.8.9"], ["tauri", "0.8.10"], ["native", "0.8.11"]]);
  assert.equal(new Set(matrix.map(b => b.artifact)).size, 3);
  assert.throws(() => plan("workflow_dispatch", "branch", "", "fallback", native));
  assert.throws(() => plan("workflow_dispatch", "branch", "", "native-candidate", "0.8.1-pre"));
  assert.throws(() => plan("workflow_dispatch", "v0.8.0", "native", "release"));
  assert.throws(() => plan("workflow_dispatch", "branch", "native", "external-test"));
});

test("native manifest names the native tag and hashes the final bytes", () => {
  const dir = mkdtempSync(path.join(tmpdir(), "vu-release-"));
  try {
    const file = path.join(dir, "VibeUsage-1.2.3-Windows-Setup.exe");
    writeFileSync(file, "synthetic installer");
    execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", file, "--version", "1.2.3"]);
    const manifest = JSON.parse(readFileSync(path.join(dir, "latest.json")));
    assert.equal(manifest.version, "1.2.3");
    assert.ok(manifest.url.endsWith("/v1.2.3/" + path.basename(file)));
    assert.equal(manifest.sha256, createHash("sha256").update("synthetic installer").digest("hex"));
    execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", file, "--fallback-version", "1.2.3"]);
    const emergency = JSON.parse(readFileSync(path.join(dir, "latest.json")));
    assert.equal(emergency.version, manifest.version);
    assert.equal(emergency.sha256, manifest.sha256);
    assert.ok(emergency.url.endsWith("/fallback-1.2.3/" + path.basename(file)));
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
