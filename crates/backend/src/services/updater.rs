//! Self-update — Windows counterpart of Sparkle (custom flow, same as ATM):
//! fetch the selected GitHub Releases manifest, compare versions, download the
//! NSIS installer, verify SHA-256, launch it in update mode and exit.
//! See docs/WINDOWS_UPDATE.md.

use crate::state::{UpdateChannel, UpdateInfo, Updates};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;
use tokio::io::AsyncWriteExt;
use tokio::time::timeout;
use crate::Backend;

impl UpdateChannel {
    pub(crate) fn manifest_url(self) -> &'static str {
        match self {
            Self::Stable => "https://github.com/vibe-cafe/vibe-usage-windows/releases/latest/download/latest.json",
            Self::Preview => "https://github.com/vibe-cafe/vibe-usage-windows/releases/latest/download/preview.json",
        }
    }
}

/// Switches for the Tauri NSIS template, the same ones tauri-plugin-updater
/// passes: `/P` passive (progress bar only, closes itself), `/UPDATE` overwrite
/// the installed copy without running the previous uninstaller, `/R` relaunch
/// the app when done. Approved under the Architecture Approval Gate (Hogan,
/// 2026-11-11).
pub const INSTALLER_ARGS: [&str; 3] = ["/P", "/UPDATE", "/R"];

const PART_PREFIX: &str = "VibeUsage-";
const PART_SUFFIX: &str = ".part";
const PART_RANDOM_LEN: usize = 6;

fn installer_command(installer: &Path) -> std::process::Command {
    crate::process_utils::executable_command(installer, &INSTALLER_ARGS)
}

/// One install at a time: a second click while the first download is still
/// running would otherwise start a second passive installer over the same files.
struct InstallGuard<'a>(&'a Mutex<Updates>);

impl<'a> InstallGuard<'a> {
    fn acquire(slot: &'a Mutex<Updates>) -> Result<(Self, UpdateInfo), String> {
        let mut updates = slot.lock().unwrap();
        if updates.installing {
            return Err("正在下载更新，请稍候".into());
        }
        let offer = updates.offer.clone().ok_or("没有可安装的更新")?;
        updates.installing = true;
        Ok((Self(slot), offer))
    }

    /// The installer is running and the app is exiting: stay locked.
    fn keep(self) {
        std::mem::forget(self);
    }
}

impl Drop for InstallGuard<'_> {
    fn drop(&mut self) {
        self.0.lock().unwrap().installing = false;
    }
}

pub const fn available() -> bool {
    !cfg!(feature = "external-test-diagnostics")
}

pub(crate) fn require_updates() -> Result<(), String> {
    if available() {
        Ok(())
    } else {
        Err("外测版不检查或安装正式版更新".into())
    }
}

#[derive(Debug, Deserialize)]
struct Manifest {
    version: String,
    #[serde(default)]
    notes: Option<String>,
    url: String,
    #[serde(default)]
    sha256: Option<String>,
}

/// Check for a newer version. Found: store it and emit `update-available`.
/// The manifest names no newer version: drop any update found earlier and
/// emit `update-cleared`, so a release that was pulled (the previous version
/// marked latest again, see docs/WINDOWS_UPDATE.md 「撤回」) stops being
/// offered and its download address is forgotten. A failed check changes
/// nothing.
pub async fn check(app: &Backend, automatic: bool) -> Result<Option<UpdateInfo>, String> {
    require_updates()?;
    let (channel, generation) = {
        let updates = app.ctx().updates.lock().unwrap();
        if automatic && !updates.preferences.auto_check_updates {
            return Ok(None);
        }
        (updates.preferences.update_channel, updates.generation)
    };
    let result = app.0.network.update(app, channel).await;
    let mut updates = app.ctx().updates.lock().unwrap();
    if updates.generation != generation {
        return Ok(None);
    }
    let info = result?;
    let cleared = record_check(&mut updates.offer, info.as_ref());
    if let Some(ref info) = info {
        let _ = app.emit("update-available", info);
    } else if cleared {
        let _ = app.emit("update-cleared", ());
    }
    Ok(info)
}

/// Store the result of a successful check. Returns whether an update found
/// earlier was dropped because the manifest no longer names a newer version.
fn record_check(slot: &mut Option<UpdateInfo>, found: Option<&UpdateInfo>) -> bool {
    let had_update = slot.is_some();
    *slot = found.cloned();
    had_update && found.is_none()
}

