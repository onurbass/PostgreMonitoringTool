# TECHNICAL_DECISIONS.md

Each entry has the decision, why, and a source. Dates are when the decision was made.

## D1 - Slim scope: 4 projects instead of 9 (2026-11-17)
**Decision.** Use `Core`, `Infrastructure`, `App` and `Tests`. Drop Replay mode, the separate SimRunner, the Presentation
project, the per-mode databases (only a separate demo file) and the 12-scenario catalog (8 scenarios kept).
**Why.** The product owner asked for a tool that solves the problem without unnecessary complexity. Interfaces keep the same
testability.

## D2 - Target PostgreSQL 15 first; detect capabilities at runtime (2026-11-17)
**Decision.** The company cluster runs PostgreSQL 15. Code is written and tested for 15. On 16+ the tool auto-enables
`pg_stat_get_backend_subxact`. It also matches the `pg_stat_slru` row by both its PG15 name `Subtrans` and its PG17+ name
`subtransaction`.
**Facts.**
- PG15 has the LWLock events `SubtransBuffer` and `SubtransSLRU`. The IO event is `SLRURead` in 15 and `SlruRead` in 17;
  we store the raw string and normalize case-insensitively.
- `pg_stat_get_backend_subxact(backend_id)` exists only from 16. Its argument is the backend ID from
  `pg_stat_get_backend_idset()`, not a PID.
- 15 is supported until 2027-11-11 (latest minor: 15.20).

**Sources.**
- https://www.postgresql.org/docs/15/monitoring-stats.html
- https://www.postgresql.org/docs/17/monitoring-stats.html
- https://www.postgresql.org/docs/17/release-17.html
- https://www.postgresql.org/support/versioning/

## D3 - pg_blocking_pids only for Lock waiters (2026-11-17)
**Decision.** Evaluate it inside the activity query only `WHEN wait_event_type = 'Lock'`. De-duplicate the result. Treat
`0` as "prepared transaction".
**Why.** The docs warn that frequent calls take the lock manager's shared state exclusively for a short time. They also note
duplicates under parallel query and `0` for prepared transactions.
**Source.** https://www.postgresql.org/docs/15/functions-info.html

## D4 - Read-only enforced at connection level (2026-11-17)
**Decision.**
- Npgsql connection string `Options=-c default_transaction_read_only=on`.
- After connect, `SHOW default_transaction_read_only` must return `on`, otherwise refuse to monitor.
- Every statement is a constant in `SqlCatalog`, guarded by a test.
- There is no free-SQL feature.

**Why.** Starting a statement with `SELECT`/`WITH` alone is not a guarantee, because a `WITH` clause can contain
data-modifying statements. A read-only transaction rejects writes server-side.

**Sources.**
- https://www.npgsql.org/doc/connection-string-parameters.html
- https://www.postgresql.org/docs/15/runtime-config-client.html
- https://www.postgresql.org/docs/15/queries-with.html

## D5 - Session identity is (pid, backend_start) (2026-11-17)
**Why.** PIDs are reused by the OS. `backend_start` changes for a new backend.

## D6 - Visibility classification (2026-11-17)
**Decision.**
- **Full**: `rolsuper` or a member of `pg_read_all_stats`.
- **Partial**: otherwise, if any row is redacted (`query = '<insufficient privilege>'` or NULL state for other users).

We report visible and redacted row counts and never guess hidden ones.

**Source.** https://www.postgresql.org/docs/15/monitoring-stats.html (other users' rows show many NULL columns unless the
caller is a superuser or a member of `pg_read_all_stats`).

## D7 - Cumulative SLRU counters → rates with re-baseline (2026-11-17)
**Decision.** A rate is computed only between two samples that have the same `stats_reset`, the same
`pg_postmaster_start_time()`, the same server address, and non-decreasing counters. Otherwise the sample becomes the new
baseline and an event is recorded. The tool never calls `pg_stat_reset*`.

## D8 - One cluster incident, separate signals (2026-11-17)
**Decision.** Subtrans, Lock and other-LWLock are evaluated separately. A single open incident collects all signals that fire
while it is open, with the order in which they fired.
**Why.** The cluster is the shared resource, and the real screenshot shows Subtrans and Lock waits together in one event. Two
parallel incidents would produce two mails for one outage. The signals stay separate inside the incident, so they are not
reduced to one number.

