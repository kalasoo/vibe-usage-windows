//! Subscription-quota coordination. Native Codex/Claude readers stay in
//! place; Kimi/ZCode/Grok use the versioned vendored-CLI contract.

use crate::services::{claude_usage, codex_usage, quota_cli, test_diagnostics};
use crate::state::{AppSettings, RateLimitCache};
use crate::Backend;
use serde::Serialize;
use std::time::Duration;
use vibe_core::statusline_hook::StatuslineHook;
use vibe_core::{ProviderRateLimit, RateLimitLiveFailure, RateLimitProvider, RateLimitStatus};

const MAX_AGE: Duration = Duration::from_secs(60);
/// Antigravity and Grok are re-read at most every 5 minutes, also while the
/// window stays visible. Antigravity (maintainer, 2026-11-24,
/// 《Antigravity额度读取-封号风险与新做法》): the CLI decides whether Google is
/// asked at all — only after Antigravity was used, never more often than this —
/// so calling it sooner only starts a process that answers from its record.
/// Grok (maintainer, 2026-11-25, 《Grok主动读取-审批门方案》): every read starts
/// the official `grok` CLI, which asks xAI with the user's own sign-in, so a
/// window left open must not start it every minute. A forced refresh still
/// reads both.
const SLOW_MAX_AGE: Duration = Duration::from_secs(5 * 60);

fn max_age(provider: RateLimitProvider) -> Duration {
    match provider {
        RateLimitProvider::Antigravity | RateLimitProvider::Grok => SLOW_MAX_AGE,
        _ => MAX_AGE,
    }
}

pub fn statusline_hook(app: &Backend) -> StatuslineHook {
    StatuslineHook::new(crate::services::sync_engine::node_for_statusline(app))
}

fn selected_providers(settings: &AppSettings) -> Vec<RateLimitProvider> {
    if settings.quota_selection_initialized {
        return settings.selected_quota_product_ids.clone();
    }
    [
        settings
            .codex_rate_limit_enabled
            .then_some(RateLimitProvider::Codex),
        settings
            .claude_rate_limit_enabled
            .then_some(RateLimitProvider::ClaudeCode),
    ]
    .into_iter()
    .flatten()
    .collect()
}

fn needs_refresh(cache: &RateLimitCache, provider: RateLimitProvider, force: bool) -> bool {
    // A read the egress check paused is tried again at the next refresh (the
    // check keeps its own one-minute answer, so nothing extra goes out while
    // the route stays direct).
    force
        || cache
            .snapshots
            .get(&provider)
            .map(|(snapshot, at)| at.elapsed() > max_age(provider) || recheck_egress(snapshot))
            .unwrap_or(true)
}

// A switch turned off removes the product from this round even if it is
// turned back on before the reader reaches it.
pub(super) fn pending(app: &Backend, provider: RateLimitProvider) -> bool {
    let ctx = app.ctx();
    let settings = ctx.settings.lock().unwrap();
    selected_providers(&settings).contains(&provider)
        && ctx.rate_limits.lock().unwrap().refreshing_providers.contains(&provider)
}

// A read the egress check paused is read again at the next refresh, whatever
// its status (numbers kept from a local record included). `ProxyUnsupported`
// is a pause too, but it keeps the normal interval: as before #190.
fn recheck_egress(snapshot: &ProviderRateLimit) -> bool {
    matches!(
        snapshot.live_failure,
        Some(
            RateLimitLiveFailure::EgressRegionUnsupported { .. }
                | RateLimitLiveFailure::EgressUnconfirmed
                | RateLimitLiveFailure::ProxyNotDetected
        )
    )
}

pub async fn get_rate_limits(
    app: &Backend,
    force: bool,
    scope: Option<RateLimitProvider>,
) -> Vec<ProviderRateLimit> {
    let ctx = app.ctx();
    // The startup read owns the first pass after the proxy becomes ready.
    if force && !ctx.launch_network_ready() {
        ctx.wait_launch_network().await;
        let _finished = ctx.rate_limit_refresh.lock().await;
        return cached_rate_limits(app).snapshots;
    }
    let Ok(_reading) = ctx.rate_limit_refresh.try_lock() else {
        // Join the current read even if its start event hasn't reached the UI.
        let _finished = ctx.rate_limit_refresh.lock().await;
        return cached_rate_limits(app).snapshots;
    };
    ctx.wait_launch_network().await;
    read_selected(app, force, scope).await
}

