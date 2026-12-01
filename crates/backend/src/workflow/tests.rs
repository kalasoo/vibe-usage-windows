use super::*;
use crate::commands::{self, Setting};
use crate::services::{
    cursor_login::{LoginState, LoginStatus},
    sync_history::SyncOutcome,
};
use crate::{Host, Options};
use std::sync::{
    atomic::{AtomicBool, AtomicU64, Ordering},
    Arc, Mutex,
};
use tempfile::TempDir;
use tokio::sync::Notify;
use vibe_core::{
    config::{ConfigManager, VibeUsageConfig},
    RateLimitStatus,
};
use RateLimitProvider::{Cursor, Grok};

#[derive(Clone, Debug, PartialEq)]
enum Call {
    Proxy,
    Usage(UsageQuery),
    Activity(UsageQuery, ActivityFilters),
    Quotas(Vec<RateLimitProvider>),
    Sync,
    Update(UpdateChannel),
    Support,
    Diagnostics,
}

#[derive(Default)]
struct Fake {
    calls: Mutex<Vec<Call>>,
    wall_ms: AtomicU64,
    hold_quotas: AtomicBool,
    slow_quota: Mutex<Option<RateLimitProvider>>,
    finish_quotas: Notify,
    proxy: Notify,
    success: AtomicBool,
    hold_sync: AtomicBool,
    finish_sync: Notify,
    fail_query: Mutex<Option<UsageQuery>>,
    fail_activity: AtomicBool,
    hold_query: Mutex<Option<UsageQuery>>,
    finish_read: Notify,
    hold_update: AtomicBool,
    finish_update: Notify,
    update_offer: Mutex<Option<UpdateInfo>>,
}

impl Fake {
    fn record(&self, call: Call) {
        self.calls.lock().unwrap().push(call);
    }
    fn take(&self) -> Vec<Call> {
        std::mem::take(&mut *self.calls.lock().unwrap())
    }
}

#[async_trait]
impl Network for Fake {
    fn now_ms(&self) -> u64 {
        self.wall_ms.load(Ordering::SeqCst)
    }
    async fn proxy_ready(&self, _: &Backend) {
        self.record(Call::Proxy);
        self.proxy.notified().await;
    }
    async fn usage(
        &self,
        _: &Backend,
        _: &str,
        _: &str,
        query: &UsageQuery,
        filters: Option<&ActivityFilters>,
    ) -> Result<Value, String> {
        self.record(match filters {
            Some(filters) => Call::Activity(query.clone(), filters.clone()),
            None => Call::Usage(query.clone()),
        });
        if self.hold_query.lock().unwrap().as_ref() == Some(query) {
            self.finish_read.notified().await;
        }
        if filters.is_none() && self.fail_query.lock().unwrap().as_ref() == Some(query) {
            return Err("fixture".into());
        }
        if filters.is_some() && self.fail_activity.load(Ordering::SeqCst) {
            return Err("activity fixture".into());
        }
        if filters.is_some() {
            let sample: Value = serde_json::from_str(include_str!(
                "../../../../native/contract/events/activity-updated.json"
            ))
            .unwrap();
            return Ok(sample["payload"]["data"].clone());
        }
        Ok(serde_json::json!({"buckets":[]}))
    }
    async fn quotas(
        &self,
        _: &Backend,
        due: &[RateLimitProvider],
        _: ZCodeQuotaRegion,
    ) -> Vec<ProviderRateLimit> {
        self.record(Call::Quotas(due.to_vec()));
        let slow = *self.slow_quota.lock().unwrap();
        if self.hold_quotas.load(Ordering::SeqCst) && slow.is_none_or(|p| due.contains(&p)) {
            self.finish_quotas.notified().await;
        }
        due
            .iter()
            .map(|p| {
                let mut row = ProviderRateLimit::empty(*p, RateLimitStatus::Ok);
                row.five_hour = Some(vibe_core::RateLimitWindow {
                    utilization: 23.0,
                    resets_at: None,
                    window_duration: None,
                });
                row
            })
            .collect()
    }
    async fn sync(&self, _: &Backend) -> sync_engine::CliRun {
        self.record(Call::Sync);
        if self.hold_sync.load(Ordering::SeqCst) {
            self.finish_sync.notified().await;
        }
        let success = self.success.load(Ordering::SeqCst);
        sync_engine::CliRun {
            message: if success {
                Ok("ok".into())
            } else {
                Err("fixture".into())
            },
            outcome: if success {
                SyncOutcome::Success
            } else {
                SyncOutcome::Failed
            },
            reason: None,
            cli_fallback: None,
        }
    }
    async fn update(
        &self,
        _: &Backend,
        channel: UpdateChannel,
    ) -> Result<Option<UpdateInfo>, String> {
        self.record(Call::Update(channel));
        let offer = self.update_offer.lock().unwrap().clone();
        if self.hold_update.load(Ordering::SeqCst) {
            self.finish_update.notified().await;
        }
        Ok(offer)
    }
    fn cursor_support(&self, _: &Backend) {
        self.record(Call::Support);
    }
    async fn diagnostics(&self, _: &Backend) -> String {
        self.record(Call::Diagnostics);
        "synthetic report".into()
    }
}

#[derive(Default)]
struct TestHost {
    quota_events: Mutex<Vec<Value>>,
    update_events: Mutex<Vec<String>>,
    dashboard_events: Mutex<Vec<(String, Value)>>,
}
impl Host for TestHost {
    fn event(&self, name: &str, value: Value) {
        if matches!(name, "update-available" | "update-cleared") {
            self.update_events.lock().unwrap().push(name.to_string());
        }
        if matches!(
            name,
            "usage-updated" | "usage-error" | "activity-updated" | "shortcut-ready"
        ) {
            self.dashboard_events
                .lock()
                .unwrap()
                .push((name.into(), value));
        }
    }
    fn rate_limits_updated(&self, payload: Value) {
        self.quota_events.lock().unwrap().push(payload);
    }
    fn request_exit(&self) {}
}

struct Fixture {
    dir: TempDir,
    app: Backend,
    net: Arc<Fake>,
    host: Arc<TestHost>,
}

impl Fixture {
    fn options(dir: &TempDir, autostart: bool, classic: bool) -> Options {
        Options {
            roaming_config: dir.path().join("roaming"),
            local_data: dir.path().join("local"),
            resources: dir.path().join("resources"),
            version: "1.0".into(),
            app_build: None,
            app_commit: None,
            autostart,
            classic,
        }
    }