## D9 - SQL text in e-mail (2026-11-17)
**Decision.** Include the SQL of the top suspects, truncated to 500 characters (configurable, can be set to 0). This is the
product owner's decision. SQL is stored in SQLite only for incident samples and is never written to log files.

## D10 - .NET 10 LTS with 10.0.x Microsoft packages (2026-11-17)
**Decision.** Use net10.0 / net10.0-windows and pin the Microsoft.* packages to 10.0.15.
**Why.** .NET 11 (Nov 2026) is STS. 11.x packages exist, but staying on the LTS line avoids pulling newer runtime
dependencies.
**Source.** https://dotnet.microsoft.com/platform/support/policy/dotnet-core

## D11 - Soft storage cap (2026-11-17)
**Decision.** Check `db + wal` size after writes, checkpoint the WAL, delete the oldest closed incidents, and never delete
open ones (thin them out instead).
**Why.** SQLite with WAL cannot guarantee a byte-exact hard cap.

## D13 - Lock detection first, Subtrans second (2026-11-17)
**Decision.** M1-M8 deliver lock detection end to end: sampling, chains, root blocker, incident, storage, mail, UI, guide.
Subtrans signals come in M9. The engine keeps signal families separate, so adding Subtrans later does not change the lock logic.
**Why.** Product owner priority.
**Lock wait time.** We use `now() - query_start` for a session whose `wait_event_type = 'Lock'`. This is the time since the
statement started, which is an upper bound of the lock wait. PG15 has no per-lock wait start in `pg_stat_activity`. The
`pg_locks.waitstart` column (PG14+) gives the exact time, but it requires a join on `pg_locks`, so it is deferred.
**Source.** https://www.postgresql.org/docs/15/view-pg-locks.html

## D14 - SQLite layout (2026-11-17)
**Decision.**
- Tables: `aggregate`, `incident`, `event`, `sample`, `session`, `sql_text`.
- Times are stored as Unix milliseconds (UTC). Enums are stored by name, so the file is readable in any SQLite browser.
- `PRAGMA auto_vacuum = INCREMENTAL` is set at creation, so retention deletes give space back. After deletes we run
  `incremental_vacuum` + `wal_checkpoint(TRUNCATE)`.
- Only sessions with a transaction or a non-idle state are stored per sample.

**Why.** Space comes back without a full `VACUUM`, and the files are easy to inspect by hand. Idle sessions are most of the
rows but carry no lock evidence.
**Source.** https://www.sqlite.org/pragma.html#pragma_auto_vacuum

## D15 - Live connection details (2026-11-17)
**Decision.**
- One pooled Npgsql data source (exactly 1 connection) using `Options=-c default_transaction_read_only=on -c statement_timeout=3000`,
  a 4 s client command timeout and the application name `PgMonitor (read-only)`, so the DB team can see and identify the
  monitor.
- Every new connection runs `SHOW default_transaction_read_only`. Anything other than `on` refuses monitoring.
- Each sample runs two catalog statements: server identity, then activity.
- Rows are redacted when `query = '<insufficient privilege>'` or `state` is NULL. Visibility is Partial if any row is
  redacted, otherwise Full.
- Errors are reduced to a kind plus SQLSTATE. Exception messages are never logged, because they can contain host or
  user names.

**Why.** The server-side timeout protects the cluster even if the client is stuck. The application name makes the monitor
transparent to the DB team.

**What only the company run can confirm.** Real column types, the exact redaction behaviour of the account, and query
timings. These are checklist items C2-C5 in TEST_PLAN.md.

**Source.** https://www.npgsql.org/doc/connection-string-parameters.html

## D16 - Mail, outbox and runtime loop (2026-11-17)
**Decision.**
- Mails are queued in an SQLite `outbox` table (schema v2) with a dedupe key per event and sent by a separate loop.
- Retry backoff is 1, 2, 4 … 60 min; after 24 h the mail is marked Failed. Opened/Reopened and Closed are always sent;
  escalations are sent at most once per 10 min per incident.
- Mail text is Turkish plain text. Root blockers are labelled "şüpheli" (suspected). SQL is cut to `SqlMaxChars`.
  Demo mails start with `[SİMÜLASYON]` and are only written as `.eml` files.
