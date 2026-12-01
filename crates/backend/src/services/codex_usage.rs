//! Live Codex quota reader. The session JSONL reader remains the offline fallback.

mod cache;
pub(crate) use cache::SnapshotCache;

use reqwest::{Client, StatusCode, Url};
use serde_json::Value;
use std::future::Future;
use std::path::{Path, PathBuf};
use std::time::Duration;
use vibe_core::{
    ProviderRateLimit, RateLimitEmptyReason, RateLimitLiveFailure, RateLimitProvider,
    RateLimitSource, RateLimitStatus, RateLimitWindow,
};

const DEFAULT_BASE: &str = "https://chatgpt.com/backend-api";
const MAX_ATTEMPTS: usize = 3;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FetchError {
    NotLoggedIn,
    Unauthorized,
    /// The request (after retries) ran out of time.
    TimedOut,
    /// The request (after retries) could not reach the endpoint.
    Unreachable,
    /// Any status other than 200 / 401; only the number is kept, never the body.
    HttpStatus(u16),
    BadResponse,
    /// Not sent: the route is direct and the egress check said no
    /// (`egress_check`). An empty card shows the reason, with no retry.
    Paused(crate::egress_check::Pause),
}

impl FetchError {
    fn status(self) -> RateLimitStatus {
        match self {
            Self::NotLoggedIn | Self::Paused(_) => RateLimitStatus::NoData,
            Self::Unauthorized => RateLimitStatus::Unauthorized,
            Self::TimedOut | Self::Unreachable | Self::HttpStatus(_) | Self::BadResponse => {
                RateLimitStatus::RetryableError
            }
        }
    }

    /// The card's fixed reason (codes shared with macOS `LiveFailure`).
    pub fn live_failure(self) -> RateLimitLiveFailure {
        match self {
            Self::NotLoggedIn => RateLimitLiveFailure::CredentialsNotFound,
            Self::Unauthorized => RateLimitLiveFailure::CredentialsRejected,
            Self::TimedOut => RateLimitLiveFailure::EndpointTimedOut,
            Self::Unreachable => RateLimitLiveFailure::EndpointUnreachable,
            Self::HttpStatus(status) => RateLimitLiveFailure::EndpointHttpStatus { status: Some(status) },
            Self::BadResponse => RateLimitLiveFailure::EndpointUnrecognized,
            Self::Paused(pause) => pause.live_failure(),
        }
    }

