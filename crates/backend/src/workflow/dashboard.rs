use super::{UsageError, UsageSnapshot};
use crate::services::api_client;
use crate::{ActivityFilters, Backend, UsageQuery};
use chrono::{DateTime, Local, NaiveDate, SecondsFormat, TimeZone, Utc};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;
use tokio::{sync::watch, time::Instant};

type Answer = Result<Arc<Value>, String>;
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
    value: Option<Arc<Value>>,
    finished: Option<(Instant, Answer)>,
    pending: Option<Ticket>,
    stale_after_sync: bool,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Reason {
    Open,
    Select,
    Sync,
    Prefetch,
}

impl Entry {
    fn reusable(&self, reason: Reason) -> Option<&Answer> {
        let (at, result) = self.finished.as_ref()?;
        let seconds = match reason {
            Reason::Prefetch => 300,
            Reason::Sync => return None,
            Reason::Open | Reason::Select if self.stale_after_sync => return None,
            Reason::Select if result.is_err() => return None,
            Reason::Open | Reason::Select => 60,
        };
        (at.elapsed() < Duration::from_secs(seconds)).then_some(result)
    }
}

#[derive(Default)]
pub(crate) struct Dashboard {
    account: Option<Account>,
    generation: u64,
    zone: String,
    day: Option<NaiveDate>,
    // None means today, whose lower bound moves at local midnight.
    selected: Option<UsageQuery>,
    filters: ActivityFilters,
    last_open: Option<Instant>,
    entries: HashMap<Read, Entry>,
}
pub(crate) type Usage = Mutex<Dashboard>;

impl Dashboard {
    pub(super) fn clear_account(&mut self) {
        self.account = None;
        self.invalidate();
        self.filters.hostnames.clear();
    }

    fn invalidate(&mut self) {
        self.generation += 1;
        self.last_open = None;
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
            data: entry.value.as_deref()?.clone(),
        })
    }

    fn publish_read(&self, read: &Read, result: &Answer) {
        if let Some(filters) = &read.filters {
            let _ = self.emit("activity-updated", json!({
                "query": read.query, "filters": filters, "data": result.as_ref().ok().map(Arc::as_ref)
            }));
        } else {
            match result {
                Ok(data) => {
                    let _ = self.emit(
                        "usage-updated",
                        UsageSnapshot {
                            query: read.query.clone(),
                            data: (**data).clone(),
                        },
                    );
                }
                Err(error) => {
                    let _ = self.emit(
                        "usage-error",
                        UsageError {
                            query: read.query.clone(),
                            error: error.clone(),
                        },
                    );
                }
            }
        }
    }

    // Register both cache hits and in-flight work under the selection lock.
    // The foreground can display the last success while a stale entry refreshes.
    fn begin_read(&self, state: &mut Dashboard, read: Read, reason: Reason) -> Ticket {
        let entry = state.entries.entry(read.clone()).or_default();
        if let Some(result) = entry.reusable(reason).filter(|_| entry.pending.is_none()) {
            if reason != Reason::Prefetch {
                self.publish_read(&read, result);
            }
            return watch::channel(Some(result.clone())).1;
        }
        if reason != Reason::Prefetch {
            if let Some(value) = &entry.value {
                self.publish_read(&read, &Ok(value.clone()));
            }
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
                .await
                .map(Arc::new);
            let mut state = app.dashboard();
            if !owns_read(&state, generation, &read, &tx) {
                return;
            }
            let selected = state.selected(&read);
            let entry = state.entries.get_mut(&read).unwrap();
            entry.pending = None;
            entry.finished = Some((Instant::now(), result.clone()));
            if let Ok(value) = &result {
                entry.value = Some(value.clone());
            }
            if selected {
                app.publish_read(&read, &result);
            }
            tx.send_replace(Some(result));
        });
        ticket
    }

    fn pair(&self, state: &mut Dashboard, query: UsageQuery, reason: Reason) -> [Ticket; 2] {
        state
            .reads(&query)
            .map(|read| self.begin_read(state, read, reason))
    }

    pub fn panel_opened(&self, query: UsageQuery, filters: ActivityFilters) {
        self.refresh_quotas();
        let mut state = self.dashboard();
        state.select(query.clone());
        state.filters = filters;
        if state.account.is_none() {
            return;
        }
        let [usage, activity] = self.pair(&mut state, query, Reason::Open);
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
            let (usage, activity) = tokio::join!(answer(usage), answer(activity));
            if usage.is_ok() && activity.is_ok() {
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
                if waiting.is_none() {
                    let succeeded = [&usage, &activity].into_iter().all(|read| {
                        state
                            .entries
                            .get(read)
                            .and_then(|e| e.finished.as_ref())
                            .is_some_and(|(_, r)| r.is_ok())
                    });
                    if succeeded {
                        self.prefetch_shortcuts(&mut state, current);
                    }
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
                self.pair(state, query, Reason::Prefetch);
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
        let ticket = {
            let mut state = self.dashboard();
            state.select(query.clone());
            state.filters = filters;
            state.account.as_ref().ok_or("未配置")?;
            let [usage, _activity] = self.pair(&mut state, query, Reason::Select);
            usage
        };
        answer(ticket).await.map(|v| (*v).clone())
    }

    pub fn change_filters(&self, query: UsageQuery, filters: ActivityFilters) {
        let mut state = self.dashboard();
        if state.account.is_none() || state.query() != query || state.filters == filters {
            return;
        }
        state.filters = filters.clone();
        self.begin_read(
            &mut state,
            Read {
                query,
                filters: Some(filters),
            },
            Reason::Select,
        );
    }

    pub(crate) fn refresh_usage(&self, force: bool) {
        let mut state = self.dashboard();
        if state.account.is_none() {
            return;
        }
        let query = state.query();
        if force {
            for (read, entry) in &mut state.entries {
                if read.query != query {
                    entry.stale_after_sync = true;
                    entry.pending = None;
                }
            }
        }
        self.pair(
            &mut state,
            query,
            if force { Reason::Sync } else { Reason::Select },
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
                Reason::Select,
            )
        };
        answer(ticket).await.map(|v| (*v).clone())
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