- MailKit 5 changed `SmtpClient.SendAsync` to take a `SendRequest` (checked against the package XML docs).
- The monitor loop samples one at a time (no overlap). Intervals: see D18 (default 10 s healthy, 5 s during an incident), and exponential
  backoff up to 60 s while failing.
- A failure in storage or mail is logged by exception type only, and sampling continues.
- Settings (`settings.json`) contain no password field. Demo is the default mode, and demo and live use different SQLite
  files.

**Why.** A broken SMTP server or a full disk must never stop evidence collection. The dedupe key makes re-processing safe.

## D17 - WPF app (2026-11-17)
**Decision.**
- A single window with three tabs: Pano (live), Olaylar (history from SQLite), Ayarlar.
- View models live in the App project, using CommunityToolkit.Mvvm.
- Closing the window hides it to the tray and monitoring continues. "Çıkış" in the tray menu stops monitoring.
- Only one instance runs (named mutex).
- Demo mode samples every 0.5 s, about 10× real time, so an incident appears within a minute. The engine uses sample
  time, so this changes nothing in the logic.
- Passwords go from the `PasswordBox` straight to the credential store and are never held in a view model.
- `--snapshot <dir>` renders each tab off-screen to PNG. This is a self-check without screen capture.
- `--data <dir>` uses another data folder, so the self-checks do not touch the user's data.

**Why.** The UI is a thin view over the tested pipeline. A separate Presentation project (D1) added nothing for one
window.

## D18 - Production safety limits (2026-11-17)
**Decision.** The tool runs from a personal initiative against production, so its footprint stays minimal and predictable:
- **Live sampling interval.** Default 10 s healthy and 5 s during an incident (was 5 s and 2 s). Configurable, with lower
  limits of 5 s and 2 s. The incident interval cannot be faster than the normal one.
- **Interval-dependent settings follow the interval.** The gap threshold is `max(30 s, 3 × interval)`, so slow sampling
  is never mistaken for sleep. The pre-incident buffer covers about 3 minutes. Backoff reaches at least `2 × interval`.
- **`pg_blocking_pids()` limit.** It is called for at most 50 Lock waiters per sample, the longest-waiting ones, ranked by
  `row_number() OVER (... ORDER BY query_start)` inside the same query. A large pile-up therefore costs at most 50 short
  lock-manager acquisitions per sample instead of one per waiter.
- **Connections.** Exactly one connection (`MaxPoolSize = 1`).
- **No retry on fatal errors.** After `AuthFailed` or `PermissionDenied` (including the read-only check failing), the
  source stops contacting the server until the user saves settings again. Repeated failed logins would fill the server
  log and could lock the account under a password policy.

**Load.** At the defaults, healthy operation is 2 light statements every 10 s (~17 k/day). They read only shared memory;
nothing touches user tables or takes heavyweight locks.

## D19 - Long transactions: show and record, no alert (2026-11-17)
**Decision.**
- A transaction open longer than `LongTransactionThreshold` (default 10 min, minimum 1 min) is tracked whether or not it
  blocks anyone. The criterion is `now - xact_start`, which also covers `idle in transaction`, because there
  `state_change >= xact_start`.
- Identity is `(pid, backend_start, xact_start)`.
- Storage: one row per transaction in `long_tx` (schema v3), written when it first crosses the threshold, updated at most
  once a minute when state, wait or statement changes, and closed when it is gone. The end is recorded as "session gone
  (finished or terminated, indistinguishable)" or "transaction ended, session continues". On restart, still-open rows are
  closed as "app closed – end not seen".
