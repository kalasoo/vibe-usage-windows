//! Codex quota reader — port of Services/CodexRateLimitReader.swift.
//!
//! The native reader compares the last quota event in each rollout. The frozen
//! Tauri entry point retains its filename order and default sessions directory.

use super::{
    now_epoch, ProviderRateLimit, RateLimitProvider, RateLimitSource, RateLimitStatus,
    RateLimitWindow,
};
use serde_json::Value;
use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::UNIX_EPOCH;

const CHUNK_BYTES: usize = 256 * 1024;

pub fn default_sessions_dir() -> PathBuf {
    dirs::home_dir()
        .unwrap_or_else(|| PathBuf::from("."))
        .join(".codex")
        .join("sessions")
}

pub fn read() -> ProviderRateLimit {
    read_from(&default_sessions_dir(), now_epoch())
}

pub fn read_from(sessions_dir: &Path, now: f64) -> ProviderRateLimit {
    let snapshot = rollout_files(sessions_dir).find_map(|path| scan_file(&path, now));
    quota(snapshot)
}

/// Read only the account directory used by the live request.
pub fn read_from_home(home: &Path, now: f64) -> ProviderRateLimit {
    let mut files: Vec<_> = rollout_files(&home.join("sessions"))
        .map(|path| {
            let modified = path.metadata().and_then(|m| m.modified()).ok();
            (modified, path)
        })
        .collect();
    // Missing mtimes must be scanned before the mtime cutoff can apply.
    files.sort_by_key(|(modified, _)| modified.map(std::cmp::Reverse));
    let mut latest: Option<Snapshot> = None;
    for (modified, path) in files {
        let modified = modified
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_secs_f64());
        let best = latest.as_ref().and_then(|s| s.recorded_at);
        if modified
            .zip(best)
            .is_some_and(|(mtime, event)| mtime <= event)
        {
            break;
        }
        if let Some(mut snapshot) = scan_file(&path, now) {
            snapshot.recorded_at = snapshot.recorded_at.or(modified);
            if latest.is_none() || snapshot.recorded_at > best {
                latest = Some(snapshot);
            }
        }
    }
    let recorded_at = latest.as_ref().and_then(|s| s.recorded_at);
    let mut result = quota(latest);
    if result.status == RateLimitStatus::Ok {
        result.data_as_of = recorded_at;
    }
    result.fetched_at = Some(now);
    result
}

fn quota(snapshot: Option<Snapshot>) -> ProviderRateLimit {
    if let Some(snapshot) = snapshot {
        // `parse_window` already discarded expired slots. If BOTH slots were
        // dropped there's no live data — collapse to noData rather than render
        // confidently-wrong percentages.
        if snapshot.five_hour.is_none() && snapshot.seven_day.is_none() {
            return ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::NoData);
        }
        return ProviderRateLimit {
            provider: RateLimitProvider::Codex,
            meters: Vec::new(),
            model_scoped_meters: None,
            claude_account: None,
            five_hour: snapshot.five_hour,
            seven_day: snapshot.seven_day,
            plan_label: snapshot.plan_label,
            data_as_of: None,
            fetched_at: None,
            source_label: None,
            // Session JSONL is Codex's own log; the live endpoint is preferred.
            source: Some(RateLimitSource::LocalLog),
            live_failure: None,
            five_hour_not_enforced: false,
            reset_credits_count: None,
            empty_reason: None,
            sign_in: None,
            status: RateLimitStatus::Ok,
        };
    }
    ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::NoData)
}

struct Snapshot {
    recorded_at: Option<f64>,
    five_hour: Option<RateLimitWindow>,
    seven_day: Option<RateLimitWindow>,
    plan_label: Option<String>,
}

/// Year → month → day dirs newest-first; rollout files newest-first by name.
fn rollout_files(sessions_dir: &Path) -> impl Iterator<Item = PathBuf> {
    sorted_subdirs_desc(sessions_dir)
        .into_iter()
        .flat_map(|year| sorted_subdirs_desc(&year))
        .flat_map(|month| sorted_subdirs_desc(&month))
        .flat_map(|day| {
            let mut files: Vec<PathBuf> = fs::read_dir(day)
                .into_iter()
                .flatten()
                .filter_map(|e| e.ok())
                .map(|e| e.path())
                .filter(|p| {
                    p.extension().is_some_and(|e| e == "jsonl")
                        && p.file_name()
                            .and_then(|n| n.to_str())
                            .is_some_and(|n| n.starts_with("rollout-"))
                })
                .collect();
            files.sort_by(|a, b| b.file_name().cmp(&a.file_name()));
            files
        })
}

