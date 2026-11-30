import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { execFileSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import test from "node:test";
import timers from "node:timers/promises";
import { readPublicBytes } from "./publish-windows-release.mjs";
import { checkVersionHistory, releaseTag } from "./windows-release-plan.mjs";
import { captureBaseline, readBundle, sha256, stageRelease, verifyAndRoute } from "./windows-release-pages.mjs";

const tauri = JSON.parse(readFileSync("package.json")).version;
const native = /<Version>([^<]+)<\/Version>/.exec(readFileSync("native/src/VibeUsage.App/VibeUsage.App.csproj", "utf8"))[1];
function plan(event, ref, shell = "", kind = "", version = "", cwd = ".") {
  const args = [path.resolve("scripts/windows-release-plan.mjs"), event, ref, shell, kind, version, "42"];
  return JSON.parse(execFileSync(process.execPath, args, { cwd, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] }));
}

test("a tag builds one selected shell and must match its checked-in version", () => {
  assert.deepEqual(plan("push", "v" + tauri).map(b => [b.shell, b.kind]), [["tauri", "release"]]);
  assert.throws(() => plan("push", "v" + native));
  assert.throws(() => plan("push", "v" + tauri, "native"));
  assert.throws(() => plan("push", "v0.7.11", "typo"));
});

// The same protocol as the tagged job, with synthetic Windows version
// resources, byte-preserving attachments, and an independent Latest pointer.
class Pages {
  pages = [];
  latestId;
  reads = [];
  tags() { return this.pages.map(page => page.tag_name); }
  latest() { return this.get(this.latestId); }
  get(id) { return this.pages.find(page => page.id === id); }
  find(tag) { return this.pages.find(page => page.tag_name === tag); }
  draft(tag, prerelease) {
    const page = { id: this.pages.length + 1, tag_name: tag, draft: true, prerelease, assets: [] };
    this.pages.push(page);
    return page;
  }
  publish(tag) {
    const page = this.find(tag);
    page.draft = false;
    if (!page.prerelease) this.latestId = page.id;
  }
  upload(id, name, bytes, state = "uploaded") {
    const page = this.get(id);
    assert.ok(!page.assets.some(item => item.name === name), "upload cannot overwrite an existing asset");
    page.assets.push({ page, name, bytes: Buffer.from(bytes), state });
  }
  remove(item) { item.page.assets.splice(item.page.assets.indexOf(item), 1); }
  digest(item) { return sha256(item.bytes); }
  publicBytes(tag, name) {
    this.reads.push([tag, name]);
    const page = tag ? this.find(tag) : this.latest();
    const item = page?.assets.find(item => item.name === name);
    if (item?.state !== "uploaded" || page.draft) throw Error("HTTP 404");
    return item.bytes;
  }
}

function fixture(t, tag, product = "Vibe Usage") {
  const dir = mkdtempSync(path.join(tmpdir(), "vu-bundle-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const repo = "example/windows";
  const { version, preview, fallback } = releaseTag(tag);
  const name = `VibeUsage-${version}-Windows${fallback ? "-Fallback-42" : ""}-Setup.exe`;
  const bytes = Buffer.from("synthetic installer: " + product + " " + version);
  writeFileSync(path.join(dir, name), bytes);
  writeFileSync(path.join(dir, "installer-info.json"), JSON.stringify({ name, product, version, sha256: sha256(bytes) }));
  const flag = preview ? "--preview-version" : fallback ? "--fallback-version" : "--release-version";
  execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", path.join(dir, name), flag, version], {
    env: { GITHUB_REPOSITORY: repo },
  });
  return readBundle(dir, repo, tag);
}
async function publish(store, b) {
  const baseline = b.preview ? await captureBaseline(store) : undefined;
  if (stageRelease(store, b, baseline)) store.publish(b.tag);
  await verifyAndRoute(store, b, baseline);
  return baseline;
}
function withdrawExe(store, b) {
  store.remove(store.find(b.tag).assets.find(item => item.name === b.name));
  assert.throws(() => store.publicBytes(b.tag, b.name), /404/);
}