    /// reqwest failures split only into "timed out" and "could not connect";
    /// the error's own description is not kept.
    fn transport(error: &reqwest::Error) -> Self {
        if error.is_timeout() {
            Self::TimedOut
        } else {
            Self::Unreachable
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
struct AuthInfo {
    access_token: String,
    account_id: Option<String>,
}

pub(super) async fn read(
    http: &Client,
    egress: crate::egress_check::Settings,
    cache: &SnapshotCache,
    pending: impl Fn() -> bool,
) -> ProviderRateLimit {
    let pending = &pending;
    read_from(codex_home(), cache, pending, |url, auth| async move {
        send(http, &url, &auth, egress, pending).await
    })
    .await
}

async fn read_from<F: Future<Output = Result<Option<(StatusCode, Value)>, FetchError>>>(
    home: PathBuf,
    cache: &SnapshotCache,
    pending: impl Fn() -> bool,
    mut send_request: impl FnMut(Url, AuthInfo) -> F,
) -> ProviderRateLimit {
    let mut attempted_scope = None;
    let live = fetch(&home, |url, auth| {
        attempted_scope = cache::scope(&auth, &url);
        send_request(url, auth)
    })
    .await;
    match live {
        Ok(Some(snapshot)) if pending() => {
            if let Some(scope) = attempted_scope {
                cache.record(scope, &snapshot);
            }
            snapshot
        }
        Ok(_) => ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::NoData),
        Err(error) => {
            let log_home = home.clone();
            let mut fallback = tokio::task::spawn_blocking(move || {
                vibe_core::rate_limit::codex::read_from_home(&log_home, now_epoch())
            })
            .await
            .unwrap_or_else(|_| {
                ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::NoData)
            });
            if error.status() == RateLimitStatus::RetryableError {
                if let Some(cached) = attempted_scope
                    .and_then(|scope| cache.current(&home, now_epoch(), Some(&scope)))
                {
                    if fallback.status != RateLimitStatus::Ok
                        || fallback.data_as_of <= cached.data_as_of
                    {
                        fallback = cached;
                    }
                }
            }
            after_live_failure(error, fallback)
        }
    }
}

async fn fetch<F: Future<Output = Result<Option<(StatusCode, Value)>, FetchError>>>(
    home: &Path,
    mut send_request: impl FnMut(Url, AuthInfo) -> F,
) -> Result<Option<ProviderRateLimit>, FetchError> {
    let auth = load_auth(home).ok_or(FetchError::NotLoggedIn)?;
    let endpoint = usage_url_from_home(home).ok_or(FetchError::BadResponse)?;
    let mut response = send_request(endpoint, auth.clone()).await?;

    if matches!(response, Some((StatusCode::UNAUTHORIZED, _))) {
        if let Some(fresh) = load_auth(home).filter(|fresh| fresh != &auth) {
            let endpoint = usage_url_from_home(home).ok_or(FetchError::BadResponse)?;
            response = send_request(endpoint, fresh).await?;
        }
    }
    let Some((status, body)) = response else {
        return Ok(None);
    };
    if status == StatusCode::UNAUTHORIZED {
        return Err(FetchError::Unauthorized);
    }
    if status != StatusCode::OK {
        return Err(FetchError::HttpStatus(status.as_u16()));
    }
    parse_usage_response(&body, now_epoch())
        .map(Some)
        .ok_or(FetchError::BadResponse)
}

/// Keep the fallback's numbers and provenance alongside the live failure.
pub fn after_live_failure(error: FetchError, fallback: ProviderRateLimit) -> ProviderRateLimit {
    if fallback.status != RateLimitStatus::NoData {
        let mut snapshot = fallback;
        snapshot.live_failure = Some(error.live_failure());
        return snapshot;
    }
    ProviderRateLimit::failed(
        RateLimitProvider::Codex,
        error.status(),
        Some(RateLimitSource::Live),
        error.live_failure(),
    )
}

async fn send(
    http: &Client,
    endpoint: &Url,
    auth: &AuthInfo,
    egress: crate::egress_check::Settings,
    pending: &impl Fn() -> bool,
) -> Result<Option<(StatusCode, Value)>, FetchError> {
    for attempt in 0..MAX_ATTEMPTS {
        if attempt > 0 {
            tokio::time::sleep(Duration::from_millis(500 << (attempt - 1))).await;
        }
        if !pending() { return Ok(None); }
        // Direct to OpenAI: confirm the egress before the token goes out. The
        // shared client reads the route again for every attempt (a proxy
        // client that quit between attempts leaves it direct), so this does too.
        crate::egress_check::check_codex(endpoint, egress)
            .await
            .map_err(FetchError::Paused)?;
        if !pending() { return Ok(None); }
        let mut request = http
            .get(endpoint.clone())
            .bearer_auth(&auth.access_token)
            .header("Accept", "application/json")
            .timeout(Duration::from_secs(10));
        if let Some(account) = auth.account_id.as_deref().filter(|s| !s.is_empty()) {
            request = request.header("ChatGPT-Account-Id", account);
        }
        match request.send().await {
            Ok(response) => {
                let status = response.status();
                let retryable = status.is_server_error()
                    || status == StatusCode::REQUEST_TIMEOUT
                    || status.as_u16() == 425;
                if retryable && attempt + 1 < MAX_ATTEMPTS {
                    continue;
                }
                let bytes = response
                    .bytes()
                    .await
                    .map_err(|error| FetchError::transport(&error))?;
                let value = serde_json::from_slice::<Value>(&bytes).unwrap_or(Value::Null);
                return Ok(Some((status, value)));
            }
            Err(_) if attempt + 1 < MAX_ATTEMPTS => continue,
            Err(error) => return Err(FetchError::transport(&error)),
        }
    }
    Err(FetchError::Unreachable)
}

pub(super) fn codex_home() -> PathBuf {
    std::env::var_os("CODEX_HOME")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from)
        .or_else(|| dirs::home_dir().map(|h| h.join(".codex")))
        .unwrap_or_else(|| PathBuf::from(".codex"))
}

