use super::{UsageError, UsageSnapshot};
use crate::services::api_client;
use crate::{ActivityFilters, Backend, UsageQuery};
use chrono::{DateTime, Local, NaiveDate, SecondsFormat, TimeZone, Utc};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;
use tokio::{sync::watch, time::Instant};

struct CachedValue {
    id: u64,
    data: Value,
}

impl CachedValue {
    fn panel_usage(&self) -> Value {
        let mut data = self.data.clone();
        if let Some(fields) = data.as_object_mut() {
            fields.insert("desktopReadId".into(), self.id.into());
        }
        data
    }
}

type Answer = Result<Arc<CachedValue>, String>;
type Ticket = watch::Receiver<Option<Answer>>;
type Account = (String, String);

#[derive(Clone, PartialEq, Eq, Hash)]
struct Read {
    query: UsageQuery,
    // None reads all buckets; even an empty filter set reads server-side activity.
    filters: Option<ActivityFilters>,
}

#[derive(Default)]
struct Entry {
    value: Option<Arc<CachedValue>>,
    finished: Option<(Instant, Answer)>,
    pending: Option<Ticket>,
    stale_after_sync: bool,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Reason {
    Open,
    Select(Option<u64>),
    Sync,
    Prefetch,
}

impl Entry {
    fn reusable(&self, reason: Reason) -> Option<&Answer> {
        let (at, result) = self.finished.as_ref()?;
        let seconds = match reason {
            Reason::Prefetch => 300,
            Reason::Sync => return None,
            Reason::Open | Reason::Select(_) if self.stale_after_sync => return None,
            Reason::Select(_) if result.is_err() => return None,
            Reason::Open | Reason::Select(_) => 60,
        };
        (at.elapsed() < Duration::from_secs(seconds)).then_some(result)
    }
}

#[derive(Default)]
pub(crate) struct Dashboard {
    classic: bool,
    account: Option<Account>,
    generation: u64,
    zone: String,
    day: Option<NaiveDate>,
    // None means today, whose lower bound moves at local midnight.
    selected: Option<UsageQuery>,
    filters: ActivityFilters,
    last_open: Option<Instant>,
    host_context: Option<u64>,
    entries: HashMap<Read, Entry>,
    last_read_id: u64,
}
pub(crate) type Usage = Mutex<Dashboard>;

impl Dashboard {
    pub(crate) fn new(classic: bool) -> Self {
        Self {
            classic,
            selected: classic.then_some(UsageQuery::Days { days: 1 }),
            ..Self::default()
        }
    }

    pub(super) fn clear_account(&mut self) {
        self.account = None;
        self.invalidate();
        self.filters.hostnames.clear();
    }

    fn invalidate(&mut self) {
        self.generation += 1;
        self.last_open = None;
        self.host_context = None;
        self.entries.clear();
    }

    fn today(&self) -> UsageQuery {
        let midnight = self.day.unwrap().and_hms_opt(0, 0, 0).unwrap();
        // Some zones advance the clock at midnight.
        let start = (0..)
            .find_map(|minute| {
                Local
                    .from_local_datetime(&(midnight + chrono::Duration::minutes(minute)))
                    .earliest()
            })
            .unwrap();
        UsageQuery::From {
            from_iso: start.to_utc().to_rfc3339_opts(SecondsFormat::Millis, true),
        }
    }

    fn query(&self) -> UsageQuery {
        self.selected.clone().unwrap_or_else(|| self.today())
    }

    fn select(&mut self, query: UsageQuery) {
        self.selected = (query != self.today()).then_some(query);
    }

    fn selected(&self, read: &Read) -> bool {
        read.query == self.query() && read.filters.as_ref().is_none_or(|f| f == &self.filters)
    }

    fn reads(&self, query: &UsageQuery) -> [Read; 2] {
        [None, Some(self.filters.clone())].map(|filters| Read {
            query: query.clone(),
            filters,
        })
    }
}

async fn answer(mut ticket: Ticket) -> Answer {
    ticket
        .wait_for(|v| v.is_some())
        .await
        .map_err(|_| "读取已取消".to_string())?
        .as_ref()
        .unwrap()
        .clone()
}

impl Backend {
    fn dashboard(&self) -> MutexGuard<'_, Dashboard> {
        let mut state = self.0.usage.lock().unwrap();
        let account = api_client::linked_account(&self.ctx().config);
        let zone = iana_time_zone::get_timezone().unwrap_or_else(|_| "UTC".into());
        if state.account != account {
            state.clear_account();
            state.account = account;
        }
        if state.zone != zone {
            state.invalidate();
            state.zone = zone;
        }
        let now = DateTime::<Utc>::from_timestamp_millis(self.0.network.now_ms() as i64).unwrap();
        let day = now.with_timezone(&Local).date_naive();
        if state.day != Some(day) {
            state.entries.retain(|r, _| {
                !matches!(
                    r.query,
                    UsageQuery::From { .. } | UsageQuery::Days { days: 1 }
                )
            });
            state.last_open = None;
            state.host_context = None;
            state.day = Some(day);
        }
        state
    }