pub(crate) async fn fetch_update(
    http: &reqwest::Client,
    current: &str,
    channel: UpdateChannel,
    manifest_url: &str,
) -> Result<Option<UpdateInfo>, String> {
    require_updates()?;
    let res = http
        .get(manifest_url)
        .timeout(std::time::Duration::from_secs(20))
        .send()
        .await
        .map_err(|e| format!("网络错误：{e}"))?;
    let status = res.status();
    if status.as_u16() == 404 {
        if channel == UpdateChannel::Preview {
            return Err("预览更新清单暂不可用，请稍后重试".into());
        }
        log::info!("update manifest not found; treating as no update");
        return Ok(None);
    }
    if !status.is_success() {
        return Err(format!("HTTP 错误 {}", status.as_u16()));
    }
    let manifest: Manifest = res.json().await.map_err(|e| format!("清单解析失败：{e}"))?;

    if !vibe_core::version::is_newer(&manifest.version, current) {
        return Ok(None);
    }

    let info = UpdateInfo {
        version: manifest.version,
        notes: manifest.notes,
        url: manifest.url,
        sha256: manifest.sha256,
    };
    Ok(Some(info))
}

/// Download + verify + launch the installer, then quit so it can replace us.
pub async fn install(app: &Backend) -> Result<(), String> {
    require_updates()?;
    let (guard, info) = InstallGuard::acquire(&app.ctx().updates)?;
    app.ctx().wait_launch_network().await;

    if !cfg!(windows) {
        return Err("自动更新仅支持 Windows".into());
    }

    let http = {
        let ctx = app.ctx();
        ctx.http.clone()
    };
    let installer =
        download_installer(&http, &info, &std::env::temp_dir(), Duration::from_secs(60)).await?;

    // Same order as tauri-plugin-updater: start the installer, then quit. The
    // passive installer closes this app itself if it is still shutting down.
    installer_command(&installer)
        .spawn()
        .map_err(|e| format!("启动安装器失败：{e}"))?;
    guard.keep();
    app.request_exit();
    Ok(())
}

async fn download_installer(
    http: &reqwest::Client,
    info: &UpdateInfo,
    directory: &Path,
    idle_timeout: Duration,
) -> Result<PathBuf, String> {
    let expected = info
        .sha256
        .as_deref()
        .filter(|hash| !hash.is_empty())
        .ok_or("更新清单缺少 SHA-256")?;
    let stalled = |_| format!("下载无进展（{} 秒未收到数据）", idle_timeout.as_secs());
    let network_error = |e| format!("下载失败：{e}");
    let write_error = |e| format!("写入安装包失败：{e}");

    remove_stale_partials(directory).await;

    // Bound the wait for headers as well as each body read. A request-wide
    // timeout would cut off a slow download even while data is arriving.
    let mut response = timeout(idle_timeout, http.get(&info.url).send())
        .await
        .map_err(stalled)?
        .map_err(network_error)?
        .error_for_status()
        .map_err(network_error)?;

    let partial = tempfile::Builder::new()
        .prefix(PART_PREFIX)
        .rand_bytes(PART_RANDOM_LEN)
        .suffix(PART_SUFFIX)
        .tempfile_in(directory)
        .map_err(write_error)?;
    let (file, partial_path) = partial.into_parts();
    let mut file = tokio::fs::File::from_std(file);
    let mut hasher = Sha256::new();
    while let Some(chunk) = timeout(idle_timeout, response.chunk())
        .await
        .map_err(stalled)?
        .map_err(network_error)?
    {
        file.write_all(&chunk).await.map_err(write_error)?;
        hasher.update(&chunk);
    }
    file.flush().await.map_err(write_error)?;
    drop(file);
    if !hex::encode(hasher.finalize()).eq_ignore_ascii_case(expected) {
        return Err("安装包校验失败 (SHA-256 不匹配)".into());
    }

    // TempPath attempts cleanup on error. Only a verified file gets the
    // launchable name, including when a previous attempt left an installer.
    let installer = directory.join(format!("VibeUsage-{}-Setup.exe", info.version));
    persist_installer(partial_path, |path| path.persist(&installer))
        .await
        .map_err(write_error)?;
    Ok(installer)
}

async fn remove_stale_partials(directory: &Path) {
    let Ok(mut entries) = tokio::fs::read_dir(directory).await else {
        return;
    };
    while let Ok(Some(entry)) = entries.next_entry().await {
        let name = entry.file_name();
        let random = name
            .to_str()
            .and_then(|name| name.strip_prefix(PART_PREFIX))
            .and_then(|name| name.strip_suffix(PART_SUFFIX));
        let matches_name = random.is_some_and(|id| {
            id.len() == PART_RANDOM_LEN && id.bytes().all(|byte| byte.is_ascii_alphanumeric())
        });
        if matches_name && entry.file_type().await.is_ok_and(|kind| kind.is_file()) {
            let _ = tokio::fs::remove_file(entry.path()).await;
        }
    }
}

async fn persist_installer(
    mut partial: tempfile::TempPath,
    mut persist: impl FnMut(tempfile::TempPath) -> Result<(), tempfile::PathPersistError>,
) -> std::io::Result<()> {
    let mut retries_left = 5;
    loop {
        match persist(partial) {
            // Windows scanners can briefly cause ERROR_ACCESS_DENIED (5) or
            // ERROR_SHARING_VIOLATION (32) after the last write.
            Err(e) if retries_left > 0 && matches!(e.error.raw_os_error(), Some(5 | 32)) => {
                partial = e.path;
                retries_left -= 1;
                tokio::time::sleep(Duration::from_millis(200)).await;
            }
            result => return result.map_err(|e| e.error),
        }
    }
}