test("stable -> preview -> stable routes only the opted-in feed, including public package readback", async t => {
  const store = new Pages();
  const stable = fixture(t, "v0.8.0"), preview = fixture(t, "preview-0.8.2"), next = fixture(t, "v0.8.4");
  await publish(store, stable);
  const saved = await publish(store, preview);
  assert.equal(store.latest().tag_name, stable.tag);
  assert.equal(store.find(preview.tag).prerelease, true);
  assert.deepEqual(store.publicBytes(null, "latest.json"), saved.stable);
  assert.deepEqual(store.publicBytes(null, "preview.json"), preview.manifest);
  assert.equal(JSON.parse(preview.manifest).url, `https://github.com/example/windows/releases/download/${preview.tag}/${preview.name}`);
  await publish(store, next);
  assert.equal(store.latest().tag_name, next.tag);
  for (const name of ["latest.json", "preview.json"]) assert.deepEqual(store.publicBytes(null, name), next.manifest);
  for (const b of [stable, preview, next]) assert.ok(store.reads.some(([tag, name]) => tag === b.tag && name === b.name));
});

test("withdraw one preview, a native stable or the channel; retained fallback and preview tags reserve their numbers", async t => {
  const store = new Pages();
  const legacy = fixture(t, "v0.7.11"), native = fixture(t, "v0.8.0");
  const first = fixture(t, "preview-0.8.1"), broken = fixture(t, "preview-0.8.2");
  await publish(store, legacy);
  store.remove(store.latest().assets.find(item => item.name === "preview.json")); // historical 0.7.11
  await assert.rejects(() => captureBaseline(store), /first native/);
  await publish(store, native);
  await publish(store, first);
  const saved = await publish(store, broken);
  store.remove(store.latest().assets.find(item => item.name === "preview.json"));
  store.upload(saved.id, "preview.json", saved.preview);
  withdrawExe(store, broken);
  assert.deepEqual(store.publicBytes(null, "preview.json"), first.manifest);
  assert.deepEqual(store.publicBytes(null, "latest.json"), native.manifest);
  assert.throws(() => stageRelease(store, broken, saved), /Missing or conflicting/);
  assert.throws(() => checkVersionHistory("v0.8.2", store.tags()), /retained tag/);
  assert.throws(() => checkVersionHistory("fallback-0.8.1", store.tags()), /retained tag/);
  const previous = store.find(legacy.tag);
  store.upload(previous.id, "preview.json", store.publicBytes(legacy.tag, "latest.json"));
  store.latestId = previous.id;
  withdrawExe(store, native);
  for (const name of ["latest.json", "preview.json"]) assert.deepEqual(store.publicBytes(null, name), legacy.manifest);
  const fallback = fixture(t, "fallback-0.8.3");
  await publish(store, fallback);
  assert.deepEqual(store.publicBytes(null, "preview.json"), fallback.manifest);
  assert.throws(() => checkVersionHistory("v0.8.3", store.tags()), /retained tag/);
  const recovered = fixture(t, "v0.8.4"), lastPreview = fixture(t, "preview-0.8.5");
  await publish(store, recovered);
  await publish(store, lastPreview);
  // Pause the whole channel before the client fix is available.
  const safe = store.publicBytes(null, "latest.json");
  store.remove(store.latest().assets.find(item => item.name === "preview.json"));
  store.upload(store.latest().id, "preview.json", safe);
  withdrawExe(store, lastPreview);
  assert.deepEqual(store.publicBytes(null, "preview.json"), recovered.manifest);
  const fixed = fixture(t, "v0.8.6");
  await publish(store, fixed);
  for (const name of ["latest.json", "preview.json"]) assert.deepEqual(store.publicBytes(null, name), fixed.manifest);
});

test("drafts can replace unfinished uploads but reject conflicting completed assets", t => {
  assert.throws(() => fixture(t, "preview-0.8.2", "Vibe Usage Test"), /identity/);
  const store = new Pages(), b = fixture(t, "v0.8.0");
  const page = store.draft(b.tag, false);
  store.upload(page.id, b.name, Buffer.from("different bytes for same version"));
  assert.throws(() => stageRelease(store, b), /conflicting/);
  assert.equal(page.draft, true);
  page.assets[0].state = "open";
  assert.equal(stageRelease(store, b), true);
  assert.equal(page.assets.length, 3);
  assert.deepEqual(page.assets.find(item => item.name === b.name).bytes, b.files.get(b.name));
  store.publish(b.tag);
  assert.equal(stageRelease(store, b), false);
});