fn sorted_subdirs_desc(dir: &Path) -> Vec<PathBuf> {
    let Ok(entries) = fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut dirs: Vec<PathBuf> = entries
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.is_dir())
        .collect();
    dirs.sort_by(|a, b| b.file_name().cmp(&a.file_name()));
    dirs
}

/// Latest `rate_limits` block in one rollout file (lines scanned in reverse).
fn scan_file(file: &Path, now: f64) -> Option<Snapshot> {
    let mut file = fs::File::open(file).ok()?;
    let mut end = file.seek(SeekFrom::End(0)).ok()?;
    let mut chunk = vec![0; CHUNK_BYTES];
    // Accumulate a split line backwards so even a multi-chunk line is copied linearly.
    let mut reversed_suffix = Vec::new();
    while end > 0 {
        let count = end.min(CHUNK_BYTES as u64) as usize;
        end -= count as u64;
        file.seek(SeekFrom::Start(end)).ok()?;
        file.read_exact(&mut chunk[..count]).ok()?;
        let mut lines = chunk[..count].rsplit(|&b| b == b'\n').peekable();
        while let Some(fragment) = lines.next() {
            if end > 0 && lines.peek().is_none() {
                reversed_suffix.extend(fragment.iter().rev());
                break;
            }
            let line = if reversed_suffix.is_empty() {
                fragment
            } else {
                reversed_suffix.extend(fragment.iter().rev());
                reversed_suffix.reverse();
                &reversed_suffix
            };
            if let Some(snapshot) = parse_event(line, now) {
                return Some(snapshot);
            }
            reversed_suffix.clear();
        }
    }
    None
}

fn parse_event(line: &[u8], now: f64) -> Option<Snapshot> {
    let key = b"\"rate_limits\"";
    if !line.windows(key.len()).any(|part| part == key) {
        return None;
    }
    let obj: Value = serde_json::from_slice(line).ok()?;
    let payload = obj.get("payload")?;
    if payload.get("type")?.as_str()? != "token_count" {
        return None;
    }
    let rate_limits = payload.get("rate_limits")?.as_object()?;

    // primary/secondary have no fixed semantics — window_minutes decides.
    let mut snapshot = Snapshot {
        recorded_at: obj
            .get("timestamp")
            .and_then(Value::as_str)
            .and_then(super::claude::parse_iso8601_epoch),
        five_hour: None,
        seven_day: None,
        plan_label: format_plan_label(rate_limits.get("plan_type").and_then(Value::as_str)),
    };
    for slot in ["primary", "secondary"] {
        let Some((window, minutes)) = parse_window(rate_limits.get(slot), now) else {
            continue;
        };
        match minutes {
            300 => snapshot.five_hour = Some(window),
            10080 => snapshot.seven_day = Some(window),
            _ => {}
        }
    }
    Some(snapshot)
}

/// Codex emits plan_type lowercase ("free", "plus", "pro", "prolite",
/// "business") — render the customer-facing capitalized form. Internal ids
/// with a known product name are spelled out (`self_serve_business_prolite` →
/// `Business ProLite`, as macOS `CodexRateLimitReader.formatPlanLabel`).
/// Shared by the live endpoint and the session log so the badge does not
/// change with whichever source answered.
pub fn format_plan_label(raw: Option<&str>) -> Option<String> {
    let raw = raw?;
    if raw.is_empty() {
        return None;
    }
    if raw.eq_ignore_ascii_case("self_serve_business_prolite") {
        return Some("Business ProLite".into());
    }
    let mut chars = raw.chars();
    let first = chars.next()?;
    Some(first.to_uppercase().collect::<String>() + chars.as_str())
}

