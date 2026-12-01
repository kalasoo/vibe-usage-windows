//! Launch-at-login — Windows counterpart of SMAppService (registry Run key
//! via the `auto-launch` crate, no admin rights needed).
//!
//! The Run value carries `--autostart`, so a login launch can wait for the
//! user's proxy before any quota read or sync (the proxy client may not be up
//! yet; network-privacy principle, workspace AGENTS.md). A login launch stays
//! in the tray without showing the window (maintainer 2026-11-26, G02); a late
//! one that reaches a running app is ignored too. A manual launch has no
//! argument, shows the window and does not wait.

use auto_launch::AutoLaunchBuilder;

pub const AUTOSTART_ARG: &str = "--autostart";
const RELEASE_NAME: &str = "Vibe Usage";
const APP_NAME: &str = if cfg!(feature = "external-test-diagnostics") {
    "Vibe Usage Test"
} else {
    RELEASE_NAME
};
#[cfg(windows)]
const RUN_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

fn manager() -> Result<auto_launch::AutoLaunch, String> {
    let exe = std::env::current_exe().map_err(|e| e.to_string())?;
    let path = exe.to_string_lossy();
    // The Windows crate writes the supplied path verbatim before the arguments.
    #[cfg(windows)]
    let path = quoted_path(&path);
    AutoLaunchBuilder::new()
        .set_app_name(APP_NAME)
        .set_app_path(&path)
        .set_args(&[AUTOSTART_ARG])
        .build()
        .map_err(|e| e.to_string())
}

pub fn get() -> Result<bool, String> {
    manager()?.is_enabled().map_err(|e| e.to_string())
}

pub fn set(enabled: bool) -> Result<(), String> {
    let m = manager()?;
    if enabled {
        m.enable().map_err(|e| e.to_string())
    } else {
        // Disabling when not enabled errors on some platforms — tolerate.
        match m.disable() {
            Ok(()) => Ok(()),
            Err(_) if !m.is_enabled().unwrap_or(false) => Ok(()),
            Err(e) => Err(e.to_string()),
        }
    }
}

/// Whether this process was started by the Run value.
pub fn launched_at_login(args: impl IntoIterator<Item = String>) -> bool {
    args.into_iter().any(|arg| arg == AUTOSTART_ARG)
}

/// Upgrade this installation's Run command while preserving its Task Manager state.
pub fn migrate_run_value() {
    #[cfg(windows)]
    {
        use winreg::enums::{HKEY_CURRENT_USER, KEY_READ, KEY_SET_VALUE};
        use winreg::RegKey;
        let Some(exe) = std::env::current_exe().ok().and_then(|p| p.to_str().map(str::to_string)) else {
            return;
        };
        let hkcu = RegKey::predef(HKEY_CURRENT_USER);
        #[cfg(feature = "external-test-diagnostics")]
        let _ = move_legacy_registration(&hkcu, &exe);
        let Ok(key) = hkcu.open_subkey_with_flags(RUN_KEY, KEY_READ | KEY_SET_VALUE) else { return };
        let Ok(current) = key.get_value::<String, _>(APP_NAME) else {
            return;
        };
        if let Some(updated) = migrated_command(APP_NAME, &current, &exe) {
            let _ = key.set_value(APP_NAME, &updated);
        }
    }
}

#[cfg(all(windows, feature = "external-test-diagnostics"))]
fn move_legacy_registration(hkcu: &winreg::RegKey, exe: &str) -> std::io::Result<()> {
    use std::io::ErrorKind;
    use winreg::enums::{KEY_READ, KEY_SET_VALUE};
    use winreg::transaction::Transaction;

    // Commit both names together: an interrupted move must not leave two Run
    // commands or re-enable an entry the user disabled in Task Manager.
    let txn = Transaction::new()?;
    let access = KEY_READ | KEY_SET_VALUE;
    let run = hkcu.open_subkey_transacted_with_flags(RUN_KEY, &txn, access)?;
    let current: String = run.get_value(RELEASE_NAME)?;
    let Some(command) = migrated_command(RELEASE_NAME, &current, exe) else { return Ok(()) };
    let (approved, _) = hkcu.create_subkey_transacted_with_flags(
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
        &txn,
        access,
    )?;
    match approved.get_raw_value(RELEASE_NAME) {
        Ok(state) => {
            approved.set_raw_value(APP_NAME, &state)?;
            approved.delete_value(RELEASE_NAME)?;
        }
        // No override means enabled. Clear any stale override from an earlier install.
        Err(e) if e.kind() == ErrorKind::NotFound => match approved.delete_value(APP_NAME) {
            Err(e) if e.kind() != ErrorKind::NotFound => return Err(e),
            _ => {}
        },
        Err(e) => return Err(e),
    }
    run.set_value(APP_NAME, &command)?;
    run.delete_value(RELEASE_NAME)?;
    txn.commit()
}