// A changed selection, credential or route must be evaluated after an older
// read releases the lock: it may have used settings that are no longer valid.
pub(crate) async fn read_after_change(
    app: &Backend,
    force: bool,
    scope: Option<RateLimitProvider>,
) -> Vec<ProviderRateLimit> {
    let ctx = app.ctx();
    ctx.wait_launch_network().await;
    // Only a forced read completed while we waited can satisfy another
    // forced request. A startup or panel read may have skipped fresh cards.
    let requested_after = ctx.rate_limits.lock().unwrap().completed_forced_reads;
    let _refresh_guard = ctx.rate_limit_refresh.lock().await;
    let effective_force = {
        let cache = ctx.rate_limits.lock().unwrap();
        force && cache.completed_forced_reads == requested_after
    };
    read_selected(app, effective_force, scope).await
}

async fn read_selected(
    app: &Backend,
    force: bool,
    scope: Option<RateLimitProvider>,
) -> Vec<ProviderRateLimit> {
    let ctx = app.ctx();
    // Lock order is settings -> cache, also used by credential mutation commands.
    let (region, generation, due) = {
        let settings = ctx.settings.lock().unwrap();
        let mut selected = selected_providers(&settings);
        selected.retain(|p| scope.is_none_or(|one| one == *p));
        if scope.is_some() && selected.is_empty() {
            drop(settings);
            return cached_rate_limits(app).snapshots;
        }
        test_diagnostics::record_refresh_started(app.options(), selected.clone());
        let mut cache = ctx.rate_limits.lock().unwrap();
        let due: Vec<_> = selected.into_iter()
            .filter(|p| needs_refresh(&cache, *p, force))
            .collect();
        cache.refreshing = true;
        cache.refresh_scope = scope;
        cache.refreshing_providers = due.clone();
        (settings.z_code_quota_region, cache.generation(), due)
    };
    let _ = app.emit("rate-limits-updated", cached_rate_limits(app));
    use RateLimitProvider::{ClaudeCode, Codex};
    let mut fresh_codex = false;
    let cli: Vec<_> = due.iter().copied().filter(|p| quota_cli::uses_cli(*p)).collect();
    for group in [&[Codex][..], &[ClaudeCode], cli.as_slice()] {
        let requested: Vec<_> = group.iter().copied().filter(|p| pending(app, *p)).collect();
        if requested.is_empty() {
            continue;
        }
        ctx.rate_limits.lock().unwrap().active_group.clone_from(&requested);
        let snapshots = app.0.network.quotas(app, &requested, region).await;
        let mut cache = ctx.rate_limits.lock().unwrap();
        for row in snapshots {
            if cache.refreshing_providers.contains(&row.provider) {
                fresh_codex |= row.provider == Codex;
                cache.store(row, generation);
            }
        }
        // The completion event publishes the last group.
        cache.refreshing_providers.retain(|p| !requested.contains(p));
        let partial = !cache.refreshing_providers.is_empty();
        drop(cache);
        if partial {
            let _ = app.emit("rate-limits-updated", display_rate_limits(app, fresh_codex));
        }
    }

    let result = display_rate_limits(app, fresh_codex).snapshots;
    {
        let mut cache = ctx.rate_limits.lock().unwrap();
        // Keep the existing refresh intervals measured from the end of the round.
        let finished = tokio::time::Instant::now();
        for provider in &due {
            if let Some((_, at)) = cache.snapshots.get_mut(provider) {
                *at = finished;
            }
        }
        cache.refreshing = false;
        cache.refresh_scope = None;
        cache.refreshing_providers.clear();
        cache.active_group.clear();
        if force && scope.is_none() {
            cache.completed_forced_reads += 1;
        }
    }
    let _ = app.emit("rate-limits-updated", CachedRateLimits {
        snapshots: result.clone(),
        refreshing: false,
        scope,
        providers: due,
    });
    for snapshot in result
        .iter()
        .filter(|row| scope.is_none_or(|p| p == row.provider))
    {
        test_diagnostics::record_result(app.options(), snapshot);
    }
    result
}

pub(crate) async fn read_group(
    app: &Backend,
    due: &[RateLimitProvider],
    region: vibe_core::quota_product::ZCodeQuotaRegion,
) -> Vec<ProviderRateLimit> {
    // Read egress settings immediately before each provider's request.
    let egress = || app.ctx().settings.lock().unwrap().egress();
    if due == [RateLimitProvider::Codex] {
        let pending = || pending(app, RateLimitProvider::Codex);
        return vec![codex_usage::read(&app.ctx().http, egress(), &app.0.codex_cache, pending).await];
    }

    if due == [RateLimitProvider::ClaudeCode] {
        let pending = || pending(app, RateLimitProvider::ClaudeCode);
        let snapshot = match claude_usage::fetch(egress(), pending).await {
            Ok(snapshot) => snapshot,
            Err(failure) => {
                log::debug!("Claude live quota unavailable: {failure:?}");
                let cached = tokio::task::spawn_blocking(claude_usage::cached_snapshot)
                    .await
                    .ok()
                    .flatten();
                claude_usage::after_live_failure(failure, cached)
            }
        };
        return vec![snapshot];
    }

    match quota_cli::fetch(app, due, region).await {
        Ok(snapshots) => snapshots,
        Err(error) => {
            log::debug!("CLI quota unavailable: {error}");
            test_diagnostics::record_failure(app.options(), due.to_vec(), error.diagnostic_code());
            due.iter().map(|p| error.snapshot(*p)).collect()
        }
    }
}

