// One matrix entry per installer. Only a tag push can select "release".
import { readFileSync } from "node:fs";

const [event, ref, channel, kind, override, run] = process.argv.slice(2);
const tauri = JSON.parse(readFileSync("package.json")).version;
const project = readFileSync("native/src/VibeUsage.App/VibeUsage.App.csproj", "utf8");
const native = /<Version>([^<]+)<\/Version>/.exec(project)[1];
function version(value) {
  if (!/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/.test(value) ||
      value.split(".").some(n => Number(n) > 65535)) throw Error("Expected Windows version X.Y.Z: " + value);
  return value;
}
function next(value) {
  const [major, minor, patch] = version(value).split(".");
  return version([major, minor, Number(patch) + 1].join("."));
}
function build(shell, kind, value, artifact) {
  return { shell, kind, version: version(value), artifact };
}
function plan() {
  if (event === "push") {
    if (channel && channel !== "native") throw Error("WINDOWS_RELEASE_SHELL must be unset or native");
    const shell = channel || "tauri";
    const value = shell === "native" ? native : tauri;
    if (ref !== "v" + value || (shell === "tauri" && !value.startsWith("0.7."))) {
      throw Error("Tag does not match the enabled release shell and its source version");
    }
    return [build(shell, "release", value)];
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
      const installed = native.split(".").map(Number);
      const differences = value.split(".").map((part, i) => Number(part) - installed[i]);
      if ((differences.find(n => n !== 0) ?? 0) <= 0) throw Error("Fallback version must exceed native " + native);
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
console.log(JSON.stringify(plan()));
