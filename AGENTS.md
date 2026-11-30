# AGENTS.md

Guidance for AI agents and contributors to the Vibe Usage Windows repository.

## Repository Map

| Path | Role |
|---|---|
| `src-tauri/`, `src/`, `tests/` | Frozen Tauri 2 app, React frontend, and frontend and CLI contract tests. |
| `native/` | WinUI 3 shell (`src/VibeUsage.App`), .NET display library (`src/VibeUsage.Display`), C# backend wrapper (`src/VibeUsage.Backend`), tests, and NSIS installer. |
| `crates/backend`, `crates/ffi` | Native Rust backend and its C ABI (`vibe_ffi.dll`). See the [host contract](native/contract/README.md) when changing the boundary. |
| `crates/core` | Rust core shared by both apps. |

The Tauri app stays in CI and is frozen. Only fix serious issues affecting user
data or security, with case-by-case maintainer approval.
The only preapproved exception to the freeze covers the Tauri rollback package
and release workflow changes. Publishing a rollback
still requires explicit approval for that release. See the [native migration plan](https://github.com/vibe-cafe/vibe-usage-windows/issues/85).

## Quick Commands

Run commands from the repository root. Use Windows with MSVC and the Windows SDK
for the desktop builds. The Tauri toolchain uses Node 22, pnpm 10, and Rust 1.88.
The native build uses .NET 10, Rust 1.88, and Node 22, plus NSIS for the installer.

### Tauri

```powershell
pnpm install --frozen-lockfile
node scripts/check-version.mjs
node scripts/fetch-node.mjs
pnpm tauri dev
pnpm build
pnpm test
./scripts/cargo-windows.ps1 test --workspace
./scripts/cargo-windows.ps1 test --workspace --features external-test-diagnostics
pnpm run release:windows
pnpm run release:windows:test
```

The Cargo wrapper handles Windows target path length. The workspace tests cover
the Tauri and native Rust crates. The `release:windows` and
`release:windows:test` scripts build local installers.

### Native

```powershell
cargo build --locked --release -p vibe-ffi
node scripts/fetch-node.mjs
dotnet publish native/src/VibeUsage.App/VibeUsage.App.csproj -c Release -r win-x64 -p:Platform=x64 -o out/app
node native/installer/build.mjs --app out/app --out out/setup.exe --kind release

dotnet test native/tests/VibeUsage.Display.Tests -c Release
dotnet test native/tests/VibeUsage.App.Tests -c Release
dotnet test native/tests/VibeUsage.Backend.Tests -c Release
```

Use `--kind external-test` for the separate test installer identity. See the
[native README](native/README.md) for the build layout and [host contract](native/contract/README.md)
for the Rust FFI tests and real-library smoke command.

### CI and Windows acceptance

| Workflow | Coverage |
|---|---|
| [ci.yml](.github/workflows/ci.yml) | Windows 2022. Tauri frontend build and tests, Rust workspace tests, external-test update isolation, version and build-path checks, native display tests, and native ABI and DLL smoke checks. |
| [native-app.yml](.github/workflows/native-app.yml) | Windows 2025. Native shell tests, self-contained trimmed x64 publish, screenshots and UI smoke, and the real-backend chain against local test services. A macOS job renders the Mac settings baseline. |
| [native-installer.yml](.github/workflows/native-installer.yml) | Builds native NSIS installers on Windows 2025 and runs install, upgrade, failure, and uninstall scenarios on Windows 2022. |
| [release.yml](.github/workflows/release.yml) | `vX.Y.Z` publishes Latest with identical stable and preview manifests. With the native shell enabled, `preview-X.Y.Z` publishes a prerelease and updates only Latest's preview manifest after public readback. Manual candidates, external tests, fallback builds and rehearsals produce Actions artifacts. See [Releasing](docs/RELEASING.md) for tag routing, reruns and the separately authorized fallback release. |

From macOS, use the Windows CI jobs for Windows-only builds and tests. The
pure .NET tests and isolated FFI smoke tests documented under `native/` can
run locally with the corresponding tools. Confirm installed app behavior on a
real Windows machine using the [Windows acceptance checklist](docs/WINDOWS_ACCEPTANCE.md).
Run the native CI UI scripts only in Actions, where they can change scaling and
theme and inject test input.

## Product and Platform Rules

- **Parity.** Use `vibe-usage-app` (macOS) as the functional and visual baseline. Check mappings and intentional Windows differences in [Parity Notes](docs/PARITY.md).
- **Classic panel.** Match the frozen Windows panel in `src/` for layout, copy, filters and charts. Both styles use the native tray window and settings. Keep the migration choice outside `settings.json` so Tauri rollbacks preserve it.
- **CLI version.** Both apps resolve `@vibe-cafe/vibe-usage@latest` through the shared launcher. If resolving, fetching, or installing `latest` fails, the launcher can use the newest complete cache. Never pin or vendor a CLI version. [check-version.mjs](scripts/check-version.mjs) checks the channel and rejects the old version-pin field. See [cli-bootstrap.mjs](src-tauri/resources/cli-bootstrap.mjs).
- **Windows APIs.** Limit `windows-sys` features to process, system, and network APIs, plus `Win32_Security_Credentials` solely for the app's own sign-ins. Keep low-level keyboard and mouse APIs out of both Rust and the native C# shell, including input hooks, global hotkeys, input-state polling, and input injection. Windows Defender's keylogger heuristics can flag these APIs. The shell's accessibility event hooks track foreground, focus, and capture events. See the [Tauri manifest](src-tauri/Cargo.toml), [backend manifest](crates/backend/Cargo.toml), and [native shell rules](native/README.md).
- **Quota empty states.** Display only the state the data source reported. Follow the fallback order under 「空态判定（不猜）」 in [Subscription Quotas](docs/SUBSCRIPTION_QUOTAS.md).
- **Exit and uninstall.** Read [Windows Process Exit](docs/WINDOWS_PROCESS_EXIT.md) before changing either.
- **Signing and release.** Read [Windows Code Signing Options](docs/WINDOWS_CODE_SIGNING_OPTIONS.md) and [Releasing](docs/RELEASING.md) before changing signing or the release workflow. Release installers are currently unsigned. Pushing a release tag requires explicit maintainer approval for that release. See [PR #113](https://github.com/vibe-cafe/vibe-usage-windows/pull/113).

## Architecture Approval Gate

Adding or changing network behavior, including proxy fixes, requires explicit
maintainer approval under 「跨仓库规矩」 in the maintenance workspace `CLAUDE.md`.

- Describe current and proposed behavior, who is affected, compatibility and migration, release order, and rollback. Issues and PRs are proposals. Get approval for the design before implementing it.
- Answer each of rules 1–5 in the workspace's 「最高原则」 using the repository's [Network Privacy Principle](docs/NETWORK_PRIVACY.md). Cover user routing for the app and its child processes, requests carrying vendor accounts, egress checks and pausing, user telemetry choices, and the minimum documented traffic and per-product off switches. Explain any effect on the user experience and take unresolved trade-offs to the maintainer.
- Keep networking in the Rust backend. The native C# shell uses the backend for network actions and hands off opening URLs through `open_external`. See the [native shell rules](native/README.md).

## Cross-Review and GitHub Identity

Before merging a PR, have a model from a different provider review it. Fix serious
issues introduced by the PR that occur in normal use, then repeat the review.
Review is read-only and includes the privacy principle when networking changes.
Follow the maintenance workspace `CLAUDE.md` 「跨仓库规矩」 for reviewer selection
and how to handle findings.

For maintainer work, use the maintainer's own account for commits, PRs, comments,
replies, and label changes, using ordinary `git` and `gh`.