    fn new(autostart: bool, linked: bool, selected: Vec<RateLimitProvider>) -> Self {
        Self::with_retirement(autostart, linked, selected, false, |_| {})
    }

    fn with_retirement(
        autostart: bool,
        linked: bool,
        selected: Vec<RateLimitProvider>,
        classic: bool,
        retire_legacy: impl FnOnce(&Backend) + Send + 'static,
    ) -> Self {
        let dir = tempfile::tempdir().unwrap();
        let config = ConfigManager::with_dir(dir.path().join("cli"), false);
        if linked {
            config
                .save(&VibeUsageConfig {
                    api_url: Some("https://example.invalid".into()),
                    api_key: Some("fixture".into()),
                    ..Default::default()
                })
                .unwrap();
        }
        let options = Self::options(&dir, autostart, classic);
        let net = Arc::new(Fake::default());
        let host = Arc::new(TestHost::default());
        let app = Backend::initialize_with(
            options,
            host.clone(),
            config,
            net.clone(),
            |app| {
                assert_eq!(app.ctx().launch_network_ready(), !autostart);
                app.ctx()
                    .settings
                    .lock()
                    .unwrap()
                    .set_quota_selection(selected);
            },
            retire_legacy,
        );
        Self {
            dir,
            app,
            net,
            host,
        }
    }
    fn reload(&self) -> crate::state::AppCtx {
        crate::state::AppCtx::new(self.dir.path().join("roaming"))
    }

    fn restart(&self, previous: &Backend) -> Backend {
        drop(previous.0.tasks.lock().unwrap().take());
        let app = Backend::new(
            Self::options(&self.dir, false, previous.options().classic),
            self.host.clone(),
            ConfigManager::with_dir(self.dir.path().join("cli"), false),
            self.net.clone(),
        );
        app.start_network();
        app
    }

    async fn advance(&self, seconds: u64) {
        self.net.wall_ms.fetch_add(seconds * 1000, Ordering::SeqCst);
        tokio::time::advance(Duration::from_secs(seconds)).await;
        settle().await;
    }
}

async fn settle() {
    // All fake operations complete on this runtime, apart from the explicit proxy wait.
    for _ in 0..8 {
        tokio::task::yield_now().await;
    }
}

fn today() -> UsageQuery {
    use chrono::{Local, SecondsFormat, TimeZone};
    let midnight = Local
        .timestamp_opt(0, 0)
        .unwrap()
        .date_naive()
        .and_hms_opt(0, 0, 0)
        .unwrap();
    UsageQuery::From {
        from_iso: Local
            .from_local_datetime(&midnight)
            .earliest()
            .unwrap()
            .to_utc()
            .to_rfc3339_opts(SecondsFormat::Millis, true),
    }
}

#[test]
fn usage_error_matches_the_host_fixture() {
    let sample: Value = serde_json::from_str(include_str!(
        "../../../../native/contract/events/usage-error.json"
    ))
    .unwrap();
    let failure = UsageError {
        query: UsageQuery::Days { days: 1 },
        error: "未配置".into(),
    };
    assert_eq!(serde_json::to_value(failure).unwrap(), sample["payload"]);
}

#[tokio::test(start_paused = true)]
async fn switching_away_from_an_open_still_delivers_both_completed_reads_to_the_host() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    let week = UsageQuery::Days { days: 7 };
    *f.net.hold_query.lock().unwrap() = Some(week.clone());
    f.app
        .panel_opened_for_host(week.clone(), Default::default(), Some(42), false);
    settle().await;
    f.app
        .select_period(today(), Default::default())
        .await
        .unwrap();
    f.host.dashboard_events.lock().unwrap().clear();
    f.net.take();
    f.net.finish_read.notify_waiters();
    settle().await;
    let query = serde_json::to_value(&week).unwrap();
    let events = f.host.dashboard_events.lock().unwrap();
    for part in ["usage", "activity"] {
        assert!(events.iter().any(|(name, e)| name == "shortcut-ready"
            && e["context"] == 42
            && e[part]["query"] == query));
    }
    // The open's normal prefetch reuses the just-finished week.
    let calls = f.net.take();
    assert_eq!(calls.len(), 6);
    for days in [1, 30, 90] {
        let query = UsageQuery::Days { days };
        assert!(calls.contains(&Call::Usage(query.clone())));
        assert!(calls.contains(&Call::Activity(query, Default::default())));
    }
}

#[tokio::test(start_paused = true)]
async fn prefetched_shortcut_is_delivered_before_selection_and_only_new_usage_crosses_again() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.app
        .panel_opened_for_host(today(), Default::default(), Some(42), false);
    settle().await;
    assert_eq!(f.net.take().len(), 8);
    let thirty = UsageQuery::Days { days: 30 };
    let id = {
        let events = f.host.dashboard_events.lock().unwrap();
        let shortcuts: Vec<_> = events
            .iter()
            .filter(|(name, _)| name == "shortcut-ready")
            .collect();
        assert_eq!(shortcuts.len(), 8);
        assert!(shortcuts.iter().all(|(_, e)| e["context"] == 42));
        let q = serde_json::to_value(&thirty).unwrap();
        assert!(shortcuts.iter().any(|(_, e)| e["activity"]["query"] == q));
        shortcuts
            .iter()
            .find(|(_, e)| e["usage"]["query"] == q)
            .unwrap()
            .1["usage"]["data"]["desktopReadId"]
            .as_u64()
            .unwrap()
    };
    f.host.dashboard_events.lock().unwrap().clear();
    let select = || {
        f.app
            .select_period_for_host(thirty.clone(), Default::default(), Some(id), Some(42), false)
    };
    assert_eq!(select().await.unwrap(), Value::Null);
    assert!(f.net.take().is_empty());
    assert!(!f
        .host
        .dashboard_events
        .lock()
        .unwrap()
        .iter()
        .any(|(name, _)| name == "usage-updated"));

    f.advance(61).await;
    let updated = select().await.unwrap();
    assert!(updated["desktopReadId"].as_u64().unwrap() > id);
    assert_eq!(f.net.take().len(), 2);
    let events = f.host.dashboard_events.lock().unwrap();
    for event in ["usage-updated", "activity-updated"] {
        assert!(events
            .iter()
            .any(|(name, payload)| name == event && payload["context"] == 42));
    }
}