#[derive(Serialize)]
pub struct CachedRateLimits {
    pub(crate) snapshots: Vec<ProviderRateLimit>,
    refreshing: bool,
    providers: Vec<RateLimitProvider>,
    // null = all selected subscriptions; otherwise the requested provider.
    scope: Option<RateLimitProvider>,
}

/// Local-only card state, including the scoped live cache on a cold open.
pub fn cached_rate_limits(app: &Backend) -> CachedRateLimits {
    display_rate_limits(app, false)
}

fn display_rate_limits(app: &Backend, fresh_codex: bool) -> CachedRateLimits {
    let ctx = app.ctx();
    let selected = selected_providers(&ctx.settings.lock().unwrap());
    let cache = ctx.rate_limits.lock().unwrap();
    let snapshots = selected
        .into_iter()
        .map(|provider| {
            let mut snapshot = cache
                .snapshots
                .get(&provider)
                .map(|(snapshot, _)| snapshot.clone());
            if provider == RateLimitProvider::Codex {
                snapshot = app.0.codex_cache.for_display(
                    &codex_usage::codex_home(),
                    vibe_core::rate_limit::now_epoch(),
                    snapshot,
                    fresh_codex,
                );
            }
            snapshot.unwrap_or_else(|| ProviderRateLimit::empty(provider, RateLimitStatus::NoData))
        })
        .collect();
    CachedRateLimits {
        snapshots,
        refreshing: cache.refreshing || !ctx.launch_network_ready(),
        // Busy with no providers means the startup proxy wait to the host.
        // If the user closed the last outstanding card, only its dispatched
        // group is finishing; the other enabled cards must not start spinning.
        providers: if cache.refreshing_providers.is_empty() {
            cache.active_group.clone()
        } else {
            cache.refreshing_providers.clone()
        },
        scope: cache.refresh_scope,
    }
}

/// A newly enabled card or changed credential is read even if the panel is
/// hidden. While startup waits for a proxy, return the current cards at once.
pub async fn after_settings_change(
    app: &Backend,
    scope: Option<RateLimitProvider>,
) -> Vec<ProviderRateLimit> {
    if !app.ctx().launch_network_ready() {
        app.refresh_quotas_after_change(scope);
        return cached_rate_limits(app).snapshots;
    }
    // Turning a card off dropped its snapshot. A concurrent read after it
    // was enabled can satisfy it; a credential/region change stays forced.
    read_after_change(app, scope.is_none(), scope).await
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn egress_pauses_are_reread_at_the_next_refresh_whatever_their_status() {
        use RateLimitLiveFailure::{EgressUnconfirmed, ProxyUnsupported};
        let snapshot =
            |provider, status, reason| ProviderRateLimit::failed(provider, status, None, reason);
        assert!(recheck_egress(&snapshot(
            RateLimitProvider::ClaudeCode,
            RateLimitStatus::Ok,
            EgressUnconfirmed
        )));
        assert!(recheck_egress(&snapshot(
            RateLimitProvider::Antigravity,
            RateLimitStatus::NoData,
            EgressUnconfirmed
        )));
        assert!(recheck_egress(&snapshot(
            RateLimitProvider::Grok,
            RateLimitStatus::Ok,
            EgressUnconfirmed
        )));
        assert!(!recheck_egress(&snapshot(
            RateLimitProvider::Antigravity,
            RateLimitStatus::NoData,
            ProxyUnsupported
        )));
    }

    #[test]
    fn antigravity_and_grok_are_reread_at_most_every_five_minutes() {
        assert_eq!(
            max_age(RateLimitProvider::Antigravity),
            Duration::from_secs(300)
        );
        assert_eq!(max_age(RateLimitProvider::Grok), Duration::from_secs(300));
        for provider in [
            RateLimitProvider::Codex,
            RateLimitProvider::ClaudeCode,
            RateLimitProvider::KimiCode,
            RateLimitProvider::ZCode,
        ] {
            assert_eq!(max_age(provider), Duration::from_secs(60));
        }
    }
}