#[cfg(test)]
mod download_tests;

#[cfg(test)]
mod installer_tests {
    use super::*;

    #[test]
    fn installer_gets_update_switches_in_order() {
        let installer = Path::new("C:\\Temp\\VibeUsage-9.9.9-Setup.exe");
        let command = installer_command(installer);
        assert_eq!(command.get_program(), installer.as_os_str());
        let args: Vec<_> = command.get_args().collect();
        assert_eq!(args, ["/P", "/UPDATE", "/R"]);
    }

    fn update(version: &str) -> UpdateInfo {
        UpdateInfo {
            version: version.into(),
            notes: None,
            url: format!("https://example.test/VibeUsage-{version}-Setup.exe"),
            sha256: None,
        }
    }

    /// vibe-cafe/vibe-usage-windows#36: after a release is pulled, the next
    /// check finds no newer version; the stale offer and its download address
    /// must go, or 「发现更新」 keeps downloading the withdrawn installer.
    #[test]
    fn a_check_without_a_newer_version_drops_the_stale_update() {
        let mut slot = None;
        assert!(!record_check(&mut slot, Some(&update("0.7.6"))));
        assert_eq!(slot.as_ref().unwrap().version, "0.7.6");

        assert!(
            record_check(&mut slot, None),
            "the earlier offer is withdrawn"
        );
        assert!(slot.is_none());
        assert!(!record_check(&mut slot, None), "nothing left to withdraw");

        // A newer release replaces the old one rather than clearing it.
        record_check(&mut slot, Some(&update("0.7.6")));
        assert!(!record_check(&mut slot, Some(&update("0.7.7"))));
        let stored = slot.unwrap();
        assert_eq!(stored.version, "0.7.7");
        assert!(stored.url.ends_with("VibeUsage-0.7.7-Setup.exe"));
    }

    #[test]
    fn second_install_is_refused_until_the_first_finishes() {
        let slot = Mutex::new(Updates {
            offer: Some(update("0.8.2")),
            ..Default::default()
        });
        let first = InstallGuard::acquire(&slot).expect("first install starts");
        assert!(InstallGuard::acquire(&slot).is_err());
        drop(first);
        assert!(InstallGuard::acquire(&slot).is_ok());
    }

    /// Start a stand-in installer the way `install` does and record the exact
    /// command line it receives — the string NSIS reads into `$CMDLINE`.
    #[cfg(windows)]
    #[test]
    fn installer_receives_update_switches_through_a_path_with_spaces() {
        let temporary = tempfile::tempdir().unwrap();
        let dir = temporary.path().join("Vibe Usage update test");
        std::fs::create_dir(&dir).unwrap();
        let installer = dir.join("VibeUsage-9.9.9-Setup.exe");
        let source = temporary.path().join("echo.cs");
        let recorded = temporary.path().join("command-line.txt");
        std::fs::write(
            &source,
            "public static class Echo { public static void Main() { \
             System.IO.File.WriteAllText(System.Environment.GetEnvironmentVariable(\"VIBE_ECHO_OUT\"), \
             System.Environment.CommandLine); } }",
        )
        .unwrap();
        let built = std::process::Command::new("powershell.exe")
            .args([
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "$env:PSModulePath = $PSHOME + '\\Modules'; \
                 Add-Type -Path $env:VIBE_ECHO_SRC -OutputAssembly $env:VIBE_ECHO_EXE -OutputType ConsoleApplication",
            ])
            .env("VIBE_ECHO_SRC", &source)
            .env("VIBE_ECHO_EXE", &installer)
            .status()
            .unwrap();
        assert!(built.success(), "compile the stand-in installer");

        let status = installer_command(&installer)
            .env("VIBE_ECHO_OUT", &recorded)
            .status()
            .unwrap();
        assert!(status.success());
        assert_eq!(
            std::fs::read_to_string(&recorded).unwrap(),
            format!("\"{}\" /P /UPDATE /R", installer.display())
        );
    }
}

#[cfg(all(test, feature = "external-test-diagnostics"))]
mod tests {
    use super::*;

    #[tokio::test]
    async fn external_build_rejects_manifest_before_network_access() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let url = format!("http://{}/latest.json", listener.local_addr().unwrap());
        let client = reqwest::Client::builder()
            .no_proxy()
            .timeout(std::time::Duration::from_millis(200))
            .build()
            .unwrap();
        for channel in [UpdateChannel::Stable, UpdateChannel::Preview] {
            let result = fetch_update(&client, "0.0.1", channel, &url).await;
            assert_eq!(result.unwrap_err(), "外测版不检查或安装正式版更新");
        }
        assert_eq!(
            listener.accept().unwrap_err().kind(),
            std::io::ErrorKind::WouldBlock
        );
    }
}