#[tokio::test(start_paused = true)]
async fn prefetch_shares_both_legs_with_the_foreground_and_keys_only_activity_by_filters() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    let seven = UsageQuery::Days { days: 7 };
    *f.net.hold_query.lock().unwrap() = Some(seven.clone());
    f.app.panel_opened(today(), Default::default());
    settle().await;
    let calls = f.net.take();
    for days in [1, 7, 30, 90] {
        let query = UsageQuery::Days { days };
        assert!(calls.contains(&Call::Usage(query.clone())));
        assert!(calls.contains(&Call::Activity(query, Default::default())));
    }
    assert_eq!(calls.len(), 8);
    let read = tokio::spawn({
        let app = f.app.clone();
        let seven = seven.clone();
        async move { app.select_period(seven, Default::default()).await }
    });
    settle().await;
    assert!(!read.is_finished());
    assert!(f.net.take().is_empty());
    f.net.finish_read.notify_waiters();
    read.await.unwrap().unwrap();
    *f.net.hold_query.lock().unwrap() = None;
    for (sources, hostnames) in [
        (vec!["codex"], vec![]),
        (vec!["codex"], vec!["机器 A", "B"]),
    ] {
        let filters: ActivityFilters = serde_json::from_value(serde_json::json!({
            "sources": sources, "hostnames": hostnames
        }))
        .unwrap();
        f.app.change_filters(seven.clone(), filters.clone());
        settle().await;
        assert_eq!(
            f.net.take(),
            [Call::Activity(seven.clone(), filters.clone())]
        );
        f.advance(61).await;
        // Selecting a different model only changes the locally applied bucket filter.
        f.app.change_filters(seven.clone(), filters);
        settle().await;
        assert!(f.net.take().is_empty());
    }
}

#[tokio::test(start_paused = true)]
async fn failed_open_keeps_usage_and_debounces_without_prefetch_until_healthy() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.advance(61).await;
    *f.net.fail_query.lock().unwrap() = Some(today());
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert_eq!(
        f.net.take(),
        [
            Call::Usage(today()),
            Call::Activity(today(), Default::default())
        ]
    );
    assert!(f.app.cached_usage().is_some());
    *f.net.fail_query.lock().unwrap() = None;
    f.advance(59).await;
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert!(f.net.take().is_empty());
    f.advance(2).await;
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert_eq!(f.net.take().len(), 10);
}

#[tokio::test(start_paused = true)]
async fn activity_failure_preserves_current_usage_and_prefetches_shortcuts() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.advance(61).await;
    f.net.fail_activity.store(true, Ordering::SeqCst);
    f.app.panel_opened(today(), Default::default());
    settle().await;
    let calls = f.net.take();
    assert_eq!(calls.len(), 10);
    let shortcuts = [1, 7, 30, 90].map(|days| UsageQuery::Days { days });
    for query in std::iter::once(today()).chain(shortcuts) {
        assert!(calls.contains(&Call::Usage(query.clone())));
        assert!(calls.contains(&Call::Activity(query, Default::default())));
    }
    assert_eq!(f.app.cached_usage().unwrap().query, today());
    let events = f.host.dashboard_events.lock().unwrap();
    let (_, activity) = events
        .iter()
        .rev()
        .find(|(name, _)| name == "activity-updated")
        .unwrap();
    assert!(activity["data"].is_null());
}

#[tokio::test(start_paused = true)]
async fn successful_sync_refreshes_other_activity_filters_only_when_reselected() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    let filters = ActivityFilters {
        sources: ["codex".into()].into(),
        ..Default::default()
    };
    f.app.change_filters(today(), filters.clone());
    settle().await;
    assert_eq!(f.net.take(), [Call::Activity(today(), filters.clone())]);

    f.net.success.store(true, Ordering::SeqCst);
    commands::trigger_sync(f.app.clone());
    settle().await;
    assert_eq!(
        f.net.take(),
        [
            Call::Sync,
            Call::Usage(today()),
            Call::Activity(today(), filters.clone())
        ]
    );

    f.app.change_filters(today(), Default::default());
    settle().await;
    assert_eq!(f.net.take(), [Call::Activity(today(), Default::default())]);
    f.app.change_filters(today(), filters);
    settle().await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn custom_open_caps_extra_reads_and_reuses_other_shortcuts_for_five_minutes() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.advance(301).await;
    let custom = UsageQuery::Custom {
        from_iso: "2026-11-01T04:00:00.000Z".into(),
        to_iso: "2026-11-02T04:59:59.999Z".into(),
        tz: "America/New_York".into(),
    };
    let open = || f.app.panel_opened(custom.clone(), Default::default());
    open();
    settle().await;
    let first = f.net.take();
    assert_eq!(first.len(), 10);
    assert_eq!(
        first[..2],
        [
            Call::Usage(custom.clone()),
            Call::Activity(custom.clone(), Default::default())
        ]
    );
    let ninety = UsageQuery::Days { days: 90 };
    assert!(!first.contains(&Call::Usage(ninety.clone())));
    f.advance(61).await;
    open();
    settle().await;
    assert_eq!(
        f.net.take(),
        [
            Call::Usage(custom.clone()),
            Call::Activity(custom.clone(), Default::default()),
            Call::Usage(ninety.clone()),
            Call::Activity(ninety, Default::default())
        ]
    );
    f.advance(238).await;
    open();
    settle().await;
    assert_eq!(f.net.take().len(), 2);
    f.advance(61).await;
    open();
    settle().await;
    assert_eq!(f.net.take().len(), 10);
}

#[tokio::test(start_paused = true)]
async fn replacing_account_server_or_unlinking_drops_late_answers_and_queued_prefetch() {
    for change in ["key", "server", "unlink"] {
        let f = Fixture::new(false, true, vec![]);
        settle().await;
        f.net.take();
        f.advance(61).await;
        *f.net.hold_query.lock().unwrap() = Some(today());
        f.app.panel_opened(today(), Default::default());
        settle().await;
        assert_eq!(f.net.take().len(), 2);
        f.host.dashboard_events.lock().unwrap().clear();
        let config = &f.app.ctx().config;
        if change == "unlink" {
            commands::reset_config(f.app.clone()).unwrap();
        } else {
            let mut linked = config.load().unwrap();
            if change == "key" {
                linked.api_key = Some("new-fixture-key".into());
            } else {
                linked.api_url = Some("https://other.invalid".into());
            }
            config.save(&linked).unwrap();
        }
        f.net.finish_read.notify_waiters();
        settle().await;
        assert!(f.host.dashboard_events.lock().unwrap().is_empty());
        assert!(f.app.cached_usage().is_none());
        assert!(f.net.take().is_empty());
        if change == "unlink" {
            f.app.panel_opened(today(), Default::default());
            settle().await;
            assert!(f.net.take().is_empty());
        }
    }
}