fn load_auth(home: &Path) -> Option<AuthInfo> {
    let value: Value = serde_json::from_slice(&std::fs::read(home.join("auth.json")).ok()?).ok()?;
    let tokens = value.get("tokens")?;
    let access_token = tokens.get("access_token")?.as_str()?.trim().to_string();
    if access_token.is_empty() {
        return None;
    }
    Some(AuthInfo {
        access_token,
        account_id: tokens
            .get("account_id")
            .and_then(Value::as_str)
            .map(str::to_string),
    })
}

fn usage_url_from_home(home: &Path) -> Option<Url> {
    match std::fs::read_to_string(home.join("config.toml")) {
        Ok(raw) => usage_url(&parse_chatgpt_base_url(&raw)?),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => usage_url(DEFAULT_BASE),
        Err(_) => None,
    }
}

fn parse_chatgpt_base_url(raw: &str) -> Option<String> {
    use toml_parser::lexer::TokenKind::*;
    // Stop at the first table. Strings (including multiline strings) and
    // comments are single tokens; nested arrays may start on their own line.
    let mut top = raw;
    let mut depth: usize = 0;
    let mut line_start = true;
    for token in toml_parser::Source::new(raw).lex() {
        match token.kind() {
            Whitespace | Comment => continue,
            LeftSquareBracket if line_start && depth == 0 => {
                top = &raw[..token.span().start()];
                break;
            }
            LeftSquareBracket | LeftCurlyBracket => depth += 1,
            RightSquareBracket | RightCurlyBracket => depth = depth.saturating_sub(1),
            _ => {}
        }
        line_start = token.kind() == Newline;
    }
    #[derive(serde::Deserialize)]
    struct Config {
        chatgpt_base_url: Option<String>,
    }
    let config: Config = toml::from_str(top).ok()?;
    Some(
        config
            .chatgpt_base_url
            .unwrap_or_else(|| DEFAULT_BASE.to_owned()),
    )
}

fn usage_url(raw_base: &str) -> Option<Url> {
    let mut base = raw_base.trim().trim_end_matches('/').to_string();
    let parsed = Url::parse(&base).ok()?;
    let loopback = parsed
        .host_str()
        .is_some_and(|h| h.eq_ignore_ascii_case("localhost") || h == "127.0.0.1" || h == "::1");
    if parsed.scheme() != "https" && !(parsed.scheme() == "http" && loopback) {
        return None;
    }
    if matches!(parsed.host_str(), Some("chatgpt.com" | "chat.openai.com"))
        && !base.contains("/backend-api")
    {
        base.push_str("/backend-api");
    }
    base.push_str(if base.contains("/backend-api") {
        "/wham/usage"
    } else {
        "/api/codex/usage"
    });
    Url::parse(&base).ok()
}

fn number(value: Option<&Value>) -> Option<f64> {
    value.and_then(Value::as_f64)
}

fn parse_usage_response(root: &Value, now: f64) -> Option<ProviderRateLimit> {
    // `rate_limit` is nullable on the wire. An explicit null is the endpoint
    // saying "this account currently has no rate-limit window" (quota for the
    // period is consumed, or nothing is configured) — a successful read we can
    // explain on the card. A *missing* key is a response shape we don't
    // recognize and stays unparseable so the caller falls back instead of
    // reporting an empty account.
    let limits = match root.get("rate_limit") {
        None => return None,
        Some(Value::Null) => serde_json::Map::new(),
        Some(Value::Object(map)) => map.clone(),
        Some(_) => return None,
    };
    let limits = &limits;
    let mut five_hour = None;
    let mut seven_day = None;
    for slot in ["primary_window", "secondary_window"] {
        let Some(raw) = limits.get(slot) else {
            continue;
        };
        if raw.is_null() {
            continue;
        }
        let dict = raw.as_object()?;
        let used = number(dict.get("used_percent"))?;
        let seconds = dict.get("limit_window_seconds")?.as_i64()?;
        let resets_at = number(dict.get("reset_at"))
            .filter(|v| *v > 0.0)
            .or_else(|| {
                number(dict.get("reset_after_seconds"))
                    .filter(|v| *v >= 0.0)
                    .map(|v| now + v)
            });
        let window = RateLimitWindow {
            utilization: used,
            resets_at,
            window_duration: Some(seconds as f64),
        };
        if seconds >= 2 * 24 * 3600 {
            seven_day = Some(window);
        } else {
            five_hour = Some(window);
        }
    }
    let no_window = five_hour.is_none() && seven_day.is_none();
    let status = if no_window {
        RateLimitStatus::NoData
    } else {
        RateLimitStatus::Ok
    };
    // The endpoint reports enforced windows exhaustively, so an answer without
    // any window is a fact it can name; every other source stays neutral.
    let empty_reason = no_window.then(|| {
        if reports_limit_reached(limits) {
            RateLimitEmptyReason::LimitReached
        } else {
            RateLimitEmptyReason::NoWindow
        }
    });
    let plan_label = vibe_core::rate_limit::codex::format_plan_label(
        root.get("plan_type").and_then(Value::as_str),
    );
    let reset_credits_count = root
        .pointer("/rate_limit_reset_credits/available_count")
        .and_then(Value::as_u64)
        .filter(|n| *n > 0);
    Some(ProviderRateLimit {
        provider: RateLimitProvider::Codex,
        meters: Vec::new(),
        model_scoped_meters: None,
        claude_account: None,
        source_label: None,
        source: Some(RateLimitSource::Live),
        live_failure: None,
        five_hour_not_enforced: five_hour.is_none(),
        five_hour,
        seven_day,
        plan_label,
        data_as_of: Some(now),
        fetched_at: Some(now),
        reset_credits_count,
        empty_reason,
        sign_in: None,
        status,
    })
}

