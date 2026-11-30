//! Vibe Usage HTTP client — port of Services/APIClient.swift.

use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::collections::BTreeSet;
use std::time::Duration;
use vibe_core::config::ConfigManager;

#[derive(Debug, Clone, Default, PartialEq, Eq, Hash, Deserialize, Serialize)]
pub struct ActivityFilters {
    pub sources: BTreeSet<String>,
    pub hostnames: BTreeSet<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct ActivityResponse {
    active_seconds: u64,
    work_seconds: u64,
    parallel: Option<f64>,
    series: Vec<ActivityPeriod>,
    first_bucket_start: Option<String>,
    since: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct ActivityPeriod {
    period_start: String,
    active_seconds: u64,
    work_seconds: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Hash, Deserialize, Serialize)]
#[serde(
    tag = "kind",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub enum UsageQuery {
    Days {
        days: u32,
    },
    From {
        from_iso: String,
    },
    Custom {
        from_iso: String,
        to_iso: String,
        tz: String,
    },
}

impl UsageQuery {
    pub(crate) fn hourly(&self) -> bool {
        match self {
            Self::From { .. } | Self::Days { days: 1 } => true,
            Self::Custom {
                from_iso, to_iso, ..
            } => {
                // The shell sends whole local days, inclusive of the last millisecond.
                // One local day can span 23 or 25 hours at a clock change.
                let bounds = chrono::DateTime::parse_from_rfc3339(from_iso).and_then(|start| {
                    chrono::DateTime::parse_from_rfc3339(to_iso).map(|end| end - start)
                });
                bounds.is_ok_and(|span| span < chrono::Duration::hours(26))
            }
            _ => false,
        }
    }

    fn params(&self) -> Vec<(&'static str, String)> {
        let local_zone = || iana_time_zone::get_timezone().unwrap_or_else(|_| "UTC".to_string());
        match self {
            Self::Days { days } => vec![("days", days.to_string()), ("tz", local_zone())],
            Self::From { from_iso } => vec![("from", from_iso.clone()), ("tz", local_zone())],
            // The WebView calculated both instants in this IANA time zone.
            Self::Custom {
                from_iso,
                to_iso,
                tz,
            } => vec![
                ("from", from_iso.clone()),
                ("to", to_iso.clone()),
                ("tz", tz.clone()),
            ],
        }
    }
}

#[derive(Debug)]
pub enum ApiError {
    Unauthorized,
    Http(u16),
    Network(String),
    Decode(String),
}

impl std::fmt::Display for ApiError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            ApiError::Unauthorized => write!(f, "API Key 无效"),
            ApiError::Http(code) => write!(f, "HTTP 错误 {code}"),
            ApiError::Network(m) => write!(f, "网络错误：{m}"),
            ApiError::Decode(m) => write!(f, "服务器响应异常：{m}"),
        }
    }
}

/// The panel and its tray totals read usage for the currently linked account.
pub(crate) fn linked_account(config: &ConfigManager) -> Option<(String, String)> {
    let linked = config.load()?;
    let base_url = config.effective_api_url(&linked);
    Some((base_url, linked.api_key?))
}

/// Bucket and activity reads share authentication, proxy resolution and timeout.
pub async fn fetch_usage(
    http: &reqwest::Client,
    base_url: &str,
    api_key: &str,
    query: &UsageQuery,
    filters: Option<&ActivityFilters>,
) -> Result<Value, ApiError> {
    let mut params = query.params();
    let path = if let Some(filters) = filters {
        params.extend(filters.sources.iter().cloned().map(|s| ("source", s)));
        params.extend(filters.hostnames.iter().cloned().map(|h| ("hostname", h)));
        params.push((
            "granularity",
            if query.hourly() { "hour" } else { "day" }.into(),
        ));
        "api/usage/activity"
    } else {
        "api/usage"
    };
    let res = http
        .get(format!("{}/{path}", base_url.trim_end_matches('/')))
        .query(&params)
        .bearer_auth(api_key)
        .timeout(Duration::from_secs(30))
        .send()
        .await
        .map_err(|e| ApiError::Network(e.to_string()))?;

    match res.status().as_u16() {
        200 if filters.is_some() => {
            let report = res
                .json::<ActivityResponse>()
                .await
                .map_err(|e| ApiError::Decode(e.to_string()))?;
            serde_json::to_value(report).map_err(|e| ApiError::Decode(e.to_string()))
        }
        200 => res
            .json::<Value>()
            .await
            .map_err(|e| ApiError::Decode(e.to_string())),
        401 => Err(ApiError::Unauthorized),
        code => Err(ApiError::Http(code)),
    }
}