    pub fn cached_usage(&self) -> Option<UsageSnapshot> {
        let state = self.dashboard();
        let query = state.query();
        let entry = state.entries.get(&Read {
            query: query.clone(),
            filters: None,
        })?;
        Some(UsageSnapshot {
            query,
            data: entry.value.as_ref()?.panel_usage(),
        })
    }

    fn publish_read(&self, read: &Read, result: &Answer, context: Option<u64>) {
        let (name, mut payload) = match (&read.filters, result) {
            (Some(filters), _) => (
                "activity-updated",
                json!({
                    "query": read.query,
                    "filters": filters,
                    "desktopReadId": result.as_ref().ok().map(|v| v.id),
                    "data": result.as_ref().ok().map(|v| &v.data)
                }),
            ),
            (None, Ok(value)) => {
                let mut payload = json!({"query": read.query});
                payload["data"] = value.panel_usage();
                ("usage-updated", payload)
            }
            (None, Err(error)) => (
                "usage-error",
                json!(UsageError {
                    query: read.query.clone(),
                    error: error.clone()
                }),
            ),
        };
        if let Some(context) = context {
            payload["context"] = context.into();
        }
        let _ = self.emit(name, payload);
    }

    // Register both cache hits and in-flight work under the selection lock.
    // The foreground can display the last success while a stale entry refreshes.
    fn begin_read(&self, state: &mut Dashboard, read: Read, reason: Reason) -> Ticket {
        let entry = state.entries.entry(read.clone()).or_default();
        let publish_cached = |result: &Answer| {
            if reason == Reason::Prefetch {
                return;
            }
            if read.filters.is_none()
                && matches!((reason, result), (Reason::Select(Some(id)), Ok(v)) if id == v.id)
            {
                return;
            }
            self.publish_read(&read, result, state.host_context);
        };
        if let Some(result) = entry.reusable(reason).filter(|_| entry.pending.is_none()) {
            publish_cached(result);
            return watch::channel(Some(result.clone())).1;
        }
        if let Some(value) = &entry.value {
            publish_cached(&Ok(value.clone()));
        }
        if let Some(ticket) = &entry.pending {
            return ticket.clone();
        }
        let (tx, ticket) = watch::channel(None);
        entry.pending = Some(ticket.clone());
        entry.stale_after_sync = false;
        let generation = state.generation;
        let app = self.clone();
        self.spawn(async move {
            app.ctx().wait_launch_network().await;
            let account = {
                let state = app.dashboard();
                if !owns_read(&state, generation, &read, &tx) {
                    return;
                }
                state.account.clone()
            };
            let Some((url, key)) = account else { return };
            let result = app
                .0
                .network
                .usage(&app, &url, &key, &read.query, read.filters.as_ref())
                .await;
            let mut state = app.dashboard();
            if !owns_read(&state, generation, &read, &tx) {
                return;
            }
            let selected = state.selected(&read);
            let context = state.host_context;
            state.last_read_id += 1;
            let result = result.map(|data| Arc::new(CachedValue { id: state.last_read_id, data }));
            let entry = state.entries.get_mut(&read).unwrap();
            entry.pending = None;
            entry.finished = Some((Instant::now(), result.clone()));
            if let Ok(value) = &result {
                entry.value = Some(value.clone());
            }
            if selected {
                app.publish_read(&read, &result, context);
            }
            tx.send_replace(Some(result.clone()));
            drop(state);
            // The host also needs a foreground result when the user clicked away before it finished.
            if !selected {
                if let (Some(context), Ok(value)) = (context, result) {
                    let payload = if let Some(filters) = read.filters {
                        json!({"context":context, "activity":{"query":read.query, "filters":filters, "desktopReadId":value.id, "data":value.data}})
                    } else {
                        json!({"context":context, "usage":{"query":read.query, "data":value.panel_usage()}})
                    };
                    let _ = app.emit("shortcut-ready", payload);
                }
            }
        });
        ticket
    }

    fn read_period(
        &self,
        state: &mut Dashboard,
        query: UsageQuery,
        reason: Reason,
    ) -> (Ticket, Option<Ticket>) {
        let [usage, activity] = state.reads(&query);
        let usage = self.begin_read(state, usage, reason);
        let activity = (!state.classic).then(|| self.begin_read(state, activity, reason));
        (usage, activity)
    }

    pub fn panel_opened(&self, query: UsageQuery, filters: ActivityFilters) {
        self.panel_opened_for_host(query, filters, None, false)
    }