#[tokio::test(start_paused = true)]
async fn linked_panel_preload_about_and_history_do_not_read_even_after_cache_expiry() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.advance(301).await;
    f.app.cached_usage();
    commands::get_cached_rate_limits(f.app.clone());
    commands::get_app_status(f.app.clone());
    commands::get_settings(f.app.clone());
    commands::get_update_info(f.app.clone());
    commands::get_sync_history(f.app.clone());
    settle().await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn midnight_invalidates_today_and_rolling_day_inside_both_cache_intervals() {
    use chrono::{Local, NaiveDate, SecondsFormat, TimeZone};
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    let day = NaiveDate::from_ymd_opt(2026, 11, 28).unwrap();
    let midnight = Local
        .from_local_datetime(&day.and_hms_opt(0, 0, 0).unwrap())
        .earliest()
        .unwrap();
    let next = Local
        .from_local_datetime(&day.succ_opt().unwrap().and_hms_opt(0, 0, 0).unwrap())
        .earliest()
        .unwrap();
    f.net
        .wall_ms
        .store((next.timestamp_millis() - 1000) as u64, Ordering::SeqCst);
    let from = |start: chrono::DateTime<Local>| UsageQuery::From {
        from_iso: start.to_utc().to_rfc3339_opts(SecondsFormat::Millis, true),
    };
    f.app.panel_opened(from(midnight), Default::default());
    settle().await;
    f.net.take();
    f.advance(2).await;
    assert!(f.app.cached_usage().is_none());
    f.app.panel_opened(from(next), Default::default());
    settle().await;
    let calls = f.net.take();
    assert_eq!(calls.len(), 4);
    for q in [from(next), UsageQuery::Days { days: 1 }] {
        assert!(calls.contains(&Call::Usage(q.clone())));
        assert!(calls.contains(&Call::Activity(q, Default::default())));
    }
}

#[tokio::test(start_paused = true)]
async fn completed_codex_quota_is_visible_while_the_reader_still_owes_claude() {
    use RateLimitProvider::{ClaudeCode, Codex};
    let f = Fixture::new(false, false, vec![Codex, ClaudeCode]);
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    *f.net.slow_quota.lock().unwrap() = Some(ClaudeCode);
    settle().await;

    let current = serde_json::to_value(commands::get_cached_rate_limits(f.app.clone())).unwrap();
    assert_eq!(f.host.quota_events.lock().unwrap().last(), Some(&current));
    assert_eq!(current["refreshing"], true);
    assert_eq!(current["providers"], serde_json::json!(["claudeCode"]));
    assert!(current["snapshots"][1].get("fiveHour").is_none());
    assert_eq!(current["snapshots"][0]["fiveHour"]["utilization"], 23.0);

    // An early publication must not make the next panel open refresh Codex early.
    f.advance(65).await;
    f.net.hold_quotas.store(false, Ordering::SeqCst);
    f.net.finish_quotas.notify_one();
    settle().await;
    let events = f.host.quota_events.lock().unwrap().clone();
    let finished = events.last().unwrap();
    assert_eq!(finished["refreshing"], false);
    assert_eq!(finished["snapshots"][1]["fiveHour"]["utilization"], 23.0);
    f.net.take();
    commands::get_rate_limits(f.app.clone(), false).await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn closing_cursor_while_codex_is_reading_omits_it_from_the_cli_batch() {
    use RateLimitProvider::Codex;
    let f = Fixture::new(false, false, vec![Codex, Cursor, Grok]);
    settle().await;
    f.net.take();
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    *f.net.slow_quota.lock().unwrap() = Some(Codex);
    let round = tokio::spawn(commands::get_rate_limits(f.app.clone(), true));
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Codex])]);
    let disable = tokio::spawn(commands::set_quota_product_selected(f.app.clone(), Cursor, false));
    settle().await;
    assert!(disable.is_finished());
    let remaining = disable.await.unwrap().unwrap();
    assert_eq!(remaining.iter().map(|row| row.provider).collect::<Vec<_>>(), [Codex, Grok]);
    f.net.finish_quotas.notify_one();
    round.await.unwrap();
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Grok])]);
}