test("failed replacement restores the prior preview; a killed or completed run resumes from saved inputs", async t => {
  const store = new Pages(), stable = fixture(t, "v0.8.0"), previous = fixture(t, "preview-0.8.1");
  const b = fixture(t, "preview-0.8.2");
  await publish(store, stable);
  await publish(store, previous);
  const saved = await captureBaseline(store);
  stageRelease(store, b, saved);
  store.publish(b.tag);
  const upload = store.upload.bind(store);
  store.upload = (id, name, bytes) => {
    if (bytes.equals(b.manifest)) {
      upload(id, name, Buffer.alloc(0), "open");
      throw Error("upload interrupted");
    }
    upload(id, name, bytes);
  };
  await assert.rejects(() => verifyAndRoute(store, b, saved), /upload interrupted/);
  assert.deepEqual(store.publicBytes(null, "preview.json"), previous.manifest);
  store.upload = upload;
  for (const state of [undefined, "open"]) {
    store.remove(store.latest().assets.find(item => item.name === "preview.json"));
    if (state) store.upload(saved.id, "preview.json", Buffer.alloc(0), state);
    assert.equal(stageRelease(store, b, saved), false);
    await verifyAndRoute(store, b, saved);
    assert.deepEqual(store.publicBytes(null, "preview.json"), b.manifest);
  }
  store.upload = () => assert.fail("completed rerun must not upload");
  await verifyAndRoute(store, b, saved);
  assert.deepEqual(store.publicBytes(null, "latest.json"), stable.manifest);
});

test("a changed baseline or bad public installer stops the preview replacement", async t => {
  const store = new Pages(), stable = fixture(t, "v0.8.0"), b = fixture(t, "preview-0.8.2");
  await publish(store, stable);
  const saved = await captureBaseline(store);
  stageRelease(store, b, saved);
  store.publish(b.tag);
  const exe = store.find(b.tag).assets.find(item => item.name === b.name);
  exe.bytes = Buffer.from("bad download");
  await assert.rejects(() => verifyAndRoute(store, b, saved), /Public installer SHA-256 mismatch/);
  assert.deepEqual(store.publicBytes(null, "preview.json"), saved.preview);
  exe.bytes = b.files.get(b.name);
  for (const name of ["latest.json", "preview.json"]) {
    const asset = store.latest().assets.find(item => item.name === name);
    const previous = asset.bytes;
    asset.bytes = Buffer.from("changed during preparation");
    await assert.rejects(() => verifyAndRoute(store, b, saved), /Changed or missing/);
    assert.equal(asset.bytes.toString(), "changed during preparation");
    asset.bytes = previous;
  }
  const moved = store.draft("v0.7.11", false);
  store.publish(moved.tag_name);
  await assert.rejects(() => verifyAndRoute(store, b, saved), /Latest release changed/);
  assert.equal(moved.assets.length, 0);
  assert.deepEqual(store.publicBytes(stable.tag, "preview.json"), saved.preview);
});

test("a Latest move during upload restores only the saved stable page", async t => {
  const store = new Pages(), stable = fixture(t, "v0.8.0"), b = fixture(t, "preview-0.8.2");
  await publish(store, stable);
  const saved = await captureBaseline(store);
  stageRelease(store, b, saved);
  store.publish(b.tag);
  const upload = store.upload.bind(store);
  store.upload = (id, name, bytes) => {
    upload(id, name, bytes);
    if (bytes.equals(b.manifest)) {
      store.draft("v0.8.4", false);
      store.publish("v0.8.4");
    }
  };
  await assert.rejects(() => verifyAndRoute(store, b, saved), /Latest release changed/);
  assert.equal(store.latest().tag_name, "v0.8.4");
  assert.equal(store.latest().assets.length, 0);
  assert.deepEqual(store.publicBytes(stable.tag, "preview.json"), saved.preview);
});