- Failed samples never end a tracked transaction. Redacted rows are ignored, because they have no `xact_start`.
- It never opens an incident and never sends mail (product owner's choice).
- The UI shows transaction, state and query durations side by side everywhere.

**Why.** A long, non-blocking transaction is the typical precursor of both lock pile-ups and Subtrans overflow, and the
product owner wants to see it after the DB team cleans up. Not alerting keeps the mail channel for real incidents. The
tracker reuses the existing activity query, so there is no extra load.

## D20 - Record every lock wait ≥ 5 s; persistent event list (2026-11-17)
**Decision.**
- Every heavyweight-lock wait of at least `RecordLockWaitsFrom` (default 5 s, minimum 1 s) is recorded, including waits
  that never open an incident.
- Identity is `(pid, backend_start, query_start)` of the waiting statement. Each record holds the direct blockers, the
  root found by following "blocked by" upwards (cycle-safe), the root's state, user, client, transaction start and SQL,
  and the waiter's SQL.
- Storage: one row per wait in `lock_wait` (schema v4). The row is written when the wait reaches the minimum, updated at
  most once a minute while it lasts, and closed with "wait ended" or "session gone".
- The dashboard's "Son olaylar" list is read from the SQLite `event` table (including events outside incidents), so it
  survives restarts and settings changes. Events outside incidents follow the incident retention.
- Fix in the same change: the long-transaction and lock-wait records now refresh `last_seen` at least once a minute.
  Before, a long wait kept its first-seen duration in storage until it ended. Found by a test.

**Why.** The product owner saw a lock wait appear and vanish from the dashboard with no trace. These records stay local
and add no query or session to the server.

## D21 - Company SQL alarm for lock culprits (2026-11-18)
**Decision.**
- The product owner is in the governance team and can request SQL alarms from the company monitoring team (form: SQL,
  read-only user, condition, frequency). The lock alarm is therefore also delivered as a SQL for that process, in
  addition to the local tool. The monitoring team's service account replaces the personal account.
- Rule: a session that blocks a lock waiter (`pg_blocking_pids`), is not itself waiting for a lock, and has had its
  transaction open for at least N seconds, with a waiter that has waited at least M seconds. Result: one row per database of the
  blocker (the app name is derived from it). A single level, M=30 and N=120 (the product owner decided against a second
  level; the first version had an early and a critical level at 30/120 and 60/180). The product owner's existing
  practice is a 5-minute kill script in the apps, so the alarm stays below 5 minutes and fires first. It is first defined
  for the owner's own team at a low severity as a test, then raised.
- Compared with the first query shown to the product owner, the final SQL:
  - adds the waiter condition (`w.query_start` at least 30 s ago);
  - adds the columns `max_blocker_tx_seconds` and `max_wait_seconds`;
  - has no trailing semicolon;
  - tests the blocker's **transaction age** (`xact_start`) instead of its state duration (`state_change`).
- Why transaction age, not state duration (2026-11-18, revised). The first version used the blocker's state duration, as
  the product owner observed that stuck sessions are the usual culprit. Reviewing another AI's recursive query showed a gap:
  a session that keeps running statements inside a long transaction resets `state_change` on every statement, so a
  state-duration rule never fires, even though its row locks are held until the transaction ends. The first screenshot
  shows exactly this (transaction open 1:43 h, state 1 s). Locks live as long as the transaction, so `xact_start` is the
  closest available measure of "how long it has been locking". For an `idle in transaction` session
  `xact_start <= state_change`, so every case the old rule caught is still caught. State duration stays as an output column
  to tell stuck sessions (state ≈ transaction) from busy ones (state ≪ transaction).
- Not taken from the recursive query:
  - `pg_locks.waitstart`: it gives an exact wait start, but it means reading the whole lock table every minute, and the
    docs warn about frequent reads. For Mendix row-lock waits `query_start` is close enough.
  - The recursive chain walk: it only changes the waiter count, not when the alarm fires.
  - The LEFT JOIN that keeps prepared transactions: they are not used here and have no session to report.
  - Blocker SQL text, IP and user in the alarm: the product owner only needs the database name, and SQL text in an SCC
    message raises data-classification questions.
  Instead, that query is suggested as a manual detail query to run once after an alarm.
- This SQL is **not** in `SqlCatalog` and the application never sends it to a server (SqlCatalog stays the only
  executable SQL). `AlarmQuery.Evaluate` mirrors it in C# for the demo preview tab, the scenario tests and a live
  cross-check. The mirror does not prove the SQL; a guard test only checks that the generated SQL is read-only.
- Scenario tests simulate a once-a-minute poll. Findings: a single-sample blip fires the alarm once, and flapping
  short chains fire it in isolated minutes only. Hence the recommendation to ask for "N consecutive checks".
- Hidden sessions (no `pg_read_all_stats`) are invisible to the SQL, so the alarm stays silent for them; the service account
  needs `pg_monitor`.
- Safe validation on a real database: two sessions and `pg_advisory_xact_lock` on an arbitrary number. This touches no table.
  Steps are in docs/ALARM_REQUEST.md.

## D23 - Security review: mail and alarm preview removed, packaging for a bank laptop (2026-12-01)
**Decision.**
- **E-mail removed** (product owner). The company's own alarm system (docs/ALARM_REQUEST.md) does notifications; this tool
  keeps and exports evidence. Gone: the Notifications code, MailKit/MimeKit, the SMTP credential target, the e-mail
  settings, the Pano mail line and the demo mail folder. Incidents still raise a local tray notification.
  - Data safety: the SQLite schema stays at v4; the `outbox` table is kept (unused) so existing files open unchanged.
    An old `settings.json` with an `Email` section still loads (the section is ignored; covered by a test).
  - Side effect: the only outbound connection is PostgreSQL. SQL text no longer leaves the laptop by mail.
- **Alarm preview tab removed** (product owner), with `AlarmQuery` and its tests. The alarm SQL stays documented in
  docs/ALARM_REQUEST.md.
- **Supply chain:** per-project `packages.lock.json` and NuGet audit (direct and transitive, all severities, as errors).
- **Packaging:** the company laptop runs a Release, self-contained, single-file publish (exe and six native DLLs, nothing
  extracted to %TEMP%) from an admin-only folder, allowed by hash or path; not `dotnet run` from a git clone (needs the
  SDK, downloads packages, changes the exe on every build). Exe file details (product, description, version) are set.
  docs/USER_GUIDE.md section 3a holds the whitelist request.
- The tray icon is the generic application icon, not a shield (this is not a security product).

**Review findings kept as recommendations (no code change):** the public GitHub repository should be made private or moved
to the company's Git; PostgreSQL SSL should be `Require` (or `VerifyFull` with the company CA) instead of the `Prefer`
default; stored evidence and exports contain SQL text, so disk encryption and internal-only sharing apply.

## D22 - UI restyle, full SQL, export and backup (2026-11-29)
**Decision.**
- **No data is touched.** The database schema stays at v4; the change is UI and export code only. Existing `monitor.db` files
  open as before.
- **Full SQL in grids.** The SQL columns are no longer cut at 160 characters and no longer a star column, which could never
  scroll. They are `SizeToCells` (minimum 420 px), so the grid's horizontal scroll bar appears as soon as a query is wider
  than the grid; the selected row's SQL is also shown wrapped in a box below.
- **Export engine** in `PgMonitor.Infrastructure/Export` (tested, no UI types):
  - `CsvWriter`: UTF-8 with BOM, `;` separator (Turkish Excel), CRLF; cells starting with `= + - @ TAB CR` are prefixed
    with an apostrophe unless they are numbers (CSV injection from SQL text or names taken from a database).
  - `Exports`: incident list, events, every session of every sample, lock waits, long transactions. Full SQL, durations in
    seconds, local times.
  - `IncidentReport`: self-contained HTML per incident; everything from the database is HTML-encoded.
  - The App's `ExportService` only asks for a file or folder (WPF dialogs) and writes; it never writes to the database.
- **Backup**: `SqliteMonitorStore.BackupTo` uses the SQLite online backup into a temp file, switches the copy to
  `journal_mode = DELETE` (one self-contained file), runs `PRAGMA integrity_check` and then moves it into place. It refuses
  to write over the live database. Monitoring is not paused.
- **Archive** of all incidents writes into a new sub-folder and removes nothing.
- Labels (severity, status, phase, event) are shared between the screens and the exports (`ExportLabels`).
- Styling: custom templates for buttons, text boxes, tabs and data grids in `App.xaml` (no third-party library); severity,
  status and `idle in transaction` are coloured. The Pano tab scrolls vertically instead of squeezing its tables.

**Why.** The product owner could not see full queries, wanted a cleaner UI, and has accumulated data that must not be lost;
sharing evidence (the incident report, CSV for Excel) is a core use of the tool.

**Not verified.** The SaveFileDialog and folder dialog flows and the Explorer "show file" button were not exercised by a
test (they need user interaction); the content they write is covered by tests.

## D12 - Laptop operation (2026-11-17)
**Decision.**
- Gaps from sleep or network loss are recorded and never treated as recovery.
- Optionally the app keeps the PC awake on AC power via `SetThreadExecutionState`. This is a process-scoped request; no
  system settings change.