#[tokio::test(start_paused = true)]
async fn enabling_during_a_round_waits_and_reads_only_the_new_card() {
    use RateLimitProvider::Codex;
    let f = Fixture::new(false, false, vec![Codex, Grok]);
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    *f.net.slow_quota.lock().unwrap() = Some(Codex);
    settle().await;
    assert!(f.net.take().contains(&Call::Quotas(vec![Codex])));
    let enable = tokio::spawn(commands::set_quota_product_selected(f.app.clone(), Cursor, true));
    settle().await;
    assert!(f.net.take().is_empty());
    f.net.finish_quotas.notify_one();
    enable.await.unwrap().unwrap();
    assert_eq!(f.net.take(), [Call::Quotas(vec![Grok]), Call::Quotas(vec![Cursor])]);

    f.advance(301).await;
    commands::set_quota_product_selected(f.app.clone(), Cursor, false).await.unwrap();
    settle().await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn reopening_an_in_flight_card_discards_its_old_answer_and_reads_it_once() {
    let f = Fixture::new(false, false, vec![Cursor, Grok]);
    settle().await;
    f.net.take();
    f.advance(61).await;
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    let reading = tokio::spawn(commands::get_rate_limits(f.app.clone(), false));
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
    commands::set_quota_product_selected(f.app.clone(), Cursor, false).await.unwrap();
    let cache = serde_json::to_value(commands::get_cached_rate_limits(f.app.clone())).unwrap();
    assert_eq!(cache["refreshing"], true);
    assert_eq!(cache["providers"], serde_json::json!(["cursor"]));
    let reopen = tokio::spawn(commands::set_quota_product_selected(f.app.clone(), Cursor, true));
    settle().await;
    f.net.hold_quotas.store(false, Ordering::SeqCst);
    f.net.finish_quotas.notify_one();
    let first = reading.await.unwrap();
    assert!(first.iter().find(|q| q.provider == Cursor).unwrap().five_hour.is_none());
    let next = reopen.await.unwrap().unwrap();
    assert!(next.iter().find(|q| q.provider == Cursor).unwrap().five_hour.is_some());
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
}

#[tokio::test(start_paused = true)]
async fn refresh_events_name_only_the_products_due_in_this_read() {
    let f = Fixture::new(false, false, vec![Cursor, Grok]);
    settle().await;
    f.host.quota_events.lock().unwrap().clear();
    // Cursor's one-minute cache expires while Grok's five-minute cache is fresh.
    f.advance(61).await;
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    let read = tokio::spawn(commands::get_rate_limits(f.app.clone(), false));
    settle().await;
    let current = serde_json::to_value(commands::get_cached_rate_limits(f.app.clone())).unwrap();
    assert_eq!(current["providers"], serde_json::json!(["cursor"]));
    assert_eq!(current["refreshing"], true);
    f.net.finish_quotas.notify_one();
    read.await.unwrap();
    settle().await;
    let events = f.host.quota_events.lock().unwrap();
    assert_eq!(events.len(), 2);
    assert_eq!(events[0], current);
    assert_eq!(events[0].get("scope"), Some(&Value::Null));
    assert_eq!(events[1].get("scope"), Some(&Value::Null));
    assert_eq!(events[1]["providers"], current["providers"]);
    assert_eq!(events[1]["refreshing"], false);
    assert_eq!(events[1]["snapshots"].as_array().unwrap().len(), 2);
}

#[tokio::test]
async fn initialization_and_task_shutdown_do_not_wait_for_hook_retirement() {
    let (started, ready) = tokio::sync::oneshot::channel();
    let (release, wait) = std::sync::mpsc::channel();
    let (finished, outcome) = tokio::sync::oneshot::channel();
    let f = Fixture::with_retirement(false, false, vec![], false, move |_| {
        started.send(()).unwrap();
        let after_return = wait.recv_timeout(Duration::from_secs(2)).is_ok();
        finished.send(after_return).unwrap();
    });
    ready.await.unwrap();
    let mut tasks = f.app.0.tasks.lock().unwrap().take().unwrap();
    tasks.shutdown().await;
    let _ = release.send(());
    assert!(outcome.await.unwrap());
}

#[tokio::test(start_paused = true)]
async fn autostart_blocks_every_reader_and_manual_sync_but_not_updates() {
    let f = Fixture::new(true, true, vec![Cursor]);
    let app = &f.app;
    assert!(!app.ctx().launch_network_ready());
    commands::trigger_sync(app.clone());
    app.panel_opened(today(), Default::default());
    app.settings_shown();
    commands::update_setting(app.clone(), Setting::ShowCostInTray(false)).unwrap();
    let doctor = tokio::spawn(commands::collect_diagnostics(app.clone()));
    let quota = tokio::spawn(commands::get_rate_limits(app.clone(), false));
    let detail = tokio::spawn(commands::refresh_quota(app.clone(), Cursor));
    let usage = tokio::spawn(commands::fetch_usage(app.clone(), today()));
    f.advance(90).await;
    let calls = f.net.take();
    assert!(calls.contains(&Call::Proxy));
    assert_eq!(
        calls.contains(&Call::Update(UpdateChannel::Stable)),
        updater::available()
    );
    assert!(calls
        .iter()
        .all(|c| matches!(c, Call::Proxy | Call::Update(_))));
    assert!(!doctor.is_finished() && !quota.is_finished() && !detail.is_finished() && !usage.is_finished());
    f.net.proxy.notify_one();
    doctor.await.unwrap();
    quota.await.unwrap();
    assert_eq!(detail.await.unwrap()[0].status, RateLimitStatus::Ok);
    usage.await.unwrap().unwrap();
    settle().await;
    let calls = f.net.take();
    assert!(
        calls.contains(&Call::Sync)
            && calls.contains(&Call::Support)
            && calls.contains(&Call::Diagnostics)
    );
    assert_eq!(
        calls.iter().filter(|c| matches!(c, Call::Usage(_))).count(),
        5
    );
    assert_eq!(
        calls
            .iter()
            .filter(|c| matches!(c, Call::Quotas(_)))
            .count(),
        1
    );
}

#[tokio::test(start_paused = true)]
async fn classic_reads_only_selected_usage_at_start_open_selection_and_sync() {
    let f = Fixture::with_retirement(false, true, vec![], true, |_| {});
    let rolling = UsageQuery::Days { days: 1 };
    let week = UsageQuery::Days { days: 7 };
    settle().await;
    let startup: Vec<_> = f.net.take().into_iter()
        .filter(|c| matches!(c, Call::Usage(_) | Call::Activity(..)))
        .collect();
    assert_eq!(startup, [Call::Usage(rolling.clone())]);
    f.advance(61).await;
    f.app.panel_opened_for_host(rolling.clone(), Default::default(), Some(1), true);
    settle().await;
    assert_eq!(f.net.take(), [Call::Usage(rolling)]);
    f.advance(5 * 60).await;
    assert!(f.net.take().is_empty());
    f.app.select_period_for_host(week.clone(), Default::default(), None, Some(1), true)
        .await.unwrap();
    assert_eq!(f.net.take(), [Call::Usage(week.clone())]);
    f.app.change_filters(week.clone(), ActivityFilters {
        sources: ["codex".into()].into(), ..Default::default()
    });
    settle().await;
    assert!(f.net.take().is_empty());
    f.net.success.store(true, Ordering::SeqCst);
    commands::trigger_sync(f.app.clone());
    settle().await;
    assert_eq!(f.net.take(), [Call::Sync, Call::Usage(week)]);
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert!(f.net.take().contains(&Call::Activity(today(), Default::default())));
}

#[tokio::test(start_paused = true)]
async fn startup_reads_once_and_only_panel_opening_checks_product_intervals() {
    let f = Fixture::new(false, true, vec![Cursor, Grok]);
    settle().await;
    let mut calls = f.net.take();
    calls.retain(|c| !matches!(c, Call::Update(_)));
    assert_eq!(calls.len(), 4);
    assert!(calls.contains(&Call::Sync) && calls.contains(&Call::Usage(today())));
    assert!(calls.contains(&Call::Quotas(vec![Cursor, Grok])));
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert_eq!(f.net.take().len(), 8);
    f.advance(61).await;
    assert!(f.net.take().is_empty());
    f.app.panel_opened(today(), Default::default());
    settle().await;
    let calls = f.net.take();
    assert_eq!(calls.len(), 3);
    assert!(calls.contains(&Call::Usage(today())) && calls.contains(&Call::Quotas(vec![Cursor])));
    f.advance(1738).await;
    assert!(f.net.take().is_empty());
    f.advance(1).await;
    assert_eq!(f.net.take(), [Call::Sync]);
    f.app.panel_opened(today(), Default::default());
    settle().await;
    assert!(f.net.take().contains(&Call::Quotas(vec![Cursor, Grok])));
}

#[tokio::test(start_paused = true)]
async fn resume_after_a_missed_interval_syncs_once_at_the_next_heartbeat() {
    let f = Fixture::new(false, true, vec![Cursor]);
    f.net.success.store(true, Ordering::SeqCst);
    settle().await;
    f.app.panel_opened(today(), Default::default());
    settle().await;
    f.net.take();
    // During Windows sleep the wall clock advances while the timer does not.
    f.net.wall_ms.fetch_add(3_600_000, Ordering::SeqCst);
    f.advance(15).await;
    assert_eq!(
        f.net.take(),
        [
            Call::Sync,
            Call::Usage(today()),
            Call::Activity(today(), Default::default())
        ]
    );
    f.advance(15).await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn clicks_during_startup_join_the_read_without_another_round() {
    let f = Fixture::new(false, false, vec![Cursor]);
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    settle().await;
    assert!(f.net.take().contains(&Call::Quotas(vec![Cursor])));
    let first = tokio::spawn(commands::get_rate_limits(f.app.clone(), true));
    let second = tokio::spawn(commands::refresh_quota(f.app.clone(), Cursor));
    settle().await;
    assert!(f.net.take().is_empty());
    f.net.finish_quotas.notify_one();
    settle().await;
    assert!(f.net.take().is_empty(), "a click queued a second read");
    for waiter in [first, second] {
        assert_eq!(waiter.await.unwrap()[0].provider, Cursor);
    }
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn detail_reads_only_its_provider_and_overview_still_reads_all() {
    let f = Fixture::new(false, false, vec![Cursor, Grok]);
    settle().await;
    f.net.take();
    f.host.quota_events.lock().unwrap().clear();
    let cursor_time = || f.app.ctx().rate_limits.lock().unwrap().snapshots[&Cursor].1;
    let before = cursor_time();
    f.advance(301).await;
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    let detail = tokio::spawn(commands::refresh_quota(f.app.clone(), Grok));
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Grok])]);
    let current = serde_json::to_value(commands::get_cached_rate_limits(f.app.clone())).unwrap();
    let other = tokio::spawn(commands::refresh_quota(f.app.clone(), Cursor));
    let all = tokio::spawn(commands::get_rate_limits(f.app.clone(), true));
    f.app.panel_opened(today(), Default::default());
    settle().await;
    f.net.hold_quotas.store(false, Ordering::SeqCst);
    f.net.finish_quotas.notify_one();
    for waiter in [detail, other, all] {
        assert_eq!(waiter.await.unwrap().len(), 2);
    }
    assert_eq!(before, cursor_time());
    assert!(f.net.take().is_empty());
    // A stale detail for a disabled provider also leaves every reader alone.
    commands::refresh_quota(f.app.clone(), RateLimitProvider::Codex).await;
    assert!(f.net.take().is_empty());
    commands::get_rate_limits(f.app.clone(), true).await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor, Grok])]);
    settle().await;
    let events = f.host.quota_events.lock().unwrap();
    assert_eq!(events.len(), 4);
    assert_eq!(events[0], current);
    for (pair, (scope, providers)) in events.chunks_exact(2).zip([
        (serde_json::json!("grok"), serde_json::json!(["grok"])),
        (Value::Null, serde_json::json!(["cursor", "grok"])),
    ]) {
        for (event, refreshing) in pair.iter().zip([true, false]) {
            assert_eq!(event.get("scope"), Some(&scope));
            assert_eq!(event["providers"], providers);
            assert_eq!(event["refreshing"], refreshing);
            assert_eq!(event["snapshots"].as_array().unwrap().len(), 2);
        }
    }
}