    pub fn panel_opened_for_host(
        &self,
        query: UsageQuery,
        filters: ActivityFilters,
        context: Option<u64>,
        classic: bool,
    ) {
        self.refresh_quotas();
        let mut state = self.dashboard();
        state.host_context = context;
        state.classic = classic;
        state.select(query.clone());
        state.filters = filters;
        if state.account.is_none() {
            return;
        }
        let (usage, activity) = self.read_period(&mut state, query, Reason::Open);
        let Some(activity) = activity else {
            state.last_open = None;
            return;
        };
        if state
            .last_open
            .is_some_and(|t| t.elapsed() < Duration::from_secs(60))
        {
            return;
        }
        let opened = Instant::now();
        state.last_open = Some(opened);
        let generation = state.generation;
        let app = self.clone();
        self.spawn(async move {
            let (usage, _) = tokio::join!(answer(usage), answer(activity));
            if usage.is_ok() {
                app.prefetch(opened, generation).await;
            }
        });
    }

    async fn prefetch(&self, opened: Instant, generation: u64) {
        loop {
            let waiting = {
                let mut state = self.dashboard();
                if state.last_open != Some(opened) || state.generation != generation {
                    return;
                }
                let current = state.query();
                let [usage, activity] = state.reads(&current);
                let waiting = [&usage, &activity]
                    .into_iter()
                    .find_map(|read| state.entries.get(read)?.pending.clone());
                if waiting.is_none()
                    && state
                        .entries
                        .get(&usage)
                        .and_then(|e| e.finished.as_ref())
                        .is_some_and(|(_, r)| r.is_ok())
                {
                    self.prefetch_shortcuts(&mut state, current);
                }
                waiting
            };
            let Some(ticket) = waiting else { return };
            let _ = answer(ticket).await;
        }
    }

    fn prefetch_shortcuts(&self, state: &mut Dashboard, current: UsageQuery) {
        let shortcuts = std::iter::once(state.today())
            .chain([1, 7, 30, 90].map(|days| UsageQuery::Days { days }));
        let mut periods = 0;
        for query in shortcuts.filter(|q| *q != current) {
            let needed = state.reads(&query).iter().any(|read| {
                state
                    .entries
                    .get(read)
                    .is_none_or(|e| e.pending.is_none() && e.reusable(Reason::Prefetch).is_none())
            });
            if needed {
                self.read_period(state, query, Reason::Prefetch);
                periods += 1;
                if periods == 4 {
                    break;
                }
            }
        }
    }

    pub async fn select_period(
        &self,
        query: UsageQuery,
        filters: ActivityFilters,
    ) -> Result<Value, String> {
        self.select_period_for_host(query, filters, None, None, false)
            .await
    }

    pub async fn select_period_for_host(
        &self,
        query: UsageQuery,
        filters: ActivityFilters,
        known: Option<u64>,
        context: Option<u64>,
        classic: bool,
    ) -> Result<Value, String> {
        let ticket = {
            let mut state = self.dashboard();
            state.classic = classic;
            if classic {
                state.last_open = None;
            }
            if context.is_some() {
                state.host_context = context;
            }
            state.select(query.clone());
            state.filters = filters;
            state.account.as_ref().ok_or("未配置")?;
            let (usage, _) = self.read_period(&mut state, query, Reason::Select(known));
            usage
        };
        answer(ticket).await.map(|v| {
            if known == Some(v.id) {
                Value::Null
            } else {
                v.panel_usage()
            }
        })
    }

    pub fn change_filters(&self, query: UsageQuery, filters: ActivityFilters) {
        let mut state = self.dashboard();
        if state.classic || state.account.is_none() || state.query() != query || state.filters == filters
        {
            return;
        }
        state.filters = filters.clone();
        self.begin_read(
            &mut state,
            Read {
                query,
                filters: Some(filters),
            },
            Reason::Select(None),
        );
    }

    pub(crate) fn refresh_usage(&self, force: bool) {
        let mut state = self.dashboard();
        if state.account.is_none() {
            return;
        }
        let query = state.query();
        if force {
            let current_reads = state.reads(&query);
            for (read, entry) in &mut state.entries {
                if !current_reads.contains(read) {
                    entry.stale_after_sync = true;
                    entry.pending = None;
                }
            }
        }
        self.read_period(
            &mut state,
            query,
            if force {
                Reason::Sync
            } else {
                Reason::Select(None)
            },
        );
    }

    // Preserve the existing single-endpoint fetch_usage ABI.
    pub(crate) async fn select_usage(&self, query: UsageQuery) -> Result<Value, String> {
        self.ctx().wait_launch_network().await;
        let ticket = {
            let mut state = self.dashboard();
            state.account.as_ref().ok_or("未配置")?;
            state.select(query.clone());
            self.begin_read(
                &mut state,
                Read {
                    query,
                    filters: None,
                },
                Reason::Select(None),
            )
        };
        answer(ticket).await.map(|v| v.data.clone())
    }
}

fn owns_read(
    state: &Dashboard,
    generation: u64,
    read: &Read,
    tx: &watch::Sender<Option<Answer>>,
) -> bool {
    state.generation == generation
        && state
            .entries
            .get(read)
            .and_then(|e| e.pending.as_ref())
            .is_some_and(|ticket| ticket.same_channel(&tx.subscribe()))
}
