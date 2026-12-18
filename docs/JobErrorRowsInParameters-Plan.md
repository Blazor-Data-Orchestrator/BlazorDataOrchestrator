# Job Error Rows in Parameters Fix Plan

> **Execution order: 1 of 3.** It is independent of [DashboardLastRunAndStatus-Plan.md](./DashboardLastRunAndStatus-Plan.md) (2 of 3) and [JobPackageVersionHistory-Plan.md](./JobPackageVersionHistory-Plan.md) (3 of 3); no file is changed by more than one plan. It goes first because it is the smallest change (Core + two Python templates, no UI, no schema) and it stops data from growing every time a job fails.

## Summary

The Parameters tab of **Edit Job → FYExchange** shows pages of rows such as `Error_20261207140040_763f…` whose String Value is a job failure message. These are not parameters. They are error log entries written into the job parameter table.

| # | Area | Reported problem | Root cause (verified in code) |
|---|------|------------------|-------------------------------|
| P1 | Core logging API used by every C# job | Each job error adds a row to **Parameters** | [`JobManager.LogError`](../src/BlazorDataOrchestrator.Core/JobManager.cs#L819) inserts a `JobDatum` with `JobFieldDescription = $"Error_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"` and `JobStringValue = message + stack trace` ([#L839-L851](../src/BlazorDataOrchestrator.Core/JobManager.cs#L839)). `JobData` is the table the Parameters grid lists ([JobService.GetJobParametersAsync](../src/BlazorOrchestrator.Web/Services/JobService.cs#L161), [JobDetailsDialog.razor#L166](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L166)) |
| P2 | FYExchange job | At least 3 rows per failed run | FYExchange calls `LogError` once per failed district ([main.cs#L97](../src/FYExchange/BlazorDataOrchestrator.FYExchange/Code/CodeCSharp/main.cs#L97) → [`JobLog.Error`#L3344-L3349](../src/FYExchange/BlazorDataOrchestrator.FYExchange/Code/CodeCSharp/main.cs#L3344)), once for a severe alert summary ([#L3418](../src/FYExchange/BlazorDataOrchestrator.FYExchange/Code/CodeCSharp/main.cs#L3418)) and once for the final failure ([#L111](../src/FYExchange/BlazorDataOrchestrator.FYExchange/Code/CodeCSharp/main.cs#L111)) |
| P3 | Python template + Web Python generator | Same insert pattern, currently unreachable | `log_error` runs `UPDATE JobInstances …` and then `INSERT INTO JobData …` in one `try` ([template main.py#L140-L150](../src/BlazorDataOrchestrator.JobCreatorTemplate/Code/CodePython/main.py#L140), [JobCodeEditorService.cs#L408-L418](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L408)). The table is `JobInstance` (singular, [01.00.00.sql#L219](../src/BlazorOrchestrator.Web/!SQL/01.00.00.sql#L219)); no `JobInstances` table exists in any `!SQL` script, so the `UPDATE` fails and the insert is never reached **(assumed: not executed against a database)** |

The same error text is **already** written to the `JobLogs` Azure table with `Action = "JobError"` ([JobManager.cs#L871](../src/BlazorDataOrchestrator.Core/JobManager.cs#L871)), which the **Logs** tab shows. The `JobData` copy is a duplicate, so the fix is to delete that write.

---

## Goals and non-goals

### Goals

- G1. `JobManager.LogError` no longer writes to `JobData`. Every Agent-executed C# job is fixed when the Agent is redeployed, including FYExchange, and no job code changes. Designer runs are fixed when the local template is rebuilt (D3).
- G2. `LogError` keeps its signature and its other effects: console line, `JobInstance.HasError = true` + `UpdatedDate`/`UpdatedBy`, and, when a table connection string is passed and the job id resolves, the `JobLogs` `JobError` entity.
- G3. The Python template and the Web Python generator no longer insert error rows into `JobData`, and their `UPDATE` targets the real `JobInstance` table.
- G4. The doc comments on `LogProgress`/`LogError` stop claiming they write to the `JobData` table.

### Non-goals

- Automatic cleanup of rows already in `JobData`. Admins delete them by hand (user decision). An optional DBA query is in the [Appendix](#appendix--optional-bulk-removal-by-a-dba).
- Filtering or searching in the Parameters grid.
- Changing FYExchange source code. It keeps calling `LogError`.
- Changing intended `JobData` uses: `"Last Job Run Time"` in the templates ([main.py#L333](../src/BlazorDataOrchestrator.JobCreatorTemplate/Code/CodePython/main.py#L333), [JobCodeEditorService.cs#L601](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L601)) and `"PackageName"` in [`RunJobAsync`](../src/BlazorDataOrchestrator.Core/JobManager.cs#L641).
- SQL schema or version changes.
- Python jobs already deployed. Their `main.py` is inside their package; the dead insert stays there and stays unreachable (see [Risks](#risks-and-mitigations)).

---

## Decisions

| ID | Decision | Rejected alternative(s) | Why |
|----|----------|------------------------|-----|
| D1 | Delete the `JobDatum` insert from `LogError` | (a) Keep writing, hide `Error_*` rows in the grid: the table still grows forever and rows still appear in other `JobData` reads. (b) Move errors to a new SQL table: needs a `!SQL` script, a version bump ([ApplicationVersion.cs#L25](../src/BlazorDataOrchestrator.Core/ApplicationVersion.cs#L25)) and an Upgrade Wizard run, only to duplicate `JobLogs`. (c) Change FYExchange to call `LogProgress(…, "Error")`: fixes one job; every other C# job still pollutes | The error is already persisted in `JobLogs` with level `Error` ([#L866-L878](../src/BlazorDataOrchestrator.Core/JobManager.cs#L866)) |
| D2 | Keep `instance.HasError = true` and the `SaveChangesAsync` | Drop the DB part of `LogError` entirely | Marks the instance as failed. **Note:** a job that calls `LogError` and then returns normally stays `HasError = 1`. The Agent's success path assigns `HasError = false` on an entity it loaded *before* execution ([#L1447-L1450](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1447), [#L1555](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1555)). EF Core only writes properties whose value changed from the tracked original, so `false → false` writes nothing and the job's own `1` survives **(EF Core change-tracking semantics, assumed)**. This plan keeps that existing C# behavior; see D4 for Python |
| D3 | Fix in Core only. No per-job change | Ship a new FYExchange package | Agent-executed C# jobs compile against the assemblies loaded in the Agent process ([CodeExecutorService.cs#L450-L460](../src/BlazorDataOrchestrator.Core/Services/CodeExecutorService.cs#L450)), and packages may not contain DLLs ([JobDetailsDialog.razor#L1183](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1183)), so they call the Agent's `JobManager`. **Exception:** the local job template (Visual Studio designer) executes C# in its own process against its own Core `ProjectReference` ([JobCreatorTemplate.csproj#L50](../src/BlazorDataOrchestrator.JobCreatorTemplate/BlazorDataOrchestrator.JobCreatorTemplate.csproj#L50)). Designer runs stop writing rows only after the template, or a generated copy under `src/<JobName>/`, is rebuilt |
| D4 | Python: remove the insert **and** change `JobInstances` → `JobInstance` | Leave the dead code | If someone later fixes only the table name, the insert would start running (user decision). Side effect: Python `log_error` now really sets `HasError = 1`, which, as with C# (D2), persists even if the job then returns normally. This aligns Python with C# |
| D6 | Accept that an error's text is lost when table storage is missing or failing | Keep a SQL copy as a fallback | Table storage is a required platform resource; the Logs tab, `/logs` and the Agent's own logging all use it ([JobManager.cs#L198-L225](../src/BlazorDataOrchestrator.Core/JobManager.cs#L198)). The `JobData` copy was the only durable copy in that case, so this is an explicit trade-off |
| D5 | Existing rows: manual deletion with the existing per-row delete button ([JobDetailsDialog.razor#L1113](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1113)) | SQL cleanup script; admin "remove error rows" button | User decision. Both alternatives add a version bump or UI for a one-off task |

---

## Current state

| What | Where |
|------|-------|
| `LogProgress` doc wrongly says it writes to "the database (JobData table)" | [JobManager.cs#L760](../src/BlazorDataOrchestrator.Core/JobManager.cs#L760) |
| `LogError` doc says the same | [JobManager.cs#L812](../src/BlazorDataOrchestrator.Core/JobManager.cs#L812) |
| `LogError(ApplicationDbContext? dbContext, int jobInstanceId, string message, string? stackTrace, string? tableConnectionString = null)` (static) | [JobManager.cs#L819](../src/BlazorDataOrchestrator.Core/JobManager.cs#L819) |
| Resolves the instance, sets `HasError`, adds a `JobDatum` only when `JobId > 0`, saves; all inside `try { } catch { }` | [JobManager.cs#L824-L855](../src/BlazorDataOrchestrator.Core/JobManager.cs#L824) |
| Table-storage write: partition `{jobId}-{jobInstanceId}`, `Action = "JobError"`, `Level = "Error"` | [JobManager.cs#L859-L880](../src/BlazorDataOrchestrator.Core/JobManager.cs#L859) |
| Agent also persists the run's failure: `LogAsync("ProcessJobInstance", $"Job failed: …", "Error", …)` and the `catch` path | [JobManager.cs#L1559-L1565](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1559), [#L1572-L1582](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1572) |
| `JobData` columns: `JobFieldDescription nvarchar(500)`, `JobStringValue nvarchar(4000)`, … | [01.00.00.sql#L172-L183](../src/BlazorOrchestrator.Web/!SQL/01.00.00.sql#L172) |
| Parameters grid: all `JobData` rows for the job, 5 per page; edit/delete column visible only to Admin; the grid itself is visible to every user who can open the dialog | [JobDetailsDialog.razor#L157-L184](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L157) |
| No code reads `Error_*` rows (search for `Error_` across `src` finds only the three writers) | [JobManager.cs#L842](../src/BlazorDataOrchestrator.Core/JobManager.cs#L842), [main.py#L146](../src/BlazorDataOrchestrator.JobCreatorTemplate/Code/CodePython/main.py#L146), [JobCodeEditorService.cs#L414](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L414) |
| Python `log_error` in the template | [main.py#L128-L171](../src/BlazorDataOrchestrator.JobCreatorTemplate/Code/CodePython/main.py#L128) |
| Same code embedded as `DefaultPythonTemplate` (a C# verbatim string, so quotes are doubled) and returned by `GetDefaultTemplate("python")` | [JobCodeEditorService.cs#L269](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L269), [#L396-L420](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L396), [#L648](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L648) |
| Test precedents: Core EF InMemory context ([DesignerJobResolutionTests.cs#L77-L80](../tests/BlazorDataOrchestrator.Core.Tests/DesignerJobResolutionTests.cs#L77)); `JobCodeEditorService` built with `new(null!, null!, NullLogger…, null!)` ([JobCodeEditorServiceTests.cs#L18](../tests/BlazorOrchestrator.Web.Tests/JobCodeEditorServiceTests.cs#L18)); repo file access via [`RepoPaths.Src`](../tests/BlazorOrchestrator.Testing/RepoPaths.cs#L20) | |

---

## Design

### Structure

```mermaid
flowchart LR
    CsJob["C# job code, e.g. FYExchange"] -->|"JobManager.LogError"| LE["LogError in Agent's Core"]
    PyJob["Python job log_error"] -->|"UPDATE JobInstance"| Inst
    LE -->|"HasError = true"| Inst[("SQL JobInstance")]
    LE -->|"Action JobError"| Logs[("Table JobLogs")]
    LE -.->|"removed"| Data[("SQL JobData")]
    PyJob -.->|"removed"| Data
    Data --> Grid["Parameters tab"]
    Logs --> LogsTab["Logs tab"]
```

### Changes

**Core `LogError`.** Inside the `if (instance != null)` block keep `jobId`, `HasError`, `UpdatedDate`, `UpdatedBy` and `SaveChangesAsync()`. Delete the `JobDatum` construction and `dbContext.JobData.Add(...)`. Doc comments at L760 and L812 become: "Writes to the console and, when a table connection string is supplied, to the `JobLogs` table with partition key `{JobId}-{JobInstanceId}`." `LogError` adds: "Also marks the job instance as failed."

**Python `log_error`** (template file and `DefaultPythonTemplate`, kept identical):

```python
cursor.execute("""
    UPDATE JobInstance
    SET HasError = 1, UpdatedDate = GETUTCDATE(), UpdatedBy = 'JobExecutor'
    WHERE Id = ?
""", self.job_instance_id)
self.connection.commit()
```

The docstring changes from "console, database, and Azure Table Storage" to "console and Azure Table Storage; marks the job instance as failed".

---

## Contracts

No new or changed signatures, configuration keys, CLI parameters, routes or schema.

| Call | Before | After |
|------|--------|-------|
| `LogError(db, 42, "FYExchange failed: X", "<stack>", "<tables>")`, instance 42 belongs to job 7 | Console line; `JobInstance 42` `HasError=1`; `JobLogs` entity in partition `7-42`; **`JobData` row `Error_<ts>_<guid>` for job 7** | Console line; `JobInstance 42` `HasError=1`; `JobLogs` entity in partition `7-42` |
| `LogError(null, 42, …)` | Console only: without a `dbContext`, `jobId` stays 0, so the table write is skipped too | Unchanged |
| `LogError(db, 42, …, tableConnectionString: null)` | Console; `HasError=1`; `JobData` row | Console; `HasError=1`. **The error text is no longer persisted anywhere** (D6) |
| `LogError(db, 999 /* unknown */, …)` | Console only, no throw | Unchanged |
| Python `log_error("boom")` with DB connection | `UPDATE JobInstances` fails → prints `Warning: Failed to log error to database…`; table write | `UPDATE JobInstance` sets `HasError=1`; table write; no `JobData` insert |

---

## Flows

### Flow 1 — `LogError` after the change

```mermaid
flowchart TD
    A["LogError called"] --> B["Write console line"]
    B --> C{"dbContext and instanceId > 0?"}
    C -->|"No"| G
    C -->|"Yes"| D["Load JobInstance with schedule"]
    D --> E{"Instance found?"}
    E -->|"No"| G
    E -->|"Yes"| F["Set HasError, UpdatedDate, UpdatedBy and save"]
    F -->|"Save throws"| F1["Swallowed, jobId still resolved"]
    F --> G{"Table connection and jobId > 0?"}
    F1 --> G
    G -->|"No"| Z["Return"]
    G -->|"Yes"| H["Add JobError entity to JobLogs"]
    H -->|"Throws"| H1["Swallowed"]
    H --> Z
    H1 --> Z
```

Unchanged failure behavior: `LogError` never throws. If both the save and the table write fail, the error text is not persisted. It is persisted indirectly only when the job also throws, or returns a failure, and the Agent's own `JobLogs` write succeeds ([JobManager.cs#L1554-L1582](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1554)). A handled error the job swallows is lost (D6).

### Flow 2 — Admin removes existing rows (manual)

```mermaid
flowchart LR
    A["Admin opens Edit Job"] --> B["Parameters tab"]
    B --> C["Sort by Field Description"]
    C --> D["Delete each Error_ row"]
    D --> E{"More Error_ rows?"}
    E -->|"Yes"| D
    E -->|"No"| F["Only real parameters remain"]
```

---

## File-by-file changes

| File | New/Modified | Change |
|------|--------------|--------|
| [JobManager.cs](../src/BlazorDataOrchestrator.Core/JobManager.cs#L819) | Modified | `LogError`: remove `JobDatum` insert; fix doc comments at L760 and L812 |
| [main.py](../src/BlazorDataOrchestrator.JobCreatorTemplate/Code/CodePython/main.py#L128) | Modified | `log_error`: `UPDATE JobInstance`, remove `JobData` insert, update docstring |
| [JobCodeEditorService.cs](../src/BlazorOrchestrator.Web/Services/JobCodeEditorService.cs#L396) | Modified | Same change inside `DefaultPythonTemplate` (keep doubled quotes) |
| `tests/BlazorDataOrchestrator.Core.Tests/JobManagerLogErrorTests.cs` | New | See [Test plan](#test-plan) |
| [JobCodeEditorServiceTests.cs](../tests/BlazorOrchestrator.Web.Tests/JobCodeEditorServiceTests.cs) | Modified | Python template assertions (generator + template file) |

---

## Security and privacy

| Topic | Handling |
|-------|----------|
| Exposure of error text | Error messages and stack traces were readable in the Parameters grid by any user who can open the dialog, including `ViewOnly`. After the fix, new errors appear only in Logs, which already shows them ([Logs.razor](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor)). This reduces exposure |
| Personal data in existing rows | FYExchange alert summaries include the configured alert recipient ([main.cs#L3392-L3400](../src/FYExchange/BlazorDataOrchestrator.FYExchange/Code/CodeCSharp/main.cs#L3392)). Existing rows keep it until an admin deletes them; the release note asks admins to do so |
| SQL injection | Python statement stays parameterised (`?`) |

---

## Test plan

### Automated (xUnit v3)

| Test file | Cases |
|-----------|-------|
| `Core.Tests/JobManagerLogErrorTests.cs` (InMemory Core `ApplicationDbContext`, as in [DesignerJobResolutionTests.cs#L77](../tests/BlazorDataOrchestrator.Core.Tests/DesignerJobResolutionTests.cs#L77)) | Seed org → job → schedule → instance. `LogError(ctx, instanceId, "boom", "trace", null)`, then **assert through a fresh context on the same InMemory database name** (so the save itself is proven): `JobData` has no row whose `JobFieldDescription` starts with `Error_`; instance `HasError == true`, `UpdatedBy == "JobExecutor"`, `UpdatedDate` set. Seed a `"Last Job Run Time"` row first and assert it is untouched. Unknown instance id: no throw, no new rows. `dbContext: null`: no throw |
| `Web.Tests/JobCodeEditorServiceTests.cs` | `GetDefaultTemplate("python")` does not contain `INSERT INTO JobData (JobId, JobFieldDescription, JobStringValue` and does not contain `UPDATE JobInstances`; it contains `UPDATE JobInstance` followed by `self.connection.commit()` inside `log_error`. The same assertions on `File.ReadAllText(RepoPaths.Src("BlazorDataOrchestrator.JobCreatorTemplate","Code","CodePython","main.py"))`. Both still contain the `"Last Job Run Time"` insert. The generator string and the template file have the same `log_error` body after un-doubling quotes (`""` → `"`) |

Run: `dotnet test tests/BlazorDataOrchestrator.Core.Tests` and `dotnet test tests/BlazorOrchestrator.Web.Tests` (`TemplateZipTests` there also confirm the template still packages).

### Manual (`aspire run`)

| # | Scenario | Expected |
|---|----------|----------|
| M1 | C# job whose `ExecuteJob` calls `JobManager.LogError(...)` and then throws; Run Now | No new `Error_*` row in Parameters (a `"Last Job Run Time"` row may be created or updated, which is intended); Logs tab shows a `JobError` entry with the message; the run shows as failed |
| M2 | FYExchange with a configuration that makes one district fail (non-production data) | No new `Error_*` rows; Logs shows the district failure, the alert summary and the final failure |
| M3 | New Python job from the Web editor template, code calls `logger.log_error("x")` and then raises | No new `Error_*` row; the console has no "Failed to log error to database" warning; Logs shows the error; the instance is failed. Before running, check the generated `main.py` with `python -m py_compile main.py` |
| M3a | Same Python job, but it calls `log_error` and then returns normally | Instance stays `HasError = 1` (D2/D4, same as C#) |
| M4 | Rebuild the local job template, run a failing job from the designer | No new `Error_*` row |
| M5 | Admin deletes the existing `Error_*` rows for FYExchange | Grid shows only real parameters |

---

## Risks and mitigations

| Risk | Likelihood | Mitigation |
|------|-----------|------------|
| Someone relied on `Error_*` rows (report, query, another job) | Low | No reader in `src` (search for `Error_`). Release note announces the change. Errors are still in `JobLogs` |
| Error lost when a job passes no table connection string, or table storage fails | Low | Accepted trade-off (D6). The reference job template passes `tables` from `appSettings`. The Agent still logs a failed run's message when the job throws ([#L1559](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1559)) |
| An old Agent keeps running during a rolling deploy and writes a few more rows | Low | Rows stop once all Agent replicas run the new build; admins delete stragglers |
| Local designers not yet rebuilt keep writing rows | Medium | D3; release note asks developers to pull and rebuild the template and generated job projects |
| Python fix now really sets `HasError = 1`, even when the job then returns normally | Intended | Same as C# (D2). Release note: "`log_error` now marks the run as failed for Python jobs." |
| Deployed Python jobs and generated job copies under `src/<JobName>/` keep the old `log_error` | Low | The insert stays unreachable because of the wrong table name. Owners pick up the fix by re-downloading the template |
| Existing rows remain (manual cleanup) | Certain | Release note with the steps in Flow 2; optional DBA query in the Appendix |

---

## Implementation tasks

Ordered; each is one PR.

- [x] **T1 — Core `LogError` stops writing `JobData`.** Remove the insert; fix both doc comments; add `JobManagerLogErrorTests`.
  *Done when:* Core tests pass, and M1 and M4 pass.
- [ ] **T2 — Python template and generator.** Change `UPDATE JobInstances` → `UPDATE JobInstance`, remove the insert and fix the docstring in `main.py` and `DefaultPythonTemplate`; add assertions to `JobCodeEditorServiceTests`.
  *Done when:* Web tests (including `TemplateZipTests`) pass, and M3 and M3a pass.
- [ ] **T3 — Release note and cleanup.** Add release-note lines:
  - "Job errors are no longer stored as job parameters. They remain on the Logs tab, which needs table storage."
  - "Delete existing `Error_…` parameters by hand."
  - "Python `log_error` now marks the run as failed."
  - "Rebuild local job templates."
  
  Deploy, then run M2 and M5.
  *Done when:* M2 and M5 pass in the target environment.

---

## Acceptance criteria

1. After the Agent is redeployed, a failing Agent-executed C# job, including FYExchange, adds no `Error_*` row to the Parameters tab. Designer runs do the same after the template is rebuilt.
2. When table storage is available, the same failure still appears on the Logs tab with level `Error`, and the run is still shown as failed.
3. New Python jobs created from the template or the Web editor never insert into `JobData` from `log_error`, and mark the instance failed.
4. `"Last Job Run Time"` and `"PackageName"` parameters behave as before.
5. All Core and Web tests pass.

---

## Open questions

1. Should the Parameters grid also hide `Error_*` rows defensively, for rows written by old Agents, old designers or old Python jobs? (Not planned.)
2. Do other environments, not only the one in the screenshot, need the cleanup? Admins can run the Appendix query to count rows first.
3. Should a job that calls `LogError` and then returns normally end as failed (today's C# behavior, kept here) or succeeded? Changing that means the Agent must explicitly write `HasError` on success.

---

## Appendix — optional bulk removal by a DBA

Not part of the implementation (user decision: manual cleanup). The filter matches only rows written by the removed code paths, so real parameters are untouched. Run the `SELECT` first and review the count.

```sql
SELECT JobId, COUNT(*) AS ErrorRows
FROM dbo.JobData
WHERE JobFieldDescription LIKE N'Error[_]%' AND CreatedBy = N'JobExecutor'
GROUP BY JobId;

-- After review:
DELETE FROM dbo.JobData
WHERE JobFieldDescription LIKE N'Error[_]%' AND CreatedBy = N'JobExecutor';
```