#[tokio::test(start_paused = true)]
async fn the_selected_period_answers_while_the_scheduled_cli_sync_is_pending() {
    let f = Fixture::new(false, true, vec![]);
    f.net.hold_sync.store(true, Ordering::SeqCst);
    settle().await;
    assert!(f.net.take().contains(&Call::Sync));
    let week = UsageQuery::Days { days: 7 };
    let filters = ActivityFilters {
        sources: ["codex".into()].into(),
        hostnames: ["demo".into()].into(),
    };
    let app = f.app.clone();
    let query = week.clone();
    let scope = filters.clone();
    let read = tokio::spawn(async move { app.select_period(query, scope).await });
    settle().await;
    assert!(read.is_finished());
    assert!(read.await.unwrap().unwrap()["buckets"].is_array());
    assert_eq!(f.net.take(), [Call::Usage(week.clone()), Call::Activity(week, filters)]);
    assert_eq!(commands::get_sync_state(f.app.clone()).status, crate::SyncStatus::Syncing);
    f.net.finish_sync.notify_one();
}

#[tokio::test(start_paused = true)]
async fn success_rereads_usage_only_and_survives_restart_until_reset() {
    let f = Fixture::new(false, true, vec![Cursor]);
    settle().await;
    f.net.take();
    assert!(f.reload().sync_state.lock().unwrap().last_sync_at.is_none());
    f.net.success.store(true, Ordering::SeqCst);
    commands::trigger_sync(f.app.clone());
    settle().await;
    assert_eq!(
        f.net.take(),
        [
            Call::Sync,
            Call::Usage(today()),
            Call::Activity(today(), Default::default())
        ]
    );
    let last = commands::get_sync_state(f.app.clone())
        .last_sync_at
        .unwrap();
    assert_eq!(
        f.reload().sync_state.lock().unwrap().last_sync_at,
        Some(last)
    );
    assert_eq!(commands::get_sync_history(f.app.clone()).len(), 2);
    commands::reset_config(f.app.clone()).unwrap();
    assert_eq!(f.reload().sync_state.lock().unwrap().last_sync_at, None);
    assert!(commands::get_sync_history(f.app.clone()).is_empty());
    assert!(f.app.cached_usage().is_none());
    f.advance(1800).await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
async fn manual_sync_across_a_scheduled_tick_does_not_queue_another_upload() {
    let f = Fixture::new(false, true, vec![]);
    settle().await;
    f.net.take();
    f.advance(1799).await;
    f.net.hold_sync.store(true, Ordering::SeqCst);
    f.net.success.store(true, Ordering::SeqCst);
    commands::trigger_sync(f.app.clone());
    settle().await;
    assert_eq!(f.net.take(), [Call::Sync]);
    f.advance(1).await;
    f.net.hold_sync.store(false, Ordering::SeqCst);
    f.net.finish_sync.notify_one();
    settle().await;
    f.advance(15).await;
    assert_eq!(
        f.net.take(),
        [
            Call::Usage(today()),
            Call::Activity(today(), Default::default())
        ]
    );
}

#[tokio::test(start_paused = true)]
async fn display_patches_do_not_read_even_when_selected_quotas_are_stale() {
    let f = Fixture::new(false, false, vec![Cursor]);
    settle().await;
    f.net.take();
    f.advance(61).await;
    commands::update_setting(
        f.app.clone(),
        Setting::QuotaProductOrder(vec![Grok, Cursor, Grok]),
    )
    .unwrap();
    commands::update_setting(f.app.clone(), Setting::QuotaSelectedTabId(Some(Cursor))).unwrap();
    commands::update_setting(
        f.app.clone(),
        Setting::RecentUsageMetric(crate::state::RecentUsageMetric::Token),
    )
    .unwrap();
    settle().await;
    assert!(f.net.take().is_empty());
    commands::update_setting(f.app.clone(), Setting::ShowCostInTray(false)).unwrap();
    commands::update_setting(f.app.clone(), Setting::ShowTokensInTray(true)).unwrap();
    settle().await;
    assert!(f.net.take().is_empty());
    let saved = f.reload().settings.into_inner().unwrap();
    assert!(!saved.show_cost_in_tray);
    assert!(saved.show_tokens_in_tray);
    assert_eq!(saved.quota_product_order, [Grok, Cursor]);
    assert_eq!(saved.quota_selected_tab_id, Some(Cursor));
    assert_eq!(saved.recent_usage_metric, crate::state::RecentUsageMetric::Token);
}

#[tokio::test(start_paused = true)]
async fn recent_usage_metric_defaults_for_legacy_settings_and_survives_restart() {
    let f = Fixture::new(false, false, vec![]);
    let dir = &f.app.options().roaming_config;
    std::fs::create_dir_all(dir).unwrap();
    std::fs::write(
        dir.join("settings.json"),
        r#"{"quotaSelectionInitialized":true,"showTokensInTray":true}"#,
    )
    .unwrap();
    let mut app = f.restart(&f.app);
    let read = |app| serde_json::to_value(commands::get_settings(app)).unwrap();
    assert_eq!(read(app.clone())["recentUsageMetric"], "cost");
    for metric in ["token", "activeTime", "cost"] {
        let change = serde_json::from_value(serde_json::json!({"recentUsageMetric": metric}))
            .unwrap();
        commands::update_setting(app.clone(), change).unwrap();
        app = f.restart(&app);
        let settings = read(app.clone());
        assert_eq!(settings["recentUsageMetric"], metric);
        assert_eq!(settings["showTokensInTray"], true);
    }
}

#[tokio::test(start_paused = true)]
async fn changed_egress_selection_and_cursor_login_refresh_selected_cards() {
    let f = Fixture::new(false, false, vec![Cursor]);
    settle().await;
    f.net.take();
    f.advance(61).await;
    commands::update_setting(f.app.clone(), Setting::EgressMode(crate::EgressMode::Pause)).unwrap();
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
    f.advance(61).await;
    commands::update_setting(f.app.clone(), Setting::EgressMode(crate::EgressMode::Pause)).unwrap();
    settle().await;
    assert!(f.net.take().is_empty());
    cursor_login::after_change(
        &f.app,
        LoginStatus {
            state: LoginState::SignedOut,
            email: None,
            error: None,
            supported: Some(true),
        },
    );
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
    commands::set_quota_product_selected(f.app.clone(), Grok, true)
        .await
        .unwrap();
    assert_eq!(f.net.take(), [Call::Quotas(vec![Grok])]);
    commands::get_rate_limits(f.app.clone(), true).await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor, Grok])]);
}

