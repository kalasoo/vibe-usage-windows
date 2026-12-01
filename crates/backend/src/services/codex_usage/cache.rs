use super::{load_auth, usage_url_from_home, AuthInfo, Url};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use vibe_core::{
    ProviderRateLimit, RateLimitProvider, RateLimitSource, RateLimitStatus, RateLimitWindow,
};

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Saved {
    #[serde(skip)]
    live_this_run: bool,
    scope_hash: String,
    fetched_at: f64,
    five_hour: Option<RateLimitWindow>,
    seven_day: Option<RateLimitWindow>,
    five_hour_not_enforced: bool,
    plan_label: Option<String>,
    reset_credits_count: Option<u64>,
}

pub(super) fn scope(auth: &AuthInfo, endpoint: &Url) -> Option<String> {
    let account = auth.account_id.as_ref().filter(|s| !s.is_empty())?;
    let digest = Sha256::new()
        .chain_update(endpoint.as_str())
        .chain_update([0])
        .chain_update(account);
    Some(hex::encode(digest.finalize()))
}

pub(crate) struct SnapshotCache {
    path: PathBuf,
    saved: Mutex<Option<Saved>>,
}

impl SnapshotCache {
    pub(crate) fn new(path: PathBuf) -> Self {
        let saved = std::fs::read(&path)
            .ok()
            .and_then(|data| serde_json::from_slice(&data).ok());
        Self {
            path,
            saved: Mutex::new(saved),
        }
    }

    pub(super) fn record(&self, scope_hash: String, live: &ProviderRateLimit) {
        let mut saved = self.saved.lock().unwrap();
        if live.status == RateLimitStatus::NoData {
            if saved.as_ref().is_some_and(|s| s.scope_hash == scope_hash) {
                *saved = None;
                let _ = std::fs::remove_file(&self.path);
            }
            return;
        }
        let Some(fetched_at) = live.data_as_of else {
            return;
        };
        let entry = Saved {
            live_this_run: true,
            scope_hash,
            fetched_at,
            five_hour: live.five_hour.clone(),
            seven_day: live.seven_day.clone(),
            five_hour_not_enforced: live.five_hour_not_enforced,
            plan_label: live.plan_label.clone(),
            reset_credits_count: live.reset_credits_count,
        };
        if let Ok(bytes) = serde_json::to_vec(&entry) {
            let _ = vibe_core::config::atomic_write(&self.path, &bytes);
        }
        *saved = Some(entry);
    }

    pub(super) fn current(
        &self,
        home: &Path,
        now: f64,
        attempted: Option<&str>,
    ) -> Option<ProviderRateLimit> {
        let saved = self.saved.lock().unwrap();
        let saved = saved.as_ref()?;
        if attempted.is_some_and(|scope| scope != saved.scope_hash)
            || !(0.0..=7.0 * 86400.0).contains(&(now - saved.fetched_at))
            || scope(&load_auth(home)?, &usage_url_from_home(home)?)? != saved.scope_hash
        {
            return None;
        }
        let unexpired = |window: &Option<RateLimitWindow>| {
            window
                .as_ref()
                .filter(|w| w.resets_at.is_none_or(|reset| reset > now))
                .cloned()
        };
        let mut row = ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::Ok);
        row.five_hour = unexpired(&saved.five_hour);
        row.seven_day = unexpired(&saved.seven_day);
        if row.meter_count() == 0 {
            return None;
        }
        row.data_as_of = Some(saved.fetched_at);
        row.fetched_at = Some(now);
        row.five_hour_not_enforced = saved.five_hour.is_none() && saved.five_hour_not_enforced;
        row.plan_label = saved.plan_label.clone();
        row.reset_credits_count = saved.reset_credits_count;
        row.source = Some(if saved.live_this_run {
            RateLimitSource::Live
        } else {
            RateLimitSource::Cache
        });
        Some(row)
    }

    /// Validate both a cold paint and live numbers still in the coordinator's
    /// debounce cache. Only an actual live response can show an unscoped login.
    pub(crate) fn for_display(
        &self,
        home: &Path,
        now: f64,
        previous: Option<ProviderRateLimit>,
        fresh: bool,
    ) -> Option<ProviderRateLimit> {
        if let Some(row) = &previous {
            if row.status != RateLimitStatus::Ok
                || !matches!(
                    row.source,
                    Some(RateLimitSource::Live | RateLimitSource::Cache)
                )
            {
                return previous;
            }
            // A successful live response without an account ID has no saved
            // entry. Deliver it for its own refresh round only.
            if fresh
                && row.source == Some(RateLimitSource::Live)
                && row.live_failure.is_none()
                && self.saved.lock().unwrap().as_ref().map(|s| s.fetched_at) != row.data_as_of
            {
                return previous;
            }
        }
        let mut current = self.current(home, now, None);
        if let (Some(cached), Some(shown)) = (&mut current, &previous) {
            if cached.data_as_of == shown.data_as_of {
                cached.live_failure = shown.live_failure;
                cached.source = shown.source;
                cached.fetched_at = shown.fetched_at;
            }
        }
        if current.is_none() {
            if let Some(reason) = previous.and_then(|s| s.live_failure) {
                return Some(ProviderRateLimit::failed(
                    RateLimitProvider::Codex,
                    RateLimitStatus::RetryableError,
                    Some(RateLimitSource::Live),
                    reason,
                ));
            }
        }
        current
    }
}