/// The endpoint's own verdict on whether quota is currently consumable:
/// `limit_reached` when present, else the inverse of the older `allowed` flag.
/// Neither field present means "not claimed", never a guess — a confident but
/// wrong 「已用满」 is worse than no verdict at all.
fn reports_limit_reached(limits: &serde_json::Map<String, Value>) -> bool {
    if let Some(reached) = limits.get("limit_reached").and_then(Value::as_bool) {
        return reached;
    }
    if let Some(allowed) = limits.get("allowed").and_then(Value::as_bool) {
        return !allowed;
    }
    false
}

fn now_epoch() -> f64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs_f64())
        .unwrap_or(0.0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::future::ready;

    fn login(home: &Path, account: Option<&str>) {
        let auth = json!({"tokens":{"access_token":"test-token","account_id":account}});
        std::fs::write(home.join("auth.json"), auth.to_string()).unwrap();
    }

    async fn read_reply(
        home: &Path,
        cache: &SnapshotCache,
        reply: Result<(StatusCode, Value), FetchError>,
    ) -> ProviderRateLimit {
        read_from(home.into(), cache, || true, |_, _| ready(reply.clone().map(Some)))
            .await
    }

    fn live_reply() -> Result<(StatusCode, Value), FetchError> {
        Ok((
            StatusCode::OK,
            json!({
                "rate_limit":{
                    "primary_window":{"used_percent":21,"limit_window_seconds":18000,"reset_after_seconds":60},
                    "secondary_window":{"used_percent":43,"limit_window_seconds":604800}
                },
                "plan_type":"plus",
                "rate_limit_reset_credits":{"available_count":2}
            }),
        ))
    }

    #[tokio::test]
    async fn request_uses_the_top_level_toml_string_only() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, Some("test-account"));
        let cache = SnapshotCache::new(home.join("cache.json"));
        for (config, expected) in [
            ("chatgpt_base_url = \"https://relay.example\" # 工作中转", "https://relay.example/api/codex/usage"),
            ("\tchatgpt_base_url\t=\t'https://relay.example/base/' # relay", "https://relay.example/base/api/codex/usage"),
            ("note = '''\n[not a table]\n'''\nchatgpt_base_url='https://second.example'\n[profile]\nx =", "https://second.example/api/codex/usage"),
            ("[profile]\nchatgpt_base_url='https://ignored.example'", "https://chatgpt.com/backend-api/wham/usage"),
        ] {
            std::fs::write(home.join("config.toml"), config).unwrap();
            let mut requests = Vec::new();
            let result = read_from(home.into(), &cache, || true, |url, auth| {
                requests.push((url.to_string(), auth));
                ready(live_reply().map(Some))
            }).await;
            assert_eq!(result.status, RateLimitStatus::Ok);
            assert_eq!(requests, [(expected.into(), load_auth(home).unwrap())]);
        }
    }

    #[tokio::test]
    async fn invalid_explicit_base_never_sends_and_still_reads_session_logs() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, Some("test-account"));
        let cache = SnapshotCache::new(home.join("cache.json"));
        for value in [
            "https://relay.example",
            "'unterminated",
            "12",
            "''",
            "'bad url'",
            "'http://relay.example'",
        ] {
            std::fs::write(
                home.join("config.toml"),
                format!("chatgpt_base_url = {value}"),
            )
            .unwrap();
            let result = read_from(home.into(), &cache, || true, |_, _| async {
                panic!("a malformed endpoint reached the transport")
            })
            .await;
            assert_eq!(result.status, RateLimitStatus::RetryableError);
            assert_eq!(
                result.live_failure,
                Some(RateLimitLiveFailure::EndpointUnrecognized)
            );
        }
        let day = home.join("sessions/2026/12/01");
        std::fs::create_dir_all(&day).unwrap();
        let event = json!({"payload":{"type":"token_count","rate_limits":{"primary":{"window_minutes":300,"used_percent":12}}}});
        std::fs::write(day.join("rollout-log.jsonl"), event.to_string()).unwrap();
        let result = read_from(home.into(), &cache, || true, |_, _| async {
            panic!("unexpected request")
        })
        .await;
        assert_eq!(result.source, Some(RateLimitSource::LocalLog));
        assert_eq!(result.five_hour.unwrap().utilization, 12.0);
        assert_eq!(
            result.live_failure,
            Some(RateLimitLiveFailure::EndpointUnrecognized)
        );
    }

    #[tokio::test]
    async fn transient_errors_keep_matching_live_numbers_across_restart_until_reset() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, Some("test-account"));
        std::fs::write(
            home.join("config.toml"),
            "chatgpt_base_url='https://relay.example'",
        )
        .unwrap();
        let file = home.join("cache.json");
        let cache = SnapshotCache::new(file.clone());
        let live = read_reply(home, &cache, live_reply()).await;
        let at = live.data_as_of.unwrap();
        let disk = std::fs::read_to_string(&file).unwrap();
        for private in ["relay.example", "test-account", "test-token"] {
            assert!(!disk.contains(private));
        }
        let warm = read_reply(home, &cache, Err(FetchError::TimedOut)).await;
        assert_eq!(warm.five_hour, live.five_hour);
        assert_eq!(warm.source, Some(RateLimitSource::Live));
        assert_eq!(
            warm.live_failure,
            Some(RateLimitLiveFailure::EndpointTimedOut)
        );
        let cold = SnapshotCache::new(file);
        let paint = cold.for_display(home, at + 1.0, None, false).unwrap();
        assert_eq!(paint.status, RateLimitStatus::Ok);
        assert_eq!(paint.source, Some(RateLimitSource::Cache));
        assert_eq!(paint.live_failure, None);
        assert!((paint.data_as_of.unwrap() - at).abs() < 0.001);
        assert_eq!(paint.reset_credits_count, Some(2));
        let failed = read_reply(home, &cold, Ok((StatusCode::BAD_GATEWAY, Value::Null))).await;
        assert_eq!(failed.source, Some(RateLimitSource::Cache));
        assert_eq!(failed.seven_day, live.seven_day);
        assert_eq!(
            failed.live_failure,
            Some(RateLimitLiveFailure::EndpointHttpStatus { status: Some(502) })
        );
        let partial = cold
            .for_display(home, at + 61.0, Some(failed.clone()), false)
            .unwrap();
        assert!(partial.five_hour.is_none());
        assert!(!partial.five_hour_not_enforced);
        assert_eq!(partial.seven_day, live.seven_day);
        assert_eq!(partial.live_failure, failed.live_failure);
        let expired = cold
            .for_display(home, at + 7.0 * 86400.0 + 1.0, Some(failed), false)
            .unwrap();
        assert_eq!(expired.status, RateLimitStatus::RetryableError);
        assert_eq!(expired.meter_count(), 0);
        assert!(cold.for_display(home, at - 1.0, None, false).is_none());
    }

    #[tokio::test]
    async fn disabling_codex_during_a_read_preserves_the_saved_numbers() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, Some("test-account"));
        let file = home.join("cache.json");
        let cache = SnapshotCache::new(file.clone());
        let live = read_reply(home, &cache, live_reply()).await;
        let saved = std::fs::read(&file).unwrap();

        // The switch can close before send, or while a no-window reply is in flight.
        for reply in [None, Some((StatusCode::OK, json!({"rate_limit": null})))] {
            let enabled = std::cell::Cell::new(true);
            let cancelled = read_from(
                home.into(),
                &cache,
                || enabled.get(),
                |_, _| {
                    enabled.set(false);
                    ready(Ok(reply.clone()))
                },
            )
            .await;
            assert_eq!(cancelled.status, RateLimitStatus::NoData);
            assert_eq!(cancelled.empty_reason, None);
            assert_eq!(std::fs::read(&file).unwrap(), saved);
            let restored = cache.for_display(home, now_epoch(), None, false).unwrap();
            assert_eq!(restored.data_as_of, live.data_as_of);
            assert_eq!(restored.five_hour, live.five_hour);
            assert_eq!(restored.seven_day, live.seven_day);
        }
    }

    #[tokio::test]
    async fn cache_requires_the_same_account_and_full_endpoint_and_clears_on_live_no_data() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        let file = home.join("cache.json");
        let cache = SnapshotCache::new(file.clone());
        let configure = |account, path| {
            login(home, account);
            std::fs::write(
                home.join("config.toml"),
                format!("chatgpt_base_url='https://relay.example/{path}'"),
            )
            .unwrap();
        };
        configure(Some("test-account"), "one");
        let live = read_reply(home, &cache, live_reply()).await;
        for (account, path) in [
            (Some("other-account"), "one"),
            (None, "one"),
            (Some("test-account"), "two"),
        ] {
            configure(account, path);
            for fresh in [false, true] {
                assert!(cache
                    .for_display(home, now_epoch(), Some(live.clone()), fresh)
                    .is_none());
            }
            let result = read_reply(home, &cache, Err(FetchError::TimedOut)).await;
            assert_eq!(result.status, RateLimitStatus::RetryableError);
            assert_eq!(result.meter_count(), 0);
        }
        let no_windows = || Ok((StatusCode::OK, json!({"rate_limit":null})));
        read_reply(home, &cache, no_windows()).await;
        configure(Some("test-account"), "one");
        assert!(cache.for_display(home, now_epoch(), None, false).is_some());
        let empty = read_reply(home, &cache, no_windows()).await;
        assert_eq!(empty.empty_reason, Some(RateLimitEmptyReason::NoWindow));
        assert!(SnapshotCache::new(file)
            .for_display(home, now_epoch(), None, false)
            .is_none());
        let result = read_reply(home, &cache, Err(FetchError::TimedOut)).await;
        assert_eq!(result.status, RateLimitStatus::RetryableError);
        assert_eq!(result.meter_count(), 0);
    }

    #[tokio::test]
    async fn a_login_without_account_id_can_read_live_but_cannot_seed_a_fallback() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, None);
        let file = home.join("cache.json");
        let cache = SnapshotCache::new(file.clone());
        let live = read_reply(home, &cache, live_reply()).await;
        assert_eq!(live.status, RateLimitStatus::Ok);
        assert_eq!(
            cache.for_display(home, now_epoch(), Some(live.clone()), true),
            Some(live.clone())
        );
        assert!(cache
            .for_display(home, now_epoch(), Some(live), false)
            .is_none());
        let failed = read_reply(home, &cache, Err(FetchError::Unreachable)).await;
        assert_eq!(failed.status, RateLimitStatus::RetryableError);
        assert_eq!(failed.meter_count(), 0);
        assert!(!file.exists());
    }

    #[tokio::test]
    async fn session_fallback_only_replaces_newer_live_numbers_when_its_event_is_newer() {
        let dir = tempfile::tempdir().unwrap();
        let home = dir.path();
        login(home, Some("test-account"));
        let cache = SnapshotCache::new(home.join("cache.json"));
        read_reply(home, &cache, live_reply()).await;
        let day = home.join("sessions/2026/12/01");
        std::fs::create_dir_all(&day).unwrap();
        for (date, source, used) in [
            ("2000-01-01T00:00:00Z", RateLimitSource::Live, 21.0),
            ("2099-01-01T00:00:00Z", RateLimitSource::LocalLog, 12.0),
        ] {
            let event = json!({"timestamp":date,"payload":{"type":"token_count","rate_limits":{
                "primary":{"window_minutes":300,"used_percent":12}
            }}});
            std::fs::write(day.join("rollout-log.jsonl"), event.to_string()).unwrap();
            let failed = read_reply(home, &cache, Err(FetchError::TimedOut)).await;
            assert_eq!(failed.source, Some(source));
            assert_eq!(failed.five_hour.unwrap().utilization, used);
            assert_eq!(
                failed.live_failure,
                Some(RateLimitLiveFailure::EndpointTimedOut)
            );
        }
    }

    #[tokio::test]
    async fn fallback_uses_only_the_configured_codex_home() {
        const CHILD: &str = "VIBE_TEST_ISOLATED_CODEX_HOME";
        if let Ok(expected) = std::env::var(CHILD) {
            let http = Client::new();
            let egress = crate::egress_check::Settings {
                enabled: true,
                require_proxy: true,
            };
            let cache = SnapshotCache::new(codex_home().join("test-cache.json"));
            let quota = read(&http, egress, &cache, || true).await;
            assert_eq!(
                quota.live_failure,
                Some(RateLimitLiveFailure::CredentialsNotFound)
            );
            assert_eq!(
                quota.five_hour.map(|w| w.utilization),
                expected.parse().ok()
            );
            return;
        }

        let dir = tempfile::tempdir().unwrap();
        let work = dir.path().join("work");
        for (home, used) in [(dir.path().join(".codex"), 9), (work.clone(), 73)] {
            let day = home.join("sessions/2026/07/03");
            std::fs::create_dir_all(&day).unwrap();
            let event = json!({"payload": {"type": "token_count", "rate_limits": {
                "primary": {"window_minutes": 300, "used_percent": used}
            }}});
            std::fs::write(day.join("rollout-session.jsonl"), event.to_string()).unwrap();
        }
        // Set process-wide account paths only in this isolated test process.
        for (account, expected) in [(work, "73"), (dir.path().join("unused"), "empty")] {
            let status = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    std::thread::current().name().unwrap(),
                    "--nocapture",
                ])
                .env(CHILD, expected)
                .env("HOME", dir.path())
                .env("USERPROFILE", dir.path())
                .env("CODEX_HOME", account)
                .status()
                .unwrap();
            assert!(status.success());
        }
    }

    #[test]
    fn top_level_config_only_and_safe_urls() {
        assert_eq!(
            parse_chatgpt_base_url("chatgpt_base_url = \"https://example.test/base\"\n[x]\nchatgpt_base_url = \"https://bad\""),
            Some("https://example.test/base".into())
        );
        assert!(usage_url("http://remote.example").is_none());
        assert!(usage_url("http://localhost:8080").is_some());
        assert_eq!(
            usage_url("https://chatgpt.com").unwrap().as_str(),
            "https://chatgpt.com/backend-api/wham/usage"
        );
    }

    #[test]
    fn weekly_only_response_is_classified_by_duration() {
        let value = json!({
            "plan_type":"pro",
            "rate_limit":{"primary_window":{"used_percent":26,"limit_window_seconds":604800,"reset_after_seconds":60}},
            "rate_limit_reset_credits":{"available_count":2}
        });
        let result = parse_usage_response(&value, 1000.0).unwrap();
        assert_eq!(result.status, RateLimitStatus::Ok);
        assert!(result.five_hour.is_none());
        assert!(result.five_hour_not_enforced);
        assert_eq!(result.seven_day.unwrap().utilization, 26.0);
        assert_eq!(result.reset_credits_count, Some(2));
    }

    /// `self_serve_business_prolite` reads as on macOS (vibe-usage-app#56);
    /// a weekly-only answer still flags the 5h window as not enforced.
    #[test]
    fn business_prolite_plan_is_readable_from_the_live_response() {
        let value = json!({
            "plan_type":"self_serve_business_prolite",
            "rate_limit":{"primary_window":{"used_percent":0,"limit_window_seconds":604800,"reset_after_seconds":604800}},
            "rate_limit_reset_credits":{"available_count":2}
        });
        let result = parse_usage_response(&value, 1000.0).unwrap();
        assert_eq!(result.plan_label.as_deref(), Some("Business ProLite"));
        assert_eq!(result.status, RateLimitStatus::Ok);
        assert_eq!(result.seven_day.unwrap().utilization, 0.0);
        assert!(result.five_hour_not_enforced);
        assert_eq!(result.reset_credits_count, Some(2));
        let plus = json!({"plan_type":"plus","rate_limit":{}});
        assert_eq!(
            parse_usage_response(&plus, 1000.0).unwrap().plan_label.as_deref(),
            Some("Plus")
        );
    }

    #[test]
    fn malformed_non_null_window_rejects_payload() {
        let value = json!({"rate_limit":{"primary_window":{"used_percent":12}}});
        assert!(parse_usage_response(&value, 1000.0).is_none());
    }

    #[test]
    fn empty_answer_carries_the_endpoints_own_reason() {
        let reached = json!({"rate_limit":{"allowed":false,"limit_reached":true}});
        assert_eq!(
            parse_usage_response(&reached, 1000.0).unwrap().empty_reason,
            Some(RateLimitEmptyReason::LimitReached)
        );
        let exhausted = json!({"rate_limit":{"allowed":false}});
        assert_eq!(
            parse_usage_response(&exhausted, 1000.0).unwrap().empty_reason,
            Some(RateLimitEmptyReason::LimitReached)
        );
        let quiet = json!({"rate_limit":null});
        let snapshot = parse_usage_response(&quiet, 1000.0).unwrap();
        assert_eq!(snapshot.status, RateLimitStatus::NoData);
        assert_eq!(snapshot.empty_reason, Some(RateLimitEmptyReason::NoWindow));
    }

    #[test]
    fn empty_answer_without_a_verdict_only_claims_there_is_no_window() {
        // Neither field present means "not claimed": the card may report that
        // no window is in effect, never that the quota is used up.
        let value = json!({"rate_limit":{}});
        assert_eq!(
            parse_usage_response(&value, 1000.0).unwrap().empty_reason,
            Some(RateLimitEmptyReason::NoWindow)
        );
        let allowed = json!({"rate_limit":{"allowed":true}});
        let snapshot = parse_usage_response(&allowed, 1000.0).unwrap();
        assert_eq!(snapshot.status, RateLimitStatus::NoData);
        assert_eq!(snapshot.empty_reason, Some(RateLimitEmptyReason::NoWindow));
    }

    #[test]
    fn a_live_window_never_carries_an_empty_reason() {
        let value = json!({"rate_limit":{"allowed":false,"limit_reached":true,
            "primary_window":{"used_percent":12,"limit_window_seconds":604800}}});
        let snapshot = parse_usage_response(&value, 1000.0).unwrap();
        assert_eq!(snapshot.status, RateLimitStatus::Ok);
        assert_eq!(snapshot.empty_reason, None);
    }

    #[test]
    fn a_missing_rate_limit_key_is_not_an_explained_empty_answer() {
        let value = json!({"plan_type":"pro"});
        assert!(parse_usage_response(&value, 1000.0).is_none());
    }

    #[test]
    fn live_failure_annotates_session_log_numbers_and_names_the_empty_state() {
        let mut log = ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::Ok);
        log.source = Some(RateLimitSource::LocalLog);
        let shown = after_live_failure(FetchError::TimedOut, log);
        assert_eq!(shown.status, RateLimitStatus::Ok);
        assert_eq!(shown.source, Some(RateLimitSource::LocalLog));
        assert_eq!(shown.live_failure, Some(RateLimitLiveFailure::EndpointTimedOut));

        let empty = || ProviderRateLimit::empty(RateLimitProvider::Codex, RateLimitStatus::NoData);
        let missing = after_live_failure(FetchError::NotLoggedIn, empty());
        assert_eq!(missing.status, RateLimitStatus::NoData);
        assert_eq!(
            missing.live_failure,
            Some(RateLimitLiveFailure::CredentialsNotFound)
        );
        let rejected = after_live_failure(FetchError::Unauthorized, empty());
        assert_eq!(rejected.status, RateLimitStatus::Unauthorized);
        assert_eq!(
            after_live_failure(FetchError::HttpStatus(502), empty()).live_failure,
            Some(RateLimitLiveFailure::EndpointHttpStatus { status: Some(502) })
        );
    }

    #[test]
    fn a_live_answer_is_marked_live_without_a_failure() {
        let payload = json!({
            "rate_limit":{"primary_window":{"used_percent":26,"limit_window_seconds":18000,"reset_after_seconds":60}}
        });
        let snapshot = parse_usage_response(&payload, 1000.0).unwrap();
        assert_eq!(snapshot.source, Some(RateLimitSource::Live));
        assert_eq!(snapshot.live_failure, None);
    }
}