#[tokio::test(start_paused = true)]
async fn cursor_sign_in_ending_during_its_detail_read_does_not_read_another_stale_card() {
    let f = Fixture::new(false, false, vec![Cursor, Grok]);
    settle().await;
    f.net.take();
    f.advance(301).await;
    f.net.hold_quotas.store(true, Ordering::SeqCst);
    let read = tokio::spawn(commands::refresh_quota(f.app.clone(), Cursor));
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
    cursor_login::after_change(&f.app, LoginStatus {
        state: LoginState::Expired,
        email: None,
        error: None,
        supported: Some(true),
    });
    f.net.hold_quotas.store(false, Ordering::SeqCst);
    f.net.finish_quotas.notify_one();
    read.await.unwrap();
    settle().await;
    assert_eq!(f.net.take(), [Call::Quotas(vec![Cursor])]);
}

#[tokio::test(start_paused = true)]
async fn quota_display_mode_is_local_and_survives_restart() {
    let f = Fixture::new(false, true, vec![Cursor]);
    settle().await;
    f.net.take();
    let settings = || serde_json::to_value(commands::get_settings(f.app.clone())).unwrap();
    assert_eq!(settings()["quotaDisplayMode"], "used");
    let change =
        serde_json::from_value(serde_json::json!({"quotaDisplayMode":"remaining"})).unwrap();
    commands::update_setting(f.app.clone(), change).unwrap();
    assert_eq!(settings()["quotaDisplayMode"], "remaining");
    assert_eq!(
        f.reload().settings.lock().unwrap().quota_display_mode,
        crate::state::QuotaDisplayMode::Remaining
    );
    settle().await;
    assert!(f.net.take().is_empty());
}

#[tokio::test(start_paused = true)]
#[cfg(not(feature = "external-test-diagnostics"))]
async fn disabling_background_updates_survives_switching_channels_and_restart() {
    let f = Fixture::new(false, false, vec![]);
    settle().await;
    assert_eq!(f.net.take(), [Call::Update(UpdateChannel::Stable)]);
    for change in [
        serde_json::json!({"autoCheckUpdates":false}),
        serde_json::json!({"updateChannel":"preview"}),
    ] {
        commands::update_setting(f.app.clone(), serde_json::from_value(change).unwrap()).unwrap();
    }
    f.advance(86400).await;
    assert!(f.net.take().is_empty());
    // The rollback app rewrites its own file. Neither preference is lost.
    let old = br#"{"quotaSelectionInitialized":true,"showCostInTray":false}"#;
    std::fs::write(f.dir.path().join("roaming/settings.json"), old).unwrap();
    let restarted = f.restart(&f.app);
    settle().await;
    f.advance(86400).await;
    assert!(f.net.take().is_empty());
    let settings = serde_json::to_value(commands::get_settings(restarted.clone())).unwrap();
    assert_eq!(settings["updateChannel"], "preview");
    assert_eq!(settings["autoCheckUpdates"], false);
    commands::check_for_update(restarted.clone()).await.unwrap();
    assert_eq!(f.net.take(), [Call::Update(UpdateChannel::Preview)]);
    commands::update_setting(restarted.clone(), Setting::AutoCheckUpdates(true)).unwrap();
    assert_eq!(
        std::fs::read(f.dir.path().join("roaming/settings.json")).unwrap(),
        old
    );
    let reopened = f.restart(&restarted);
    settle().await;
    assert_eq!(f.net.take(), [Call::Update(UpdateChannel::Preview)]);
    commands::get_settings(reopened.clone());
    commands::get_update_info(reopened);
    f.advance(86399).await;
    assert!(f.net.take().is_empty());
    f.advance(1).await;
    assert_eq!(f.net.take(), [Call::Update(UpdateChannel::Preview)]);
}

