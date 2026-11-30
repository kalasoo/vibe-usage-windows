// One matrix entry per installer. Only tag pushes select public builds.
import { readFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

function version(value) {
  if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(value) ||
      value.split(".").some(n => Number(n) > 65535)) throw Error("Expected Windows version X.Y.Z: " + value);
  return value;
}
function next(value) {
  const [major, minor, patch] = version(value).split(".");
  return version([major, minor, Number(patch) + 1].join("."));
}
export function compareVersions(a, b) {
  const parts = b.split(".").map(Number);
  return a.split(".").map((n, i) => Number(n) - parts[i]).find(n => n !== 0) ?? 0;
}
export function releaseTag(tag) {
  const match = /^(v|preview-|fallback-)(\d+\.\d+\.\d+)$/.exec(tag);
  if (!match) throw Error("Invalid release tag: " + tag);
  return { version: version(match[2]), preview: match[1] === "preview-", fallback: match[1] === "fallback-" };
}
export function checkVersionHistory(tag, tags) {
  const current = releaseTag(tag);
  for (const other of tags) {
    const match = /^(?:v|preview-|fallback-)(\d+\.\d+\.\d+)$/.exec(other);
    if (other !== tag && match && compareVersions(current.version, match[1]) <= 0) {
      throw Error(`${tag} must exceed retained tag ${other}`);
    }
  }
}
function build(shell, kind, value, artifact) {
  return { shell, kind, version: version(value), artifact };
}
function plan(event, ref, channel, kind, override, run) {
  const tauri = JSON.parse(readFileSync("package.json")).version;
  const project = readFileSync("native/src/VibeUsage.App/VibeUsage.App.csproj", "utf8");
  const native = /<Version>([^<]+)<\/Version>/.exec(project)[1];
  if (event === "push") {
    if (channel && channel !== "native") throw Error("WINDOWS_RELEASE_SHELL must be unset or native");
    const shell = channel || "tauri";
    const value = shell === "native" ? native : tauri;
    const type = shell === "tauri" ? "stable" : /<WindowsReleaseType>([^<]+)<\/WindowsReleaseType>/.exec(project)?.[1];
    const { version: tagged, preview, fallback } = releaseTag(ref);
    if (fallback || tagged !== value || type !== (preview ? "preview" : "stable") || (shell === "tauri" && !value.startsWith("0.7."))) {
      throw Error("Tag does not match the enabled release shell, source version and release type");
    }
    return [build(shell, preview ? "preview" : "release", value, "release-input")];
  }
  if (event !== "workflow_dispatch") throw Error("Unsupported release event");
  switch (kind) {
    case "external-test":
      if (channel === "native") throw Error("For the native external-test installer, run Native installer");
      if (override) throw Error("Version overrides are for candidates and fallback");
      return [build("tauri", kind, tauri, "windows-installer-external-test")];
    case "release-candidate":
      return [build("tauri", kind, override || tauri, "windows-installer-candidate-" + run)];
    case "native-candidate":
      return [build("native", kind, override || native, "windows-native-candidate-" + run)];
    case "fallback": {
      const value = version(override);
      if (compareVersions(value, native) <= 0) throw Error("Fallback version must exceed native " + native);
      return [build("tauri", kind, value, "windows-fallback-" + run)];
    }
    case "rehearsal": {
      const base = version(override || native);
      const fallback = next(base);
      return [
        build("native", "native-candidate", base, "rehearse-native"),
        build("tauri", "fallback", fallback, "rehearse-fallback"),
        build("native", "native-candidate", next(fallback), "rehearse-recovered"),
      ];
    }
    default: throw Error("Unknown manual build kind: " + kind);
  }
}
if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  console.log(JSON.stringify(plan(...process.argv.slice(2))));
}
