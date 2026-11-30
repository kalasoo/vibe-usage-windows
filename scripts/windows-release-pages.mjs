// The release protocol is shared with the offline release-page simulator.
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import path from "node:path";
import { checkVersionHistory, compareVersions, releaseTag } from "./windows-release-plan.mjs";

export const sha256 = bytes => createHash("sha256").update(bytes).digest("hex");
const stableName = "latest.json";
const previewName = "preview.json";

export function readBundle(dir, repo, tag) {
  const { version, preview, fallback } = releaseTag(tag);
  const read = name => readFileSync(path.join(dir, name));
  const proof = JSON.parse(read("installer-info.json"));
  const name = proof.name;
  const expected = `VibeUsage-${version}-Windows-Setup.exe`;
  const fallbackRun = /-Fallback-\d+(?=-Setup\.exe$)/;
  if (proof.product !== "Vibe Usage" || proof.version !== version ||
      (fallback ? !fallbackRun.test(name) || name.replace(fallbackRun, "") !== expected : name !== expected)) {
    throw Error("Expected the release installer identity, version and filename for " + tag);
  }
  const exe = read(name);
  const manifest = read(previewName);
  const data = JSON.parse(manifest);
  const url = `https://github.com/${repo}/releases/download/${tag}/${name}`;
  if (data.version !== version || data.url !== url || data.sha256 !== sha256(exe) || proof.sha256 !== data.sha256) {
    throw Error("Installer, Windows version resource and manifest disagree for " + tag);
  }
  const files = new Map([[name, exe], [previewName, manifest]]);
  if (!preview) {
    if (!manifest.equals(read(stableName))) throw Error("Stable and fallback manifests must be byte-identical");
    files.set(stableName, manifest);
  }
  return { tag, preview, name, manifest, files };
}

function asset(page, name) {
  return page.assets.find(item => item.name === name);
}
function matches(store, item, bytes) {
  return item?.state === "uploaded" && store.digest(item) === sha256(bytes);
}
function requireAsset(store, page, name, bytes) {
  if (!matches(store, asset(page, name), bytes)) throw Error(`Changed or missing ${page.tag_name}/${name}`);
}
function requireLatest(store, page) {
  const latest = store.latest();
  if (latest.id !== page.id || latest.tag_name !== page.tag_name) throw Error("Latest release changed");
  return latest;
}
export async function captureBaseline(store) {
  const page = store.latest();
  if (page.immutable || page.prerelease || page.draft || releaseTag(page.tag_name).preview) {
    throw Error("Preview needs a writable stable release");
  }
  if (compareVersions(releaseTag(page.tag_name).version, "0.8.0") < 0) {
    throw Error("Publish the first native stable release before a preview");
  }
  const stable = await store.publicBytes(null, stableName);
  const preview = await store.publicBytes(null, previewName);
  requireAsset(store, page, stableName, stable);
  requireAsset(store, page, previewName, preview);
  requireLatest(store, page);
  return { id: page.id, tag_name: page.tag_name, stable, preview };
}

// Public pages never receive missing snapshot files on a rerun. The EXE
// may have been deliberately withdrawn. Only drafts can be completed.
export function stageRelease(store, bundle, baseline) {
  const { tag, preview, files } = bundle;
  checkVersionHistory(tag, store.tags());
  const existing = store.find(tag);
  if (preview) {
    const page = requireLatest(store, baseline);
    if (page.immutable) throw Error("Latest release is immutable");
    requireAsset(store, page, stableName, baseline.stable);
    if (!existing || existing.draft) requireAsset(store, page, previewName, baseline.preview);
  }
  const page = existing ?? store.draft(tag, preview);
  if (page.prerelease !== preview) throw Error("Release type changed for " + tag);
  if (page.assets.some(item => !files.has(item.name))) throw Error("Unexpected release asset on " + tag);
  const missing = [];
  for (const [name, bytes] of files) {
    const item = asset(page, name);
    if (item && matches(store, item, bytes)) continue;
    if (!page.draft || (item && item.state !== "starter")) throw Error("Missing or conflicting release asset: " + name);
    missing.push({ item, name, bytes });
  }
  for (const { item, name, bytes } of missing) {
    if (item) store.remove(item);
    store.upload(page.id, name, bytes);
  }
  const staged = store.get(page.id);
  for (const [name, bytes] of files) requireAsset(store, staged, name, bytes);
  return staged.draft;
}

async function verifyPublic(store, tag, name, bytes) {
  const result = await store.publicBytes(tag, name, bytes);
  if (!result.equals(bytes)) throw Error(`Public bytes differ for ${tag ?? "Latest"}/${name}`);
}
async function verifyFeeds(store, page, stable, preview) {
  requireLatest(store, page);
  await verifyPublic(store, null, stableName, stable);
  await verifyPublic(store, null, previewName, preview);
  const latest = requireLatest(store, page);
  requireAsset(store, latest, stableName, stable);
  requireAsset(store, latest, previewName, preview);
  return latest;
}

async function restorePreview(store, baseline, attempted) {
  // Pin recovery to the original release ID, even if Latest moved.
  const page = store.get(baseline.id);
  if (page.tag_name !== baseline.tag_name) throw Error("Original release tag changed during recovery");
  requireAsset(store, page, stableName, baseline.stable);
  const item = asset(page, previewName);
  if (!matches(store, item, baseline.preview)) {
    if (item) {
      if (item.state !== "starter" && !matches(store, item, attempted)) throw Error("Preview baseline changed during recovery");
      store.remove(item);
    }
    store.upload(page.id, previewName, baseline.preview);
  }
  await verifyPublic(store, page.tag_name, previewName, baseline.preview);
}

export async function verifyAndRoute(store, bundle, baseline) {
  const { tag, preview, name, manifest } = bundle;
  const own = store.find(tag);
  if (!own || own.draft || own.prerelease !== preview) throw Error("Expected public release for " + tag);
  const installer = await store.publicBytes(tag, name);
  if (sha256(installer) !== JSON.parse(manifest).sha256) throw Error("Public installer SHA-256 mismatch: " + name);
  if (!preview) {
    await verifyFeeds(store, own, manifest, manifest);
    return;
  }
  await verifyPublic(store, tag, previewName, manifest);
  checkVersionHistory(tag, store.tags());
  const page = requireLatest(store, baseline);
  requireAsset(store, page, stableName, baseline.stable);
  const item = asset(page, previewName);
  if (matches(store, item, manifest)) {
    await verifyFeeds(store, baseline, baseline.stable, manifest);
    return;
  }
  // A killed runner can leave a gap after DELETE or a GitHub "starter"
  // upload. The retained artifact supplies the exact bytes for recovery.
  if (!item || item.state === "starter") {
    await restorePreview(store, baseline, manifest);
  } else {
    requireAsset(store, page, previewName, baseline.preview);
  }
  const checked = await verifyFeeds(store, baseline, baseline.stable, baseline.preview);
  try {
    store.remove(asset(checked, previewName));
    store.upload(checked.id, previewName, manifest);
    await verifyFeeds(store, baseline, baseline.stable, manifest);
  } catch (error) {
    try {
      await restorePreview(store, baseline, manifest);
    } catch (recoveryError) {
      throw new AggregateError([error, recoveryError], `Check ${baseline.tag_name} against release-input/baseline before retrying`);
    }
    throw error;
  }
}