fn parse_window(raw: Option<&Value>, now: f64) -> Option<(RateLimitWindow, i64)> {
    let dict = raw?.as_object()?;
    let used_percent = dict.get("used_percent")?.as_f64()?;
    let window_minutes = dict.get("window_minutes")?.as_i64()?;

    let mut resets_at: Option<f64> = None;
    if let Some(epoch) = dict.get("resets_at").and_then(Value::as_f64) {
        if epoch > 0.0 {
            resets_at = Some(epoch);
        }
    }
    if resets_at.is_none() {
        if let Some(secs) = dict.get("resets_in_seconds").and_then(Value::as_f64) {
            if secs >= 0.0 {
                resets_at = Some(now + secs);
            }
        }
    }

    // Reject a window whose resets_at is already past: the window has rolled
    // and used_percent belongs to the previous window (strict staleness).
    // Without resets_at at all we keep the window (utilization still
    // meaningful; just no time bar) — matches the Claude reader's tolerance.
    if let Some(at) = resets_at {
        if at - now <= 0.0 {
            return None;
        }
    }

    Some((
        RateLimitWindow {
            utilization: used_percent,
            resets_at,
            window_duration: Some((window_minutes * 60) as f64),
        },
        window_minutes,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use tempfile::tempdir;

    const NOW: f64 = 1_800_000_000.0;

    fn write_rollout(dir: &Path, name: &str, lines: &[&str]) {
        fs::create_dir_all(dir).unwrap();
        fs::write(dir.join(name), lines.join("\n")).unwrap();
    }

    fn token_count_line(rate_limits: &str) -> String {
        format!(
            r#"{{"timestamp":"t","payload":{{"type":"token_count","info":{{}},"rate_limits":{rate_limits}}}}}"#
        )
    }

    #[test]
    fn no_sessions_dir_reports_no_data() {
        let dir = tempdir().unwrap();
        let r = read_from(&dir.path().join("missing"), NOW);
        assert_eq!(r.status, RateLimitStatus::NoData);
    }

    #[test]
    fn parses_both_windows_and_plan() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("07").join("03");
        let rl = format!(
            r#"{{"plan_type":"plus","primary":{{"used_percent":14.0,"window_minutes":300,"resets_at":{}}},"secondary":{{"used_percent":8.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW + 3600.0,
            NOW + 86400.0
        );
        write_rollout(
            &day,
            "rollout-2026-07-03T10-00-00.jsonl",
            &[
                r#"{"payload":{"type":"session_meta"}}"#,
                &token_count_line(&rl),
            ],
        );

        let r = read_from(dir.path(), NOW);
        assert_eq!(r.status, RateLimitStatus::Ok);
        assert_eq!(r.plan_label.as_deref(), Some("Plus"));
        let five = r.five_hour.unwrap();
        assert_eq!(five.utilization, 14.0);
        assert_eq!(five.window_duration, Some(300.0 * 60.0));
        let seven = r.seven_day.unwrap();
        assert_eq!(seven.utilization, 8.0);
        assert_eq!(seven.resets_at, Some(NOW + 86400.0));
    }

    /// Same name as the live endpoint and macOS (vibe-usage-app#56).
    #[test]
    fn business_prolite_plan_is_readable_from_the_session_log() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("07").join("10");
        let rl = format!(
            r#"{{"plan_type":"self_serve_business_prolite","primary":{{"used_percent":12.0,"window_minutes":300,"resets_at":{}}}}}"#,
            NOW + 600.0
        );
        write_rollout(&day, "rollout-business.jsonl", &[&token_count_line(&rl)]);
        let r = read_from(dir.path(), NOW);
        assert_eq!(r.plan_label.as_deref(), Some("Business ProLite"));
        assert_eq!(r.five_hour.unwrap().utilization, 12.0);
    }

    #[test]
    fn plan_labels_capitalize_and_spell_out_known_internal_ids() {
        assert_eq!(format_plan_label(Some("plus")).as_deref(), Some("Plus"));
        assert_eq!(format_plan_label(Some("prolite")).as_deref(), Some("Prolite"));
        assert_eq!(
            format_plan_label(Some("self_serve_business_prolite")).as_deref(),
            Some("Business ProLite")
        );
        assert_eq!(
            format_plan_label(Some("Self_Serve_Business_ProLite")).as_deref(),
            Some("Business ProLite")
        );
        assert_eq!(format_plan_label(Some("")), None);
        assert_eq!(format_plan_label(None), None);
    }

    #[test]
    fn drops_expired_window_keeps_live_one() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("07").join("03");
        let rl = format!(
            r#"{{"plan_type":"pro","primary":{{"used_percent":80.0,"window_minutes":300,"resets_at":{}}},"secondary":{{"used_percent":5.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW - 100.0, // expired 5h
            NOW + 86400.0
        );
        write_rollout(&day, "rollout-a.jsonl", &[&token_count_line(&rl)]);

        let r = read_from(dir.path(), NOW);
        assert_eq!(r.status, RateLimitStatus::Ok);
        assert!(r.five_hour.is_none(), "expired 5h slot must be dropped");
        assert!(r.seven_day.is_some());
    }

    #[test]
    fn fully_expired_snapshot_collapses_to_no_data() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("01").join("01");
        let rl = format!(
            r#"{{"primary":{{"used_percent":8.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW - 12.0 * 86400.0
        );
        write_rollout(&day, "rollout-a.jsonl", &[&token_count_line(&rl)]);
        let r = read_from(dir.path(), NOW);
        assert_eq!(r.status, RateLimitStatus::NoData);
    }

    #[test]
    fn resets_in_seconds_fallback() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("07").join("03");
        let rl =
            r#"{"primary":{"used_percent":37.0,"window_minutes":300,"resets_in_seconds":1200}}"#;
        write_rollout(&day, "rollout-a.jsonl", &[&token_count_line(rl)]);
        let r = read_from(dir.path(), NOW);
        let five = r.five_hour.unwrap();
        assert_eq!(five.resets_at, Some(NOW + 1200.0));
    }

    #[test]
    fn picks_newest_day_and_newest_file_and_last_line() {
        let dir = tempdir().unwrap();
        let old_day = dir.path().join("2026").join("07").join("02");
        let new_day = dir.path().join("2026").join("07").join("03");
        let rl_old = format!(
            r#"{{"primary":{{"used_percent":1.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW + 999.0
        );
        let rl_mid = format!(
            r#"{{"primary":{{"used_percent":2.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW + 999.0
        );
        let rl_new = format!(
            r#"{{"primary":{{"used_percent":3.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW + 999.0
        );
        write_rollout(&old_day, "rollout-a.jsonl", &[&token_count_line(&rl_old)]);
        write_rollout(
            &new_day,
            "rollout-b.jsonl",
            &[&token_count_line(&rl_mid), &token_count_line(&rl_new)],
        );
        let r = read_from(dir.path(), NOW);
        assert_eq!(r.seven_day.unwrap().utilization, 3.0);
    }

    #[test]
    fn skips_files_without_rate_limits() {
        let dir = tempdir().unwrap();
        let day = dir.path().join("2026").join("07").join("03");
        write_rollout(
            &day,
            "rollout-z-no-limits.jsonl",
            &[r#"{"payload":{"type":"token_count","rate_limits":null}}"#],
        );
        let rl = format!(
            r#"{{"primary":{{"used_percent":42.0,"window_minutes":10080,"resets_at":{}}}}}"#,
            NOW + 999.0
        );
        write_rollout(
            &day,
            "rollout-a-has-limits.jsonl",
            &[&token_count_line(&rl)],
        );
        let r = read_from(dir.path(), NOW);
        assert_eq!(r.seven_day.unwrap().utilization, 42.0);
    }

    #[test]
    fn native_fallback_compares_quota_events_across_sessions_and_chunk_boundaries() {
        let home = tempdir().unwrap();
        let sessions = home.path().join("sessions/2026/07");
        let main = sessions.join("02");
        let child = sessions.join("03");
        let event = |timestamp: &str, used: u8| {
            serde_json::json!({"timestamp": timestamp, "payload": {"type": "token_count",
                "rate_limits": {"primary": {"used_percent": used, "window_minutes": 300}}
            }})
            .to_string()
        };
        let latest = event("2026-07-03T12:00:00.500+08:00", 85);
        // Place a chunk boundary inside the main event and leave a multi-chunk
        // tool output after it. The file ends without a newline.
        let tail = "x".repeat(2 * CHUNK_BYTES - latest.len() / 2);
        write_rollout(&main, "rollout-main.jsonl", &[&latest, &tail]);
        // The child has the later start and mtime, but an older quota event.
        write_rollout(
            &child,
            "rollout-child.jsonl",
            &[&event("2026-07-03T04:00:00.200Z", 81)],
        );
        for (dir, file, seconds) in [
            (&main, "rollout-main.jsonl", 1_800_000_000),
            (&child, "rollout-child.jsonl", 1_800_000_100),
        ] {
            fs::File::options()
                .write(true)
                .open(dir.join(file))
                .unwrap()
                .set_modified(UNIX_EPOCH + std::time::Duration::from_secs(seconds))
                .unwrap();
        }
        let quota = read_from_home(home.path(), NOW);
        assert_eq!(quota.five_hour.unwrap().utilization, 85.0);
        assert_eq!(quota.source, Some(RateLimitSource::LocalLog));
        assert_eq!(quota.data_as_of, Some(1_783_051_200.5));
    }
}