// ---------------------------------------------------------------------------
// Device authorization flow (unauthenticated)

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeviceCodeResponse {
    pub device_code: String,
    pub user_code: String,
    #[allow(dead_code)]
    pub verification_uri: Option<String>,
    pub verification_uri_complete: String,
    pub expires_in: u64,
    pub interval: u64,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DevicePollResponse {
    pub api_key: Option<String>,
    pub api_url: Option<String>,
    pub error: Option<String>,
}

pub async fn request_device_code(
    http: &reqwest::Client,
    base_url: &str,
    client_name: &str,
    hostname: Option<&str>,
) -> Result<DeviceCodeResponse, ApiError> {
    let mut body = serde_json::json!({ "clientName": client_name });
    if let Some(h) = hostname {
        body["hostname"] = Value::String(h.to_string());
    }
    let res = http
        .post(format!(
            "{}/api/usage/device/code",
            base_url.trim_end_matches('/')
        ))
        .json(&body)
        .timeout(Duration::from_secs(15))
        .send()
        .await
        .map_err(|e| ApiError::Network(e.to_string()))?;
    if res.status().as_u16() != 200 {
        return Err(ApiError::Http(res.status().as_u16()));
    }
    res.json()
        .await
        .map_err(|e| ApiError::Decode(e.to_string()))
}

/// 200 covers success + pending/denied/expired (RFC 8628 style);
/// 410 is "already delivered, never replay" — still decoded.
pub async fn poll_device_code(
    http: &reqwest::Client,
    base_url: &str,
    device_code: &str,
) -> Result<DevicePollResponse, ApiError> {
    let res = http
        .post(format!(
            "{}/api/usage/device/poll",
            base_url.trim_end_matches('/')
        ))
        .json(&serde_json::json!({ "deviceCode": device_code }))
        .timeout(Duration::from_secs(15))
        .send()
        .await
        .map_err(|e| ApiError::Network(e.to_string()))?;
    let status = res.status().as_u16();
    if status == 200 || status == 410 {
        return res
            .json()
            .await
            .map_err(|e| ApiError::Decode(e.to_string()));
    }
    Err(ApiError::Http(status))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
    use tokio::net::TcpListener;
    use vibe_core::config::VibeUsageConfig;

    fn waiting_backend(dir: &std::path::Path) -> crate::Backend {
        struct Host;
        impl crate::Host for Host {
            fn event(&self, _: &str, _: Value) {}
            fn request_exit(&self) {}
        }
        let mut app = crate::Backend::new(
            crate::Options {
                roaming_config: dir.into(),
                resources: dir.into(),
                local_data: dir.into(),
                version: "1.0".into(),
                app_build: None,
                app_commit: None,
                autostart: true,
                classic: false,
            },
            Arc::new(Host),
            ConfigManager::with_dir(dir.into(), false),
            Arc::new(crate::workflow::Live),
        );
        Arc::get_mut(&mut app.0).unwrap().ctx.http =
            reqwest::Client::builder().no_proxy().build().unwrap();
        app
    }

    fn link(config: &ConfigManager, server: &TcpListener, account: &str) {
        config
            .save(&VibeUsageConfig {
                api_url: Some(format!("http://{}/{account}", server.local_addr().unwrap())),
                api_key: Some(format!("vbu_{account}")),
                ..Default::default()
            })
            .unwrap();
    }

    #[tokio::test]
    async fn unlink_during_launch_wait_sends_no_usage_request() {
        let dir = tempfile::tempdir().unwrap();
        let app = waiting_backend(dir.path());
        let config = &app.ctx().config;
        let server = TcpListener::bind("127.0.0.1:0").await.unwrap();
        link(&config, &server, "old");
        let read = crate::commands::fetch_usage(app.clone(), UsageQuery::Days { days: 1 });
        tokio::pin!(read);
        tokio::select! {
            biased;
            _ = &mut read => panic!("usage finished before the launch wait"),
            _ = server.accept() => panic!("usage connected before the launch wait"),
            _ = std::future::ready(()) => (),
        }
        config.reset().unwrap();
        app.ctx().launch_network.send_replace(true);
        tokio::select! {
            result = read => assert_eq!(result.unwrap_err(), "未配置"),
            _ = server.accept() => panic!("the unlinked account sent a request"),
        }
    }

    #[tokio::test]
    async fn relink_during_launch_wait_uses_the_current_server_and_key() {
        let dir = tempfile::tempdir().unwrap();
        let app = waiting_backend(dir.path());
        let config = &app.ctx().config;
        let server = TcpListener::bind("127.0.0.1:0").await.unwrap();
        link(&config, &server, "old");
        let read = crate::commands::fetch_usage(app.clone(), UsageQuery::Days { days: 7 });
        tokio::pin!(read);
        tokio::select! {
            biased;
            _ = &mut read => panic!("usage finished before relink"),
            _ = std::future::ready(()) => (),
        }
        link(config, &server, "current");
        app.ctx().launch_network.send_replace(true);
        let serve = async {
            let (socket, _) = server.accept().await.unwrap();
            let mut socket = BufReader::new(socket);
            let mut headers = String::new();
            while !headers.ends_with("\r\n\r\n") {
                assert_ne!(socket.read_line(&mut headers).await.unwrap(), 0);
            }
            assert!(headers.starts_with("GET /current/api/usage?days=7&"));
            assert!(headers
                .to_ascii_lowercase()
                .contains("\r\nauthorization: bearer vbu_current\r\n"));
            socket
                .get_mut()
                .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}")
                .await
                .unwrap();
        };
        let (result, ()) =
            tokio::time::timeout(Duration::from_secs(5), async { tokio::join!(read, serve) })
                .await
                .expect("the linked usage request should finish");
        assert_eq!(result.unwrap(), serde_json::json!({}));
    }

    #[test]
    fn activity_response_round_trips_the_event_data_including_nulls() {
        let event: Value = serde_json::from_str(include_str!(
            "../../../../native/contract/events/activity-updated.json"
        ))
        .unwrap();
        let mut server_response = serde_json::json!({
            "activeSeconds": 1800, "workSeconds": 3600, "parallel": 2, "since": null,
            "firstBucketStart": "2026-11-25T00:00:00+00:00",
            "series": [{
                "periodStart": "2026-11-28T00:00:00+00:00", "activeSeconds": 1800, "workSeconds": 3600
            }]
        });
        let round_trip = |data| {
            let report: ActivityResponse = serde_json::from_value(data).unwrap();
            serde_json::to_value(report).unwrap()
        };
        let mut expected = event["payload"]["data"].clone();
        assert_eq!(round_trip(server_response.clone()), expected);

        server_response["parallel"] = Value::Null;
        expected["parallel"] = Value::Null;
        assert_eq!(round_trip(server_response), expected);
    }

    #[test]
    fn custom_query_passes_the_webview_bounds_and_timezone_to_usage() {
        let query: UsageQuery = serde_json::from_value(serde_json::json!({
            "kind": "custom",
            "fromIso": "2026-11-02T16:00:00.000Z",
            "toIso": "2026-11-18T15:59:59.999Z",
            "tz": "Asia/Shanghai"
        }))
        .unwrap();
        assert_eq!(
            query.params(),
            [
                ("from", "2026-11-02T16:00:00.000Z".into()),
                ("to", "2026-11-18T15:59:59.999Z".into()),
                ("tz", "Asia/Shanghai".into()),
            ]
        );
    }

    #[tokio::test]
    async fn activity_uses_vibe_bearer_and_repeated_filters_on_a_single_local_day() {
        let server = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}/team/", server.local_addr().unwrap());
        let client = reqwest::Client::builder().no_proxy().build().unwrap();
        let query = UsageQuery::Custom {
            from_iso: "2026-11-01T04:00:00.000Z".into(),
            to_iso: "2026-11-02T04:59:59.999Z".into(),
            tz: "America/New_York".into(),
        };
        let filters = ActivityFilters {
            sources: ["codex".into(), "cursor".into()].into(),
            hostnames: ["C++ & 测试".into()].into(),
        };
        let serve = async {
            let (socket, _) = server.accept().await.unwrap();
            let mut socket = BufReader::new(socket);
            let mut headers = String::new();
            while !headers.ends_with("\r\n\r\n") {
                assert_ne!(socket.read_line(&mut headers).await.unwrap(), 0);
            }
            let target = headers
                .lines()
                .next()
                .unwrap()
                .split_whitespace()
                .nth(1)
                .unwrap();
            let request = url::Url::parse(&format!("http://fixture{target}")).unwrap();
            assert_eq!(request.path(), "/team/api/usage/activity");
            let mut expected = query.params();
            expected.extend([
                ("source", "codex".into()),
                ("source", "cursor".into()),
                ("hostname", "C++ & 测试".into()),
                ("granularity", "hour".into()),
            ]);
            assert!(request
                .query_pairs()
                .eq(expected.into_iter().map(|(k, v)| (k.into(), v.into()))));
            let headers = headers.to_ascii_lowercase();
            assert!(headers.contains("\r\nauthorization: bearer fixture\r\n"));
            assert!(!headers.contains("account-id:") && !headers.contains("cookie:"));
            let body = r#"{"activeSeconds":30,"workSeconds":42,"series":[]}"#;
            socket
                .get_mut()
                .write_all(
                    format!(
                        "HTTP/1.1 200 OK\r\nContent-Length: {}\r\n\r\n{body}",
                        body.len()
                    )
                    .as_bytes(),
                )
                .await
                .unwrap();
        };
        let (result, ()) = tokio::join!(
            fetch_usage(&client, &url, "fixture", &query, Some(&filters)),
            serve
        );
        assert_eq!(result.unwrap()["activeSeconds"], 30);
        assert!(!UsageQuery::Custom {
            from_iso: "2026-11-01T04:00:00.000Z".into(),
            to_iso: "2026-11-03T04:59:59.999Z".into(),
            tz: "America/New_York".into()
        }
        .hourly());
    }
}