#[cfg(any(windows, test))]
fn quoted_path(exe: &str) -> String {
    format!(r#""{exe}""#)
}

#[cfg(any(windows, test))]
fn migrated_command(name: &str, current: &str, exe: &str) -> Option<String> {
    if !starts_this_build(current, exe) {
        return None;
    }
    let updated = if current.trim_start().starts_with('"') {
        with_autostart_arg(current)
    } else {
        Some(format!("{} {AUTOSTART_ARG}", quoted_path(exe)))
    };
    if name == APP_NAME {
        return updated;
    }
    (cfg!(feature = "external-test-diagnostics") && name == RELEASE_NAME)
        .then(|| updated.unwrap_or_else(|| current.to_owned()))
}

/// Whether the Run value starts `exe` (quoted or not; Windows paths ignore
/// case).
#[cfg(any(windows, test))]
fn starts_this_build(current: &str, exe: &str) -> bool {
    let command = current.trim();
    let program = if let Some(quoted) = command.strip_prefix('"') {
        let Some((path, _)) = quoted.split_once('"') else { return false };
        path
    } else {
        // Legacy registrations use an unquoted path, optionally followed by our argument.
        match command.rsplit_once(char::is_whitespace) {
            Some((path, AUTOSTART_ARG)) => path.trim_end(),
            _ => command,
        }
    };
    program.to_lowercase() == exe.to_lowercase()
}

/// The Run value with `--autostart` appended, or `None` when it already has
/// it. For a quoted command, check the arguments after the closing quote.
#[cfg(any(windows, test))]
fn with_autostart_arg(current: &str) -> Option<String> {
    let (_, args) = current.trim_start().strip_prefix('"')?.split_once('"')?;
    if args.split_whitespace().any(|part| part == AUTOSTART_ARG) {
        return None;
    }
    Some(format!("{} {}", current.trim_end(), AUTOSTART_ARG))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn autostart_manager_targets_the_installed_product() {
        let expected = if crate::services::updater::available() { "Vibe Usage" } else { "Vibe Usage Test" };
        assert_eq!(APP_NAME, expected);
        #[cfg(windows)]
        {
            let registration = manager().unwrap();
            let exe = std::env::current_exe().unwrap();
            assert_eq!(registration.get_app_name(), expected);
            assert_eq!(registration.get_app_path(), format!(r#""{}""#, exe.display()));
            assert_eq!(registration.get_args(), &[AUTOSTART_ARG]);
        }
    }

    #[test]
    fn only_this_builds_run_value_is_migrated() {
        let release = r"C:\Users\a\AppData\Local\Vibe Usage\vibe-usage-app.exe";
        let test = r"C:\Users\a\AppData\Local\Vibe Usage Test\vibe-usage-app.exe";
        assert!(starts_this_build(&format!("{release} "), release));
        assert!(starts_this_build(&format!("\"{release}\" --autostart"), &release.to_uppercase()));
        assert!(!starts_this_build(&format!("{release} "), test));
        assert!(!starts_this_build(&format!("{test} "), release));
        assert!(!starts_this_build(&format!(r#""{test} copy.exe" --autostart"#), test));
        assert!(!starts_this_build(&format!("{test} copy.exe --autostart"), test));
    }

    #[test]
    fn old_run_values_are_quoted_and_gain_the_argument_once() {
        let exe = r"C:\Users\a\AppData\Local\Vibe Usage\vibe-usage-app.exe";
        let expected = format!(r#""{exe}" --autostart"#);
        for old in [format!("{exe} "), format!("{exe} --autostart"), format!(r#""{exe}""#)] {
            assert_eq!(migrated_command(APP_NAME, &old, exe), Some(expected.clone()));
        }
        assert_eq!(migrated_command(APP_NAME, &expected, exe), None);
    }

    #[test]
    fn legacy_external_registration_moves_even_when_it_already_has_the_argument() {
        let exe = r"C:\Custom Install\vibe-usage-app.exe";
        let command = format!(r#""{exe}" --autostart"#);
        let expected = cfg!(feature = "external-test-diagnostics").then_some(command.clone());
        assert_eq!(migrated_command("Vibe Usage", &command, exe), expected);
    }

    #[test]
    fn only_the_exact_argument_marks_a_login_launch() {
        assert!(launched_at_login(["app.exe".to_string(), "--autostart".to_string()]));
        assert!(!launched_at_login(["app.exe".to_string()]));
        assert!(!launched_at_login(["app.exe".to_string(), "--autostart=no".to_string()]));
    }
}