test("each release type must exceed retained tags even when the release page is gone", () => {
  for (const retained of ["v0.8.10", "preview-0.8.10", "fallback-0.8.10"]) {
    for (const prefix of ["v", "preview-", "fallback-"]) {
      assert.throws(() => checkVersionHistory(prefix + "0.8.9", [retained]), /retained tag/);
      if (prefix + "0.8.10" !== retained) {
        assert.throws(() => checkVersionHistory(prefix + "0.8.10", [retained]), /retained tag/);
      }
      checkVersionHistory(prefix + "0.8.11", [retained]);
    }
  }
});

test("native tags must agree with both the source version and the release type", t => {
  const dir = mkdtempSync(path.join(tmpdir(), "vu-source-"));
  t.after(() => rmSync(dir, { recursive: true, force: true }));
  const project = "native/src/VibeUsage.App/VibeUsage.App.csproj";
  mkdirSync(path.join(dir, path.dirname(project)), { recursive: true });
  writeFileSync(path.join(dir, "package.json"), JSON.stringify({version: tauri}));
  for (const [type, tag, kind] of [["stable", "v1.2.3", "release"], ["preview", "preview-1.2.3", "preview"]]) {
    writeFileSync(path.join(dir, project), `<Version>1.2.3</Version><WindowsReleaseType>${type}</WindowsReleaseType>`);
    const route = ref => plan("push", ref, "native", "", "", dir);
    assert.equal(route(tag)[0].kind, kind);
    for (const wrong of [type === "stable" ? "preview-1.2.3" : "v1.2.3", tag + "-beta.1", "fallback-1.2.3", "v1.2.4"]) {
      assert.throws(() => route(wrong));
    }
    assert.throws(() => plan("push", "preview-1.2.3", "", "", "", dir));
  }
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

test("public readback waits for missing and stale CDN responses", async t => {
  const expected = Buffer.from("current preview manifest");
  let elapsed = 0;
  t.mock.method(timers, "setTimeout", async delay => { elapsed += delay; });
  t.mock.method(globalThis, "fetch", async () => {
    if (elapsed < 15_000) return new Response(null, { status: 404 });
    return new Response(elapsed < 55_000 ? "stale preview manifest" : expected);
  });
  const url = "https://github.com/example/windows/releases/latest/download/preview.json";
  assert.deepEqual(await readPublicBytes(url, expected), expected);
  assert.ok(elapsed <= 60_000);
});

test("native manifest names the native tag and hashes the final bytes", () => {
  const dir = mkdtempSync(path.join(tmpdir(), "vu-release-"));
  const options = { env: { GITHUB_REPOSITORY: "example/windows" } };
  try {
    const file = path.join(dir, "VibeUsage-1.2.3-Windows-Setup.exe");
    writeFileSync(file, "synthetic installer");
    execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", file, "--version", "1.2.3"], options);
    const manifest = JSON.parse(readFileSync(path.join(dir, "latest.json")));
    assert.equal(manifest.version, "1.2.3");
    assert.ok(manifest.url.endsWith("/v1.2.3/" + path.basename(file)));
    assert.equal(manifest.sha256, createHash("sha256").update("synthetic installer").digest("hex"));
    execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", file, "--fallback-version", "1.2.3"], options);
    const emergency = JSON.parse(readFileSync(path.join(dir, "latest.json")));
    assert.equal(emergency.version, manifest.version);
    assert.equal(emergency.sha256, manifest.sha256);
    assert.ok(emergency.url.endsWith("/fallback-1.2.3/" + path.basename(file)));
    assert.deepEqual(readFileSync(path.join(dir, "latest.json")), readFileSync(path.join(dir, "preview.json")));
    execFileSync(process.execPath, ["scripts/generate-updater-manifest.mjs", file, "--preview-version", "1.2.3"], options);
    const preview = JSON.parse(readFileSync(path.join(dir, "preview.json")));
    assert.equal(preview.notes, "Vibe Usage for Windows 1.2.3");
    assert.ok(preview.url.endsWith("/preview-1.2.3/" + path.basename(file)));
    assert.equal(preview.sha256, manifest.sha256);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
