# Dashboard Last Run and Status Fix Plan

> **Execution order: 2 of 3.** Independent of [JobErrorRowsInParameters-Plan.md](./JobErrorRowsInParameters-Plan.md) (1 of 3) and [JobPackageVersionHistory-Plan.md](./JobPackageVersionHistory-Plan.md) (3 of 3); no file is changed by more than one plan. It goes second because it is Web-only and read-only (no schema, no Agent or Scheduler change), and it fixes what users see on every visit to the dashboard.

## Summary

After **Run Now** on the dashboard card, **LAST RUN** keeps showing the last *scheduled* run, and the status badge stays **QUEUED**.

| # | Area | Reported / observed problem | Root cause (verified in code) |
|---|------|------------------|-------------------------------|
| L1 | Dashboard card, LAST RUN | Manual runs are not reflected | LAST RUN is the newest `JobSchedule.LastRun` ([Home.razor#L427-L432](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L427)). Only the Scheduler sets it ([Worker.cs#L335](../src/BlazorOrchestrator.Scheduler/Worker.cs#L335)). Run Now, webhooks and designer runs create a `JobInstance` under a disabled `"RunNow"` schedule and never touch `LastRun` ([JobManager.cs#L1269-L1296](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1269), [#L1364-L1392](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1364), [#L927-L951](../src/BlazorDataOrchestrator.Core/JobManager.cs#L927)) |
| L2 | Dashboard card, reload after Run Now | Even DB changes made elsewhere don't show until the page is reloaded | The Web `ApplicationDbContext` is registered with `AddDbContext` (scoped per Blazor circuit, [Program.cs#L109](../src/BlazorOrchestrator.Web/Program.cs#L109)). `JobService.GetJobsAsync` is a **tracking** query ([JobService.cs#L19-L32](../src/BlazorOrchestrator.Web/Services/JobService.cs#L19)), so a re-query returns the already-tracked `Job`/`JobSchedule` objects with their old values **(EF Core identity-resolution behavior, assumed from documented semantics)** |
| L3 | Dashboard card, status badge | Badge stuck on **QUEUED**; **Running** and **Error** never appear | Badge = `JobInError` → `JobInProcess` → `JobQueued` → `JobEnabled` ([Home.razor#L552-L559](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L552)). Only the Scheduler sets `JobQueued = true` ([Worker.cs#L330](../src/BlazorOrchestrator.Scheduler/Worker.cs#L330)) and nothing sets it back to `false` except Community import ([CommunityImportService.cs#L151](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L151)). No code sets `JobInProcess` or `JobInError` (search for `.JobInProcess =` / `.JobInError =` finds only the initial values in [JobService.cs#L55-L57](../src/BlazorOrchestrator.Web/Services/JobService.cs#L55)) |

**Fix:** derive both LAST RUN and the badge from each job's **newest `JobInstance`**, read with an untracked query on every load. The `JobInstance` row is the one record that every run source writes and the Agent and Scheduler keep up to date.

---

## Goals and non-goals

### Goals

- G1. LAST RUN shows the time the newest run of **any** source was queued: Scheduler, Run Now (dashboard and Edit Job), webhook, or designer (Visual Studio). It updates to "Just now" right after Run Now.
- G2. The badge reflects the newest run: **Queued** (not picked up by an Agent), **Running** (picked up, not finished), **Error** (newest run failed), otherwise **Ready**/**Disabled**.
- G3. The `/logs` **Recent Activity** tab uses the same Last Run and status rules, so the two pages agree.
- G4. Values are read fresh from SQL on every dashboard load or refresh, not from the circuit's tracked entities.
- G5. NEXT RUN is unchanged.

### Non-goals

- Auto-refresh or polling on the dashboard. The existing refresh button ([Home.razor#L80](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L80)) and the reload after Run Now ([#L1289](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L1289)) are kept.
- A working **Stop** button. The existing one has no `Click` handler ([Home.razor#L183](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L183)); it is hidden (D5).
- Writing or dropping the `Job.JobQueued` / `JobInProcess` / `JobInError` columns. They become unused by the UI; the Scheduler's write stays.
- Changing Agent, Scheduler or `JobManager` code.
- Adding a SQL index (see [Risks](#risks-and-mitigations) and [Open questions](#open-questions)).

---

## Decisions

| ID | Decision | Rejected alternative(s) | Why |
|----|----------|------------------------|-----|
| D1 | LAST RUN = the later of (a) `CreatedDate` of the job's newest `JobInstance` (highest `Id`) and (b) the newest `JobSchedule.LastRun`. Both are read fresh in the same snapshot (D4) | (a) Set the `RunNow` schedule's `LastRun` in `RunJobNowAsync` / webhook / designer: three Core write paths, and still stale on reload because of L2. (b) "Started" or "finished" time: user chose *queued*, which matches today's Scheduler semantics (`LastRun = now` at enqueue, [Worker.cs#L335](../src/BlazorOrchestrator.Scheduler/Worker.cs#L335)) and shows immediately | One read covers every source and needs no writes. Keeping `LastRun` in the max keeps jobs whose instances were deleted correct |
| D2 | "Newest" = highest `JobInstance.Id`, not latest `CreatedDate`, everywhere: status, LAST RUN, `/logs` duration and latest-message lookup | Order by `CreatedDate` (today's `/logs` code, [JobService.cs#L235-L242](../src/BlazorOrchestrator.Web/Services/JobService.cs#L235), [Logs.razor#L311-L314](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L311)) | `Id` is an identity column ([01.00.00.sql#L220](../src/BlazorOrchestrator.Web/!SQL/01.00.00.sql#L220)), so it follows insert order. `CreatedDate` for designer runs comes from the developer machine's clock ([JobManager.cs#L946](../src/BlazorDataOrchestrator.Core/JobManager.cs#L946)) and can be skewed. Using one instance for every column stops a row mixing one run's status with another run's duration or message |
| D3 | Status derived from the newest instance (rules in [Contracts](#contracts)) | Maintain `Job.JobQueued/JobInProcess/JobInError` in Agent, Scheduler and Run Now | Job-level flags race when two runs overlap (scheduled + manual), and no code maintains them today. Instance fields are already maintained: `AgentId` set on pickup ([JobManager.cs#L1476-L1478](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1476)), `UpdatedDate`/`HasError` on finish ([#L1566-L1580](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1566)), stuck runs time out to `HasError` ([Worker.cs#L104-L124](../src/BlazorOrchestrator.Scheduler/Worker.cs#L104)) |
| D4 | New untracked read model `JobService.GetJobRunSnapshotsAsync()`, called on every load. Per job it returns `JobEnabled`, the newest `JobSchedule.LastRun` and the newest instance's fields, all as `AsNoTracking` scalar projections | (a) Make `GetJobsAsync` `AsNoTracking`. (b) Read only instance data and take `LastRun`/`JobEnabled` from the tracked `GetJobsAsync` result | (a) `GetJobsAsync` is shared with Community import ([CommunityImportService.cs#L230](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L230)) and `/logs`; changing its tracking affects them. (b) Leaves two of the resolver's three inputs stale (L2) |
| D5 | Hide the **Stop** button (keep **Run Now** while running) | Leave it | It does nothing, and until now it was never visible because `IsRunning` was always `false`. With G2 it would appear |
| D6 | Include designer runs | Exclude `CreatedBy = "Designer"` | User decision: all four sources count |
| D7 | **Latest run wins.** A failed newest run shows **Error**; as soon as a newer run is created the badge follows that run (Queued → Running → Ready/Error) | Keep showing Error until a later run *succeeds* | Needs only the newest instance, and matches "status of the last run". Keeping the failure visible would need history beyond the newest row |
| D8 | **Retries show Error.** When an Agent attempt fails, the queue message becomes visible again and the same instance is retried ([Agent Worker.cs#L173-L191](../src/BlazorOrchestrator.Agent/Worker.cs#L173)). Pickup sets only `InProcess`/`AgentId` ([JobManager.cs#L1476-L1478](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1476)), so the earlier `HasError`/`UpdatedDate` remain and the badge shows **Error** during the retry, until the retry finishes | Add an attempt marker in the Agent | A retry after a failure is indistinguishable from a crashed run that timed out ([Worker.cs#L104-L124](../src/BlazorOrchestrator.Scheduler/Worker.cs#L104)) without Core changes, which are out of scope |
| D9 | **Enqueue failure shows Queued until the stuck timeout.** `RunJobNowAsync` saves the instance before sending the queue message ([JobManager.cs#L1297-L1324](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1297)); if the send fails, the user gets an error but the orphan instance shows **Queued** after the next refresh, then **Error** once the Scheduler's stuck timeout marks it | Delete or flag the instance in `RunJobNowAsync` | Core write-path change, out of scope; listed in Open questions |

---

## Current state

| What | Where |
|------|-------|
| Card markup: badge, LAST RUN, NEXT RUN | [Home.razor#L139](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L139), [#L154-L163](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L154) |
| Running branch shows Run Now + a Stop button without `Click`; enabled branch shows Run Now | [Home.razor#L179-L189](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L179) |
| `LoadJobsAsync`: `GetJobsAsync()`, then per job `GetJobGroupsForJobAsync` and `JobPackageExistsAsync`; builds `JobViewModel` from `JobInProcess`, `JobQueued`, `JobInError` | [Home.razor#L365-L399](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L365) |
| `GetLastRunDisplay(Job)`: newest `schedule.LastRun`; "Just now" / "{m}m ago" / "Today h:mm tt" / "Yesterday …" / `MMM d, h:mm tt` via `TimeDisplayService` | [Home.razor#L427-L449](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L427) |
| `GetNextRunDisplay` uses enabled schedules only, so the disabled `RunNow` schedule never affects it | [Home.razor#L453-L474](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L453) |
| `GetStatusText`, icon/badge colours | [Home.razor#L552-L600](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L552) |
| `JobViewModel` (private nested class) | [Home.razor#L609](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L609) |
| `RunJobNow`: Admin check, `RunJobNowAsync`, notify, `LoadJobsAsync()` | [Home.razor#L1261-L1295](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L1261) |
| Run Now instance: `InProcess = false`, `CreatedBy = "System"`, under `RunNow` | [JobManager.cs#L1288-L1296](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1288) |
| Webhook instance: `CreatedBy = "Webhook"`, under `RunNow` | [JobManager.cs#L1382-L1391](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1382) |
| Designer instance: `AgentId = "-1"`, `InProcess = true`, `CreatedBy = "Designer"`; completed by `CompleteJobInstanceAsync` (sets `UpdatedDate`) | [JobManager.cs#L946-L954](../src/BlazorDataOrchestrator.Core/JobManager.cs#L946), [#L1023-L1036](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1023) |
| Scheduler instance: `InProcess = true` at creation (used to block duplicates, [Worker.cs#L159-L160](../src/BlazorOrchestrator.Scheduler/Worker.cs#L159)); on enqueue failure `HasError = true`, `UpdatedDate = now` | [Worker.cs#L308-L315](../src/BlazorOrchestrator.Scheduler/Worker.cs#L308), [#L340-L348](../src/BlazorOrchestrator.Scheduler/Worker.cs#L340) |
| Agent: on pickup `InProcess = true`, `AgentId = agentId`; on finish `InProcess = false`, `HasError`, `UpdatedDate` | [JobManager.cs#L1476-L1478](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1476), [#L1566-L1582](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1566) |
| Web entity `JobInstance` (`Id`, `JobScheduleId`, `HasError`, `AgentId`, `CreatedDate`, `UpdatedDate`, `JobSchedule` navigation) | [Web Data/JobInstance.cs](../src/BlazorOrchestrator.Web/Data/JobInstance.cs) |
| `JobInstance` table: clustered PK on `Id`, **no** index on `JobScheduleId` | [01.00.00.sql#L219-L235](../src/BlazorOrchestrator.Web/!SQL/01.00.00.sql#L219) |
| `/logs` Recent Activity: `GetJobsWithLatestInstanceAsync` (tracking; newest by `CreatedDate`), Last Run from `schedule.LastRun`, status from `GetJobStatus(job)` using the job flags; the latest-message lookup uses that instance's id | [Logs.razor#L306-L344](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L306), [#L386-L389](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L386), [#L878-L885](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L878), [JobService.cs#L235](../src/BlazorOrchestrator.Web/Services/JobService.cs#L235) |
| Relative-time text differs between pages: the dashboard says "Yesterday" for any previous calendar day; `/logs` only within 24 h | [Home.razor#L437-L449](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L437), [Logs.razor#L887-L902](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L887) |
| Run Now saves the instance, then sends the queue message | [JobManager.cs#L1297-L1324](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1297) |
| Agent: a failed attempt leaves the queue message for retry of the same instance | [Agent Worker.cs#L173-L191](../src/BlazorOrchestrator.Agent/Worker.cs#L173) |
| `/logs` serialises DB calls through `ExecuteDbCallAsync` (page semaphore + token) | [Logs.razor#L1154](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L1154) |
| Test precedent: `new JobService(db, NullLogger<JobService>.Instance)` on EF InMemory | [CommunityImportServiceTests.cs#L25](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs#L25), [#L160](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs#L160) |

---

## Design

### Structure

```mermaid
flowchart LR
    subgraph Writers["Run sources, unchanged"]
        Sch["Scheduler"]
        RN["Run Now, dashboard and Edit Job"]
        WH["Webhook"]
        DS["Designer"]
        AG["Agent pickup and finish"]
    end
    Inst[("SQL JobInstance")]
    Sched[("SQL Job and JobSchedule")]
    Svc["JobService.GetJobRunSnapshotsAsync"]
    Res["JobRunStatusResolver"]
    Home["Home.razor dashboard card"]
    Logs["Logs.razor Recent Activity"]
    Sch --> Inst
    RN --> Inst
    WH --> Inst
    DS --> Inst
    AG --> Inst
    Inst -->|"AsNoTracking projection"| Svc
    Sched -->|"AsNoTracking projection"| Svc
    Svc --> Home
    Svc --> Logs
    Home --> Res
    Logs --> Res
```

### Per-component design

**`JobService.GetJobRunSnapshotsAsync()`** runs three untracked scalar projections and returns `Dictionary<int, JobRunSnapshot>` keyed by job id, with one entry for **every** job:

1. `Jobs.AsNoTracking().Select(j => new { j.Id, j.JobEnabled, ScheduleLastRun = j.JobSchedules.Max(s => s.LastRun) })`.
2. `JobInstances.AsNoTracking().GroupBy(i => i.JobSchedule.JobId).Select(g => g.Max(i => i.Id))` gives the newest instance id per job.
3. `JobInstances.AsNoTracking().Where(i => ids.Contains(i.Id)).Select(i => new JobRunSummary(...))` reads those rows.

`Latest` is `null` for jobs with no instances.

**`JobRunStatusResolver`** is a new `public static` class with pure functions (rules below). It replaces `GetStatusText`'s inputs on the dashboard and `GetJobStatus` on `/logs`.

**`Home.razor`:**
- In `LoadJobsAsync`, call `GetJobRunSnapshotsAsync()` **once** before the loop.
- Per job, with `s = snapshots.GetValueOrDefault(j.Id)`:
  - `state = JobRunStatusResolver.Resolve(s?.JobEnabled ?? j.JobEnabled, s?.Latest)`.
  - Set `IsRunning = state == Running`, `IsQueued = state == Queued`, `HasError = state == Error`, and `IsEnabled = s?.JobEnabled ?? j.JobEnabled`.
  - `LastRun = GetLastRunDisplay(JobRunStatusResolver.ResolveLastRunUtc(s))`.
- `GetLastRunDisplay` changes from `(Job)` to `(DateTime?)` and keeps its formatting.
- Running branch: remove the Stop button (D5).

**`Logs.razor` `LoadRecentActivityAsync`:**
- After the jobs call, `var runs = await ExecuteDbCallAsync(JobService.GetJobRunSnapshotsAsync, token);`.
- `status`, `LastRun`, `HasError` and `IsRunning` come from the resolver.
- **`LatestInstanceId`**, used for the latest-message lookup, and **`Duration`** (`UpdatedUtc - CreatedUtc`, `-` while unfinished) come from `runs[job.Id].Latest`, not from `latestInstance` (D2).
- `GetJobStatus(Job)` is replaced by `JobRunStatusResolver.ToDisplayText`.
- The page keeps its own `FormatRelativeTime`; "agree" means the same status and the same underlying time (see the Current state note on formatting).

---

## Contracts

New file `src/BlazorOrchestrator.Web/Services/JobRunStatus.cs`:

```csharp
namespace BlazorOrchestrator.Web.Services;

public enum JobRunState { Ready, Queued, Running, Error, Disabled }

public sealed record JobRunSummary(
    int JobId,
    int LatestInstanceId,
    DateTime CreatedUtc,      // JobInstance.CreatedDate (stored UTC)
    DateTime? UpdatedUtc,     // JobInstance.UpdatedDate; null = not finished
    string? AgentId,          // null = not picked up by an Agent
    bool HasError);

public sealed record JobRunSnapshot(
    int JobId,
    bool JobEnabled,
    DateTime? ScheduleLastRunUtc,   // max JobSchedule.LastRun
    JobRunSummary? Latest);         // newest instance by Id; null = never run

public static class JobRunStatusResolver
{
    public static JobRunState Resolve(bool jobEnabled, JobRunSummary? latest);
    public static DateTime? ResolveLastRunUtc(JobRunSnapshot? snapshot);
    public static string ToDisplayText(JobRunState state); // "Ready" | "Queued" | "Running" | "Error" | "Disabled"
}
```

`JobService` addition:

```csharp
public Task<Dictionary<int, JobRunSnapshot>> GetJobRunSnapshotsAsync();
```

**Resolve rules** (first match wins; same priority order as today's badge):

| # | Condition on newest instance | State |
|---|------------------------------|-------|
| 1 | none | `jobEnabled ? Ready : Disabled` |
| 2 | `HasError` (includes a retry in progress after a failed attempt, D8) | `Error` |
| 3 | `UpdatedUtc == null && AgentId == null` (includes an instance whose enqueue failed, D9) | `Queued` |
| 4 | `UpdatedUtc == null && AgentId != null` | `Running` |
| 5 | otherwise (finished, no error) | `jobEnabled ? Ready : Disabled` |

`ResolveLastRunUtc` returns the max of `Latest?.CreatedUtc` and `ScheduleLastRunUtc`, or `null` ("Never").

Sample:

| Newest instance | Enabled | Schedules' LastRun | State | LAST RUN (display tz) |
|-----------------|---------|--------------------|-------|----------|
| Created 08:02, Agent null, Updated null | yes | 06:00 | Queued | Today 8:02 AM |
| Created 08:02, Agent `agent-1`, Updated null | yes | 06:00 | Running | Today 8:02 AM |
| Created 08:02, Updated 08:05, HasError | yes | 06:00 | Error | Today 8:02 AM |
| Created 08:02, Updated 08:05 | no | — | Disabled | Today 8:02 AM |
| none | yes | — | Ready | Never |

No new configuration keys, routes or schema.

---

## Flows

### Flow 1 — Run Now then dashboard reload

```mermaid
sequenceDiagram
    autonumber
    actor U as Admin
    participant H as Home.razor
    participant M as JobManager
    participant S as JobService
    participant Q as SQL
    U->>H: Click Run Now
    H->>M: RunJobNowAsync
    alt Throws before the instance is saved, for example job disabled
        M-->>H: Exception
        H-->>U: Error notification, card unchanged
    else Instance saved, queue send throws
        M->>Q: Insert JobInstance under RunNow
        M-->>H: Exception
        H-->>U: Error notification. After the next refresh the orphan shows Queued, later Error, see D9
    else Queued
        M->>Q: Insert JobInstance under RunNow
        M-->>H: Instance id
        H->>S: GetJobsAsync
        H->>S: GetJobRunSnapshotsAsync
        S->>Q: Untracked projections
        alt Query fails
            S-->>H: Exception
            H-->>U: Failed to load jobs notification
        else Rows
            S-->>H: Snapshots
            H-->>U: LAST RUN Just now, badge Queued
        end
    end
```

### Flow 2 — Badge state over a run's life

```mermaid
flowchart LR
    A["Instance created"] -->|"No Agent yet"| Q["Queued"]
    Q -->|"Agent sets AgentId"| R["Running"]
    R -->|"Finish, success"| OK["Ready or Disabled"]
    R -->|"Finish, failure"| E["Error"]
    Q -->|"Stuck timeout, Scheduler sets HasError"| E
    A -->|"Scheduler enqueue failed"| E
    E -->|"Agent retries same instance, D8"| E
    E -->|"Newer run created"| Q
    OK -->|"Newer run created"| Q
```

The user sees each state only after a reload or refresh, because there is no polling (non-goal).

### Flow 3 — `/logs` Recent Activity

```mermaid
flowchart TD
    A["LoadRecentActivityAsync"] --> B["ExecuteDbCallAsync: GetJobsWithLatestInstanceAsync"]
    B --> C["ExecuteDbCallAsync: GetJobRunSnapshotsAsync"]
    C -->|"Cancelled or superseded"| X["Discard silently, existing behavior"]
    C -->|"Throws"| Y["Existing error notification path"]
    C --> D["Per job: Resolve state, LastRun, Duration, LatestInstanceId from snapshot"]
    D --> F["Render rows, then progressive Latest Message for that instance"]
```

---

## File-by-file changes

| File | New/Modified | Change |
|------|--------------|--------|
| `src/BlazorOrchestrator.Web/Services/JobRunStatus.cs` | New | `JobRunState`, `JobRunSummary`, `JobRunSnapshot`, `JobRunStatusResolver` |
| [JobService.cs](../src/BlazorOrchestrator.Web/Services/JobService.cs) | Modified | Add `GetJobRunSnapshotsAsync()` |
| [Home.razor](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor) | Modified | `LoadJobsAsync` uses snapshots + resolver; `GetLastRunDisplay(DateTime?)`; `GetStatusText` unchanged (it already reads the view model); remove Stop button at L183 |
| [Logs.razor](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor) | Modified | Recent Activity: snapshots via `ExecuteDbCallAsync`; resolver for status/LastRun/HasError/IsRunning; Duration and `LatestInstanceId` from the snapshot; remove `GetJobStatus(Job)` |
| `tests/BlazorOrchestrator.Web.Tests/JobRunStatusTests.cs` | New | See [Test plan](#test-plan) |

---

## Security and privacy

| Topic | Handling |
|-------|----------|
| Authorization | Unchanged. The dashboard and `/logs` already show these jobs and their run times; the new values come from the same rows |
| Data exposure | Only ids, timestamps, a boolean and `AgentId`. `AgentId` is used for the state calculation and is not displayed |
| Injection | LINQ over integer ids; no user input |

---

## Test plan

### Automated (xUnit v3, `tests/BlazorOrchestrator.Web.Tests`)

| Test file | Cases |
|-----------|-------|
| `JobRunStatusTests.cs`: resolver | Each row of the Resolve rules table, plus: `HasError` with `UpdatedUtc == null` → `Error`; retry (`HasError`, `UpdatedUtc` set, `AgentId` set) → `Error` (D8); designer instance (`AgentId "-1"`, not finished) → `Running`. `ResolveLastRunUtc`: instance only; schedule only; both (later wins); none → `null` |
| `JobRunStatusTests.cs`: service (EF InMemory, named DB) | Job with `Daily` and `RunNow` schedules; instance 1 (Daily) and instance 2 (RunNow) where **instance 2 has the earlier `CreatedDate`** → `Latest.LatestInstanceId == 2` (D2). Job with no instances → present with `Latest == null`. **Freshness:** context A loads the job and instance 2 *as tracked entities* (call `GetJobsWithLatestInstanceAsync` and `GetJobsAsync` first), then calls `GetJobRunSnapshotsAsync`. Context B (same InMemory DB name) sets instance 2 `AgentId = "a"`, `UpdatedDate = now`, sets a schedule's `LastRun` to a later time and the job's `JobEnabled = false`. Context A calls again → all four new values are returned |
| `JobRunStatusTests.cs`: SQL translation | Build the Web `ApplicationDbContext` with `UseSqlServer("Server=<server>;Database=<db>;Trusted_Connection=False")`. The connection is never opened. Call `ToQueryString()` on each of the three projection queries: no exception (proves SQL Server translation without a database) |

Run: `dotnet test tests/BlazorOrchestrator.Web.Tests`.

### Manual (`aspire run`)

| # | Scenario | Expected |
|---|----------|----------|
| M1 | **Stop all Agents.** Dashboard → Run Now on a job last run by the Scheduler | Notification; card shows LAST RUN "Just now" and **Queued**; no EF error in logs |
| M2 | Start one Agent. Use a job that sleeps ~60 s. Refresh while it runs, then after it finishes | **Running**, then **Ready**; LAST RUN unchanged |
| M3 | Run Now on a job whose code throws | After refresh: **Error**; another successful Run Now → **Ready** |
| M4 | Trigger the job's webhook | LAST RUN updates after refresh |
| M5 | Run the job from the Visual Studio designer | LAST RUN updates; **Running** while it executes |
| M6 | Leave Agents stopped after M1 | Stays **Queued**; after the Scheduler's stuck timeout → **Error** |
| M7 | Scheduled job: note NEXT RUN, Run Now | NEXT RUN unchanged |
| M8 | `/logs` Recent Activity for the same jobs, including a job whose newest run is a designer run | Same status and same underlying Last Run time as the dashboard (relative text may differ for times older than 24 h); Duration and Latest Message belong to the same run as the status |
| M9 | Running job card | Run Now shown; no Stop button |
| M10 | Disabled job never run | **Disabled**, LAST RUN "Never" |
| M11 | In another browser, disable a job; refresh the first browser's dashboard | Badge shows **Disabled** without a page reload |

---

## Risks and mitigations

| Risk | Likelihood | Mitigation |
|------|-----------|------------|
| `GROUP BY` over `JobInstance` scans the table (no index on `JobScheduleId`) and slows the dashboard as instances grow | Medium, long term | One query per load instead of per job. If it measures over ~200 ms, add `IX_JobInstance_JobScheduleId (JobScheduleId) INCLUDE (CreatedDate, UpdatedDate, AgentId, HasError)` in a new `!SQL` script with a version bump ([ApplicationVersion.cs#L25](../src/BlazorDataOrchestrator.Core/ApplicationVersion.cs#L25), [SqlScriptCatalog.cs](../src/BlazorOrchestrator.Web/Data/SqlScriptCatalog.cs)); see Open questions |
| Jobs whose newest run failed now show **Error** (they never did before) | Certain, intended | Release note: "Status now reflects the latest run." |
| A long-running instance plus a newer queued one: badge shows the **newest** (Queued), not "Running" | Low | Documented rule; the Logs tab shows per-instance detail |
| Designer clock skew makes LAST RUN odd | Low | Newest is chosen by `Id` (D2); only the displayed time can be skewed |
| `EF` `Contains` over an id list translates differently across SQL Server compat levels | Low | List size equals job count; `ToQueryString` test; M1 on the real database |
| A retry after a failed Agent attempt shows **Error** while it runs | Medium | Accepted (D8); documented in the release note |
| An instance whose queue send failed shows **Queued** until the stuck timeout | Low | Accepted (D9); the user already got an error notification |
| NEXT RUN still comes from the tracked `GetJobsAsync` and can be stale within a circuit | Exists today | Out of scope; reload the page |
| `/logs` adds one more DB call per load | Low | Goes through `ExecuteDbCallAsync` like the others, so the existing gate and cancellation apply |

---

## Implementation tasks

Ordered; each is one PR.

- [x] **T1 — Resolver and read model.** Add `JobRunStatus.cs` and `JobService.GetJobRunSnapshotsAsync`; add `JobRunStatusTests`.
  *Done when:* Web tests pass, including the ID-order, freshness and `ToQueryString` translation tests.
- [x] **T2 — Dashboard.** `LoadJobsAsync` uses snapshots + resolver; `GetLastRunDisplay(DateTime?)`; remove the Stop button.
  *Done when:* M1–M7 and M9–M11 pass.
- [x] **T3 — `/logs` Recent Activity.** Use snapshots + resolver via `ExecuteDbCallAsync`; Duration and `LatestInstanceId` from the snapshot; remove `GetJobStatus(Job)`.
  *Done when:* M8 passes and the existing `/logs` behavior (tab switching, cancellation) is unchanged.

---

## Acceptance criteria

1. After Run Now, the card shows LAST RUN "Just now" and **Queued** without a browser reload.
2. Webhook and designer runs also move LAST RUN (after refresh).
3. The badge moves Queued → Running → Ready/Error as the Agent processes the run (after refresh), and never sticks on Queued once the run has finished. Retries and failed enqueues behave as in D8/D9.
4. NEXT RUN values are unchanged.
5. Dashboard and `/logs` Recent Activity show the same status and the same underlying Last Run time for a job. On `/logs`, Duration and Latest Message belong to the run whose status is shown.
6. No Stop button is shown.
7. All Web tests pass.

---

## Open questions

1. Add the `JobInstance (JobScheduleId)` index now (needs version 01.63.00 and an Upgrade Wizard run) or only if the dashboard gets slow?
2. Should the dashboard auto-refresh (for example every 30 s) so Queued → Running → Ready shows without clicking refresh?
3. Should a later follow-up make retries show **Running** (needs an attempt marker in the Agent, D8) and mark failed enqueues immediately in `RunJobNowAsync` (D9)?
4. Should both pages share one relative-time formatter? Today the dashboard and `/logs` word "Yesterday" differently.
