//! Local, exportable diagnostics for debug and explicitly flagged external
//! test builds. Ordinary release builds retain only inert stubs.

use crate::Options;
use std::path::Path;
use vibe_core::{ProviderRateLimit, RateLimitProvider};

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
use vibe_core::RateLimitStatus;

pub const fn available() -> bool {
    cfg!(any(debug_assertions, feature = "external-test-diagnostics"))
}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
mod enabled {
    use super::*;
    use serde::{Deserialize, Serialize};
    use std::fs::{self, OpenOptions};
    use std::io::Write;
    use std::sync::{Mutex, OnceLock};

    const CURRENT: &str = "diagnostics.jsonl";
    const PREVIOUS: &str = "diagnostics.previous.jsonl";
    const MAXIMUM_SIZE: u64 = 1_000_000;

    static WRITE_LOCK: OnceLock<Mutex<()>> = OnceLock::new();

    #[derive(Debug, Serialize)]
    #[serde(rename_all = "camelCase")]
    struct Entry<'a> {
        timestamp: String,
        event: &'static str,
        providers: Vec<RateLimitProvider>,
        #[serde(skip_serializing_if = "Option::is_none")]
        status: Option<&'static str>,
        #[serde(skip_serializing_if = "Option::is_none")]
        meter_count: Option<usize>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error_code: Option<&'static str>,
        app_version: &'a str,
        app_build: &'a str,
        build_kind: &'static str,
        app_commit: &'a str,
        #[serde(skip_serializing_if = "Option::is_none")]
        cli_version: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        cli_commit: Option<String>,
        os: &'static str,
        architecture: &'static str,
    }

    /// The snapshot's recorded provenance. A snapshot vendored from a registry
    /// release has no reviewed commit, so both fields stay optional and unknown
    /// values are omitted from the entry rather than reported as empty strings.
    #[derive(Default, Deserialize)]
    struct CliSource {
        version: Option<String>,
        commit: Option<String>,
    }

    pub(super) fn record_discovery(options: &Options, providers: Vec<RateLimitProvider>) {
        record(
            options,
            "quota_products_discovered",
            providers,
            None,
            None,
            None,
        );
    }

    pub(super) fn record_selection(
        options: &Options,
        event: &'static str,
        providers: Vec<RateLimitProvider>,
    ) {
        record(options, event, providers, None, None, None);
    }

    pub(super) fn record_refresh_started(options: &Options, providers: Vec<RateLimitProvider>) {
        record(options, "quota_refresh_started", providers, None, None, None);
    }

    pub(super) fn record_result(options: &Options, snapshot: &ProviderRateLimit) {
        record(
            options,
            "quota_refresh_result",
            vec![snapshot.provider],
            Some(status_code(&snapshot.status)),
            Some(snapshot.meter_count()),
            None,
        );
    }

    pub(super) fn record_failure(
        options: &Options,
        providers: Vec<RateLimitProvider>,
        error_code: &'static str,
    ) {
        record(
            options,
            "quota_refresh_failed",
            providers,
            None,
            None,
            Some(error_code),
        );
    }

    pub(super) fn export(options: &Options, destination: &Path) -> Result<(), String> {
        record(options, "diagnostics_exported", Vec::new(), None, None, None);
        let _guard = WRITE_LOCK
            .get_or_init(|| Mutex::new(()))
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let directory = options.local_data.join("Test Diagnostics");
        let mut combined = Vec::new();
        for filename in [PREVIOUS, CURRENT] {
            if let Ok(data) = fs::read(directory.join(filename)) {
                combined.extend_from_slice(&data);
            }
        }
        fs::write(destination, combined).map_err(|_| "无法导出测试诊断日志".to_string())
    }

    fn record(
        options: &Options,
        event: &'static str,
        providers: Vec<RateLimitProvider>,
        status: Option<&'static str>,
        meter_count: Option<usize>,
        error_code: Option<&'static str>,
    ) {
        let source = cli_source();
        let entry = Entry {
            timestamp: chrono::Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis, true),
            event,
            providers,
            status,
            meter_count,
            error_code,
            app_version: &options.version,
            app_build: options.app_build.as_deref().unwrap_or("unknown"),
            build_kind: option_env!("VIBE_USAGE_BUILD_KIND").unwrap_or(
                if cfg!(feature = "external-test-diagnostics") {
                    "external-test"
                } else {
                    "debug"
                },
            ),
            app_commit: options.app_commit.as_deref().unwrap_or("unknown"),
            cli_version: source.version,
            cli_commit: source.commit,
            os: std::env::consts::OS,
            architecture: std::env::consts::ARCH,
        };
        append(&options.local_data.join("Test Diagnostics"), &entry);
    }

    fn append(directory: &Path, entry: &Entry<'_>) {
        let _guard = WRITE_LOCK
            .get_or_init(|| Mutex::new(()))
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if fs::create_dir_all(directory).is_err() {
            return;
        }
        let current = directory.join(CURRENT);
        if fs::metadata(&current).is_ok_and(|metadata| metadata.len() >= MAXIMUM_SIZE) {
            let _ = fs::rename(&current, directory.join(PREVIOUS));
        }
        let Ok(mut file) = OpenOptions::new().create(true).append(true).open(current) else {
            return;
        };
        let Ok(mut data) = serde_json::to_vec(entry) else {
            return;
        };
        data.push(b'\n');
        let _ = file.write_all(&data);
    }

    fn cli_source() -> CliSource {
        // The CLI is no longer bundled: the launcher resolves `latest` at run
        // time and caches the version it got, so a build cannot state one at
        // compile time. Report the channel; the resolved version lives in the
        // launcher's cache under the app's data dir.
        CliSource {
            version: Some("latest".to_string()),
            commit: None,
        }
    }

    fn status_code(status: &RateLimitStatus) -> &'static str {
        match status {
            RateLimitStatus::Ok => "ok",
            RateLimitStatus::NoData => "no_data",
            RateLimitStatus::Disabled => "disabled",
            RateLimitStatus::Unauthorized => "unauthorized",
            RateLimitStatus::RetryableError => "retryable_error",
            RateLimitStatus::Error { .. } => "error",
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn rotation_replaces_the_previous_diagnostics() {
            let dir = tempfile::tempdir().unwrap();
            let options = Options {
                roaming_config: dir.path().join("roaming"),
                local_data: dir.path().join("local"),
                resources: dir.path().join("resources"),
                version: "0.0.0".into(),
                app_build: None,
                app_commit: None,
                autostart: false,
                classic: false,
            };
            let logs = options.local_data.join("Test Diagnostics");
            fs::create_dir_all(&logs).unwrap();
            let full_log = vec![b'x'; MAXIMUM_SIZE as usize];
            fs::write(logs.join(CURRENT), &full_log).unwrap();
            fs::write(logs.join(PREVIOUS), "older log").unwrap();

            record_discovery(&options, vec![RateLimitProvider::ZCode]);

            assert_eq!(fs::read(logs.join(PREVIOUS)).unwrap(), full_log);
            let current: serde_json::Value =
                serde_json::from_slice(&fs::read(logs.join(CURRENT)).unwrap()).unwrap();
            assert_eq!(current["event"], "quota_products_discovered");
        }

        #[test]
        fn serialized_schema_has_no_free_form_or_secret_fields() {
            let source = cli_source();
            let entry = Entry {
                timestamp: "2026-09-08T00:00:00.000Z".into(),
                event: "quota_refresh_failed",
                providers: vec![RateLimitProvider::ZCode],
                status: None,
                meter_count: None,
                error_code: Some("cli_process_failure"),
                app_version: "0.0.0",
                app_build: "1",
                build_kind: "debug",
                app_commit: "abc",
                cli_version: source.version,
                cli_commit: source.commit,
                os: "windows",
                architecture: "x86_64",
            };
            let value = serde_json::to_value(entry).unwrap();
            let object = value.as_object().unwrap();
            for forbidden in [
                "message", "path", "account", "apiKey", "token", "cookie", "stderr", "body",
            ] {
                assert!(!object.contains_key(forbidden));
            }
        }
    }
}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_discovery(options: &Options, providers: Vec<RateLimitProvider>) {
    enabled::record_discovery(options, providers);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_discovery(_options: &Options, _providers: Vec<RateLimitProvider>) {}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_selection_initialized(options: &Options, providers: Vec<RateLimitProvider>) {
    enabled::record_selection(options, "quota_selection_initialized", providers);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_selection_initialized(_options: &Options, _providers: Vec<RateLimitProvider>) {}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_selection_changed(options: &Options, providers: Vec<RateLimitProvider>) {
    enabled::record_selection(options, "quota_selection_changed", providers);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_selection_changed(_options: &Options, _providers: Vec<RateLimitProvider>) {}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_refresh_started(options: &Options, providers: Vec<RateLimitProvider>) {
    enabled::record_refresh_started(options, providers);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_refresh_started(_options: &Options, _providers: Vec<RateLimitProvider>) {}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_result(options: &Options, snapshot: &ProviderRateLimit) {
    enabled::record_result(options, snapshot);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_result(_options: &Options, _snapshot: &ProviderRateLimit) {}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn record_failure(
    options: &Options,
    providers: Vec<RateLimitProvider>,
    error_code: &'static str,
) {
    enabled::record_failure(options, providers, error_code);
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn record_failure(
    _options: &Options,
    _providers: Vec<RateLimitProvider>,
    _error_code: &'static str,
) {
}

#[cfg(any(debug_assertions, feature = "external-test-diagnostics"))]
pub fn export(options: &Options, destination: &Path) -> Result<(), String> {
    enabled::export(options, destination)
}

#[cfg(not(any(debug_assertions, feature = "external-test-diagnostics")))]
pub fn export(_options: &Options, _destination: &Path) -> Result<(), String> {
    Err("正式版不提供测试诊断日志".into())
}