#[cfg(not(feature = "external-test-diagnostics"))]
#[tokio::test(start_paused = true)]
async fn switching_discards_offer_and_late_response_even_after_switching_back() {
    let f = Fixture::new(false, false, vec![]);
    settle().await;
    let switch =
        |channel| commands::update_setting(f.app.clone(), Setting::UpdateChannel(channel)).unwrap();
    switch(UpdateChannel::Preview);
    *f.net.update_offer.lock().unwrap() = Some(UpdateInfo {
        version: "0.8.2".into(),
        url: "https://example.invalid/preview.exe".into(),
        notes: None,
        sha256: None,
    });
    commands::check_for_update(f.app.clone())
        .await
        .unwrap()
        .unwrap();
    f.net.hold_update.store(true, Ordering::SeqCst);
    let late = tokio::spawn(commands::check_for_update(f.app.clone()));
    settle().await;
    assert!(commands::get_update_info(f.app.clone()).is_some());
    switch(UpdateChannel::Stable);
    assert_eq!(
        commands::install_update(f.app.clone()).await.unwrap_err(),
        "没有可安装的更新"
    );
    switch(UpdateChannel::Preview);
    f.net.finish_update.notify_one();
    assert!(late.await.unwrap().unwrap().is_none());
    assert!(commands::get_update_info(f.app.clone()).is_none());
    settle().await;
    assert_eq!(
        *f.host.update_events.lock().unwrap(),
        [
            "update-cleared",
            "update-available",
            "update-cleared",
            "update-cleared"
        ]
    );
    assert_eq!(
        f.net.take(),
        [
            Call::Update(UpdateChannel::Stable),
            Call::Update(UpdateChannel::Preview),
            Call::Update(UpdateChannel::Preview)
        ]
    );
}

#[tokio::test(start_paused = true)]
#[cfg(not(feature = "external-test-diagnostics"))]
async fn install_owns_its_channel_until_failure_then_user_can_switch() {
    let f = Fixture::new(false, false, vec![]);
    settle().await;
    f.app.ctx().launch_network.send_replace(false);
    let offer = UpdateInfo {
        version: "0.8.2".into(),
        url: "https://example.invalid/unused".into(),
        notes: None,
        sha256: None,
    };
    f.app.ctx().updates.lock().unwrap().offer = Some(offer);
    let install = tokio::spawn(commands::install_update(f.app.clone()));
    settle().await;
    let switch = || {
        commands::update_setting(
            f.app.clone(),
            Setting::UpdateChannel(UpdateChannel::Preview),
        )
    };
    assert!(switch().is_err());
    assert!(commands::get_update_info(f.app.clone()).is_some());
    f.app.ctx().launch_network.send_replace(true);
    assert!(install.await.unwrap().is_err());
    switch().unwrap();
    assert!(commands::get_update_info(f.app.clone()).is_none());
}

#[tokio::test(start_paused = true)]
async fn legacy_install_defaults_to_stable_and_external_build_cannot_enable_updates() {
    let f = Fixture::new(false, false, vec![]);
    let dir = &f.app.options().roaming_config;
    std::fs::create_dir_all(dir).unwrap();
    std::fs::write(
        dir.join("settings.json"),
        r#"{"showTokensInTray":true,"codexRateLimitEnabled":false}"#,
    )
    .unwrap();
    let mut app = f.restart(&f.app);
    let read = serde_json::to_value(commands::get_settings(app.clone())).unwrap();
    assert_eq!(read["showTokensInTray"], true);
    assert_eq!(read["updateChannel"], "stable");
    assert_eq!(read["autoCheckUpdates"], true);
    if !updater::available() {
        for channel in ["stable", "preview"] {
            std::fs::write(
                dir.join("update-preferences.json"),
                serde_json::json!({"updateChannel":channel}).to_string(),
            )
            .unwrap();
            app = f.restart(&app);
            assert!(
                commands::update_setting(app.clone(), Setting::AutoCheckUpdates(true)).is_err()
            );
            assert!(commands::update_setting(
                app.clone(),
                Setting::UpdateChannel(UpdateChannel::Preview)
            )
            .is_err());
            let disabled = "外测版不检查或安装正式版更新";
            assert_eq!(commands::check_for_update(app.clone()).await.unwrap_err(), disabled);
            assert_eq!(commands::install_update(app.clone()).await.unwrap_err(), disabled);
            f.advance(86400).await;
            assert!(f.net.take().is_empty());
        }
    }
}

#[tokio::test(start_paused = true)]
async fn preloading_panels_about_history_and_settings_snapshots_are_offline() {
    let f = Fixture::new(true, false, vec![]);
    settle().await;
    let updates: Vec<_> = updater::available()
        .then_some(Call::Update(UpdateChannel::Stable))
        .into_iter()
        .collect();
    assert_eq!(f.net.take(), updates);
    assert!(f.app.ctx().launch_network_ready());
    commands::get_cached_rate_limits(f.app.clone());
    f.app.cached_usage();
    commands::get_settings(f.app.clone());
    commands::get_update_info(f.app.clone());
    commands::get_sync_history(f.app.clone());
    commands::get_sync_state(f.app.clone());
    f.advance(86399).await;
    assert!(f.net.take().is_empty());
    f.advance(1).await;
    assert_eq!(f.net.take(), updates);
    assert_eq!(
        commands::check_for_update(f.app.clone()).await.is_ok(),
        updater::available()
    );
    assert_eq!(f.net.take(), updates);
    f.app.settings_shown();
    settle().await;
    assert_eq!(f.net.take(), [Call::Support]);
    assert_eq!(
        commands::collect_diagnostics(f.app.clone()).await,
        "synthetic report"
    );
    assert_eq!(f.net.take(), [Call::Diagnostics]);
}
