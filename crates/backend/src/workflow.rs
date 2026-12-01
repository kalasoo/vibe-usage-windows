use crate::services::{
    api_client, cursor_login, diagnostics, rate_limits, sync_engine, sync_history::SyncTrigger,
    updater,
};
use crate::state::UpdateChannel;
use crate::{ActivityFilters, Backend, UpdateInfo, UsageQuery};
use async_trait::async_trait;
use serde::Serialize;
use serde_json::Value;
use std::time::Duration;
use vibe_core::quota_product::ZCodeQuotaRegion;
use vibe_core::{ProviderRateLimit, RateLimitProvider};

// Clock and I/O boundaries: tests drive Tokio's paused clock and record the
// operations which would have reached the client or a managed subprocess.
#[async_trait]
pub(crate) trait Network: Send + Sync {
    fn now_ms(&self) -> u64 {
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis() as u64
    }
    async fn proxy_ready(&self, app: &Backend);
    async fn usage(
        &self,
        app: &Backend,
        url: &str,
        key: &str,
        query: &UsageQuery,
        filters: Option<&ActivityFilters>,
    ) -> Result<Value, String>;
    async fn quotas(
        &self,
        app: &Backend,
        due: &[RateLimitProvider],
        region: ZCodeQuotaRegion,
        publish: &mut (dyn FnMut(Vec<ProviderRateLimit>) + Send),
    );
    async fn sync(&self, app: &Backend) -> sync_engine::CliRun;
    async fn update(
        &self,
        app: &Backend,
        channel: UpdateChannel,
    ) -> Result<Option<UpdateInfo>, String>;
    fn cursor_support(&self, app: &Backend);
    async fn diagnostics(&self, app: &Backend) -> String;
}

pub(crate) struct Live;

#[cfg(test)]
mod tests;

#[async_trait]
impl Network for Live {
    async fn proxy_ready(&self, app: &Backend) {
        let urls = crate::system_proxy::launch_probe_urls(&app.ctx().config.load_api_url());
        if !crate::system_proxy::wait_for_launch_proxy(urls).await {
            log::info!("login launch: proxy wait reached its deadline");
        }
    }
    async fn usage(
        &self,
        app: &Backend,
        url: &str,
        key: &str,
        query: &UsageQuery,
        filters: Option<&ActivityFilters>,
    ) -> Result<Value, String> {
        api_client::fetch_usage(&app.ctx().http, url, key, query, filters)
            .await
            .map_err(|e| e.to_string())
    }
    async fn quotas(
        &self,
        app: &Backend,
        due: &[RateLimitProvider],
        region: ZCodeQuotaRegion,
        publish: &mut (dyn FnMut(Vec<ProviderRateLimit>) + Send),
    ) {
        rate_limits::read_due(app, due, region, publish).await
    }
    async fn sync(&self, app: &Backend) -> sync_engine::CliRun {
        sync_engine::run_cli_sync(app).await
    }
    async fn update(
        &self,
        app: &Backend,
        channel: UpdateChannel,
    ) -> Result<Option<UpdateInfo>, String> {
        updater::fetch_update(
            &app.ctx().http,
            &app.options().version,
            channel,
            channel.manifest_url(),
        )
        .await
    }
    fn cursor_support(&self, app: &Backend) {
        cursor_login::check_support(app);
    }
    async fn diagnostics(&self, app: &Backend) -> String {
        diagnostics::text(&diagnostics::collect(app).await)
    }
}

#[derive(Clone, Serialize)]
pub struct UsageSnapshot {
    pub query: UsageQuery,
    pub data: Value,
}

#[derive(Serialize)]
struct UsageError {
    query: UsageQuery,
    error: String,
}

pub(crate) mod dashboard;
pub(crate) use dashboard::Usage;

impl Backend {
    pub(crate) fn start_network(&self) {
        let linked = self.ctx().config.is_configured();
        if linked {
            crate::services::scheduler::start(self.clone());
        }
        if updater::available() {
            let app = self.clone();
            self.spawn(async move {
                loop {
                    let _ = updater::check(&app, true).await;
                    tokio::time::sleep(Duration::from_secs(24 * 3600)).await;
                }
            });
        }
        let quotas = !self
            .ctx()
            .settings
            .lock()
            .unwrap()
            .selected_quota_product_ids
            .is_empty();
        if self.options().autostart && (linked || quotas) {
            let app = self.clone();
            self.spawn(async move {
                app.0.network.proxy_ready(&app).await;
                app.ctx().launch_network.send_replace(true);
            });
        } else {
            self.ctx().launch_network.send_replace(true);
        }
        if linked {
            self.refresh_usage(false);
        }
        if quotas {
            self.refresh_quotas();
        }
    }

    // Closing or preloading a window, showing About and reading settings
    // are local operations. There is no visibility-driven poller.
    pub fn settings_shown(&self) {
        let app = self.clone();
        self.spawn(async move {
            app.ctx().wait_launch_network().await;
            app.0.network.cursor_support(&app);
        });
    }

    pub(crate) async fn quotas(&self, force: bool) -> Vec<ProviderRateLimit> {
        rate_limits::get_rate_limits(self, force, None).await
    }

    pub(crate) fn refresh_quotas_after_change(&self, scope: Option<RateLimitProvider>) {
        let app = self.clone();
        self.spawn(async move {
            rate_limits::read_after_change(&app, false, scope).await;
        });
    }

    pub(crate) fn refresh_quotas(&self) {
        let app = self.clone();
        self.spawn(async move {
            app.quotas(false).await;
        });
    }

    pub(crate) async fn sync(&self, trigger: SyncTrigger) {
        sync_engine::run_sync(self.clone(), trigger).await;
    }

    pub(crate) fn reset_sync_state(&self) -> Result<(), String> {
        self.ctx()
            .update_settings(|s| s.last_successful_sync_at = None)?;
        *self.ctx().sync_state.lock().unwrap() = Default::default();
        self.0.usage.lock().unwrap().clear_account();
        Ok(())
    }
}
