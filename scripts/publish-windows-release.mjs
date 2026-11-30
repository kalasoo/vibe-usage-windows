// Commands used by release.yml. Only stage and route can write to GitHub.
import { execFileSync } from "node:child_process";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import timers from "node:timers/promises";
import { pathToFileURL } from "node:url";
import { checkVersionHistory, releaseTag } from "./windows-release-plan.mjs";
import { captureBaseline, readBundle, sha256, stageRelease, verifyAndRoute } from "./windows-release-pages.mjs";

const [command, repo, tag, dir = "bundle"] = process.argv.slice(2);
const apiRoot = `repos/${repo}`;
function api(args, input) {
  return execFileSync("gh", ["api", ...args], { input, maxBuffer: 256 * 1024 * 1024 });
}
const get = endpoint => JSON.parse(api([apiRoot + endpoint]));
const store = {
  latest: () => get("/releases/latest"),
  get: id => get("/releases/" + id),
  find(tag) {
    // Listing also finds unfinished drafts (the tag endpoint can return 404).
    const pages = JSON.parse(api(["--paginate", "--slurp", apiRoot + "/releases?per_page=100"]));
    return pages.flat().find(page => page.tag_name === tag);
  },
  tags() {
    const pages = JSON.parse(api(["--paginate", "--slurp", apiRoot + "/tags?per_page=100"]));
    return pages.flat().map(entry => entry.name);
  },
  draft(tag, prerelease) {
    const ref = "refs/tags/" + tag;
    const body = execFileSync("git", ["for-each-ref", "--format=%(contents)", ref], { encoding: "utf8" }).trim();
    if (!body || execFileSync("git", ["cat-file", "-t", ref], { encoding: "utf8" }).trim() !== "tag") {
      throw Error("Expected an annotated release tag with release notes");
    }
    return JSON.parse(api([apiRoot + "/releases", "--method", "POST", "-H", "Content-Type: application/json", "--input", "-"],
      JSON.stringify({ tag_name: tag, name: tag, body, draft: true, prerelease, make_latest: "false" })));
  },
  digest(item) {
    if (item.digest?.startsWith("sha256:")) return item.digest.slice(7);
    return sha256(api([apiRoot + "/releases/assets/" + item.id, "-H", "Accept: application/octet-stream"]));
  },
  upload(id, name, bytes) {
    const url = `https://uploads.github.com/${apiRoot}/releases/${id}/assets?name=${encodeURIComponent(name)}`;
    const type = name.endsWith(".json") ? "application/json" : "application/octet-stream";
    api([url, "--method", "POST", "-H", "Content-Type: " + type,
      "-H", "Content-Length: " + bytes.length, "--input", "-", "--silent"], bytes);
  },
  remove(item) {
    api([apiRoot + "/releases/assets/" + item.id, "--method", "DELETE", "--silent"]);
  },
  publicBytes(tag, name, expected) {
    const location = tag ? "download/" + tag : "latest/download";
    const url = `https://github.com/${repo}/releases/${location}/${name}`;
    return readPublicBytes(url, expected);
  },
};

export async function readPublicBytes(url, expected) {
  // A new asset or Latest redirect can briefly return a stale CDN response.
  const delays = [0, 1000, 3000, 6000, 10000, 15000, 25000];
  for (const [attempt, delay] of delays.entries()) {
    if (delay) await timers.setTimeout(delay);
    const response = await fetch(url, { cache: "no-store" });
    if (!response.ok) {
      await response.body?.cancel();
      if (response.status === 404 && attempt < delays.length - 1) continue;
      throw Error(`HTTP ${response.status} reading ${url}`);
    }
    const bytes = Buffer.from(await response.arrayBuffer());
    if (!expected || bytes.equals(expected)) return bytes;
  }
  throw Error("Public bytes did not converge: " + url);
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { preview } = releaseTag(tag);
  const backup = path.join(dir, "baseline");
  function baseline() {
    if (!preview) return;
    return {
      ...JSON.parse(readFileSync(path.join(backup, "page.json"))),
      stable: readFileSync(path.join(backup, "latest.json")),
      preview: readFileSync(path.join(backup, "preview.json")),
    };
  }
  switch (command) {
    case "check":
      checkVersionHistory(tag, store.tags());
      break;
    case "prepare": {
      checkVersionHistory(tag, store.tags());
      readBundle(dir, repo, tag);
      if (preview) {
        const { id, tag_name, stable, preview: previous } = await captureBaseline(store);
        mkdirSync(backup, { recursive: true });
        writeFileSync(path.join(backup, "page.json"), JSON.stringify({ id, tag_name }));
        writeFileSync(path.join(backup, "latest.json"), stable);
        writeFileSync(path.join(backup, "preview.json"), previous);
      }
      break;
    }
    case "stage":
      console.log(stageRelease(store, readBundle(dir, repo, tag), baseline()));
      break;
    case "route": {
      const bundle = readBundle(dir, repo, tag);
      const saved = baseline();
      await verifyAndRoute(store, bundle, saved);
      console.log(`Verified Latest ${saved?.tag_name ?? tag}, both manifests and ${tag}/${bundle.name} SHA-256 ${JSON.parse(bundle.manifest).sha256}`);
      break;
    }
    default: throw Error("Expected check, prepare, stage or route");
  }
}
