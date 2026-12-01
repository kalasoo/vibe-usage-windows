//! Service layer for the native Windows app. Call from the host's Tokio runtime.
pub mod commands;
mod egress_check;
mod process_lifecycle;
mod process_utils;
mod services;
mod state;
mod system_proxy;
mod workflow;

pub use egress_check::EgressMode;
// The native adapter shares these wire types and the backend's runtime.
pub use {serde, serde_json, tokio};
use serde::Serialize;
use serde_json::Value;
pub use services::api_client::{ActivityFilters, UsageQuery};
pub use services::auto_launch::launched_at_login;
pub use services::cursor_login::LoginStatus;
pub use services::rate_limits::CachedRateLimits;
pub use services::sync_history::SyncRecord;
pub use services::zcode_credentials::ZCodeCredentialStatus;
pub use state::{AppSettings, SyncState, SyncStatus, UpdateInfo};
use std::future::Future;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use tokio::task::{AbortHandle, JoinSet};
use vibe_core::config::ConfigManager;
pub use workflow::UsageSnapshot;

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Options {
    pub roaming_config: PathBuf,
    pub local_data: PathBuf,
    pub resources: PathBuf,
    pub version: String,
    pub app_build: Option<String>,
    pub app_commit: Option<String>,
    pub autostart: bool,
    #[serde(default)]
    pub classic: bool,
}

pub trait Host: Send + Sync {
    /// Post to the UI thread. Callbacks may arrive before initialize returns.
    fn event(&self, name: &str, payload: Value);
    /// Opt in to snapshots and the actual read scope on both refresh edges.
    /// Existing hosts receive their original start (null) and finish (rows).
    fn rate_limits_updated(&self, mut snapshot: Value) {
        let payload = if snapshot["refreshing"] == true {
            Value::Null
        } else {
            snapshot["snapshots"].take()
        };
        self.event("rate-limits-updated", payload);
    }
    fn request_exit(&self);
}

#[derive(Clone)]
pub struct Backend(Arc<Inner>);

struct Inner {
    codex_cache: services::codex_usage::SnapshotCache,
    options: Options,
    host: Arc<dyn Host>,
    events: tokio::sync::mpsc::UnboundedSender<(&'static str, Value)>,
    ctx: state::AppCtx,
    network: Arc<dyn workflow::Network>,
    tasks: Mutex<Option<JoinSet<()>>>,
    usage: workflow::Usage,
    shutdown: tokio::sync::OnceCell<bool>,
}

impl Backend {
    /// Contract-test DLL only. No discovery, credential access, processes or
    /// startup tasks. The adapter admits only local fixture commands.
    #[cfg(feature = "ffi-fixtures")]
    pub fn initialize_fixture(options: Options, host: Arc<dyn Host>) -> Self {
        let config = ConfigManager::with_dir(options.roaming_config.join("cli"), false);
        Self::new(options, host, config, Arc::new(workflow::Live))
    }

    pub fn initialize(options: Options, host: Arc<dyn Host>) -> Self {
        Self::initialize_with(
            options,
            host,
            ConfigManager::new(state::IS_DEV),
            Arc::new(workflow::Live),
            |app| {
                if let Some(selected) = commands::initialize_quota_selection(app.ctx()) {
                    services::test_diagnostics::record_selection_initialized(app.options(), selected);
                }
                services::auto_launch::migrate_run_value();
                services::claude_usage::set_bundled_node(services::sync_engine::bundled_node(app));
            },
            |app| {
                let _ = services::rate_limits::statusline_hook(app).retire_legacy();
            },
        )
    }

    fn initialize_with(
        options: Options,
        host: Arc<dyn Host>,
        config: ConfigManager,
        network: Arc<dyn workflow::Network>,
        prepare_local: impl FnOnce(&Backend),
        retire_legacy: impl FnOnce(&Backend) + Send + 'static,
    ) -> Self {
        let app = Self::new(options, host, config, network);
        prepare_local(&app);
        // Resolving the old hook's Node command may synchronously run node -v.
        let worker = app.clone();
        // Track the async waiter so shutdown can cancel it while node -v finishes.
        app.spawn(async move {
            let _ = tokio::task::spawn_blocking(move || retire_legacy(&worker)).await;
        });
        app.start_network();
        app
    }

    fn new(
        options: Options,
        host: Arc<dyn Host>,
        config: ConfigManager,
        network: Arc<dyn workflow::Network>,
    ) -> Self {
        let ctx = state::AppCtx::with_config(
            options.roaming_config.clone(),
            config,
            !options.autostart,
            &options.version,
        );
        let (events, mut pending) = tokio::sync::mpsc::unbounded_channel();
        let usage = Mutex::new(workflow::dashboard::Dashboard::new(options.classic));
        let app = Self(Arc::new(Inner {
            codex_cache: services::codex_usage::SnapshotCache::new(
                options.local_data.join("codex-rate-limits.json"),
            ),
            options,
            host: host.clone(),
            events,
            ctx,
            network,
            usage,
            tasks: Mutex::new(Some(JoinSet::new())),
            shutdown: Default::default(),
        }));
        // Never enter host code under a service's state/credentials lock.
        app.spawn(async move {
            while let Some((name, payload)) = pending.recv().await {
                if name == "rate-limits-updated" {
                    host.rate_limits_updated(payload);
                } else {
                    host.event(name, payload);
                }
            }
        });
        app
    }

    fn options(&self) -> &Options {
        &self.0.options
    }
    fn ctx(&self) -> &state::AppCtx {
        &self.0.ctx
    }

    fn spawn(&self, future: impl Future<Output = ()> + Send + 'static) -> Option<AbortHandle> {
        let mut tasks = self.0.tasks.lock().unwrap();
        let tasks = tasks.as_mut()?;
        while tasks.try_join_next().is_some() {}
        Some(tasks.spawn(future))
    }

    fn emit(&self, name: &'static str, payload: impl Serialize) -> Result<(), serde_json::Error> {
        let _ = self.0.events.send((name, serde_json::to_value(payload)?));
        Ok(())
    }

    fn request_exit(&self) {
        self.0.host.request_exit();
    }

    /// The host stops admitting commands before closing. False means child
    /// termination could not be confirmed within the supervisor's deadline.
    pub async fn shutdown(&self) -> bool {
        *self
            .0
            .shutdown
            .get_or_init(|| async {
                process_lifecycle::begin_shutdown();
                let tasks = self.0.tasks.lock().unwrap().take();
                let drain = tokio::task::spawn_blocking(process_lifecycle::finish_shutdown);
                if let Some(mut tasks) = tasks {
                    tasks.shutdown().await;
                }
                drain.await.unwrap_or(false)
            })
            .await
    }
}
