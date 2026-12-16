# Job Editor & Logs Usability Fixes Plan

## Summary

Five usability defects, reported together, in the local **Job Creator template** (run from Visual Studio) and the **Web** app:

| # | Area | Reported problem | Root cause (verified in code) |
|---|------|------------------|-------------------------------|
| F1 | Job template, Code tab | **Create NuGet** opens a popup that Chrome blocks | `window.open(url, "_blank")` runs only *after* save + dependency extraction + package build ([Home.razor#L941](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L941)), so the click's transient user activation has expired |
| F2 | Job template, Code tab | Monaco editor fills only part of the editor area ("window not maximized") | SimpleBlazorMonaco creates the editor with only `{value, language, minimap}` — no `automaticLayout` (see [Current state](#f2--editor-sizing)) — so its size is frozen at creation and never follows window maximize / splitter drag |
| F3 | Web `/logs` | **Recent Activity** spinner never finishes; refresh button stays disabled | Per job, sequentially, `GetLatestLogForJobAsync` → `GetAllLogsForJobAsync(jobId, 1)` runs a **full-table scan** on non-key property `JobId` with `maxPerPage: 1` and enumerates every page ([JobManager.cs#L237](../src/BlazorDataOrchestrator.Core/JobManager.cs#L237)) — one HTTP round trip per matching log row, per job |
| F4 | Web `/logs` → All Logs | Needs Instance first, a Job Group column + filter, searchable Job/Group dropdowns | Grid columns/filters are fixed in [Logs.razor#L145-L196](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L145); no group data is loaded; dropdowns lack `AllowFiltering` |
| F5 | Web Edit Job → Code → Upload | Uploading a `.nupkg` is not recorded in **History** | `UploadCodeFile` never calls the code-change logger ([JobDetailsDialog.razor#L1146](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1146)) |

---

## Goals and non-goals

### Goals

- G1. **Create NuGet** downloads the package in the same tab with Chrome's default popup settings; failures are reported in the template's output log.
- G2. The same same-window download pattern is used by the Web **Download NuGet Package** buttons (dashboard + Edit Job dialog).
- G3. The Monaco editor always fills its container in the template **and** in the Web Edit Job dialog, including after window maximize/restore, splitter drag, and tab switches.
- G4. `/logs` **Recent Activity** renders its grid in a few seconds, independent of the size of the `JobLogs` table; one slow/failed log lookup never blocks the page.
- G5. **All Logs**: Instance is the first column; a **Job Group** column follows **Job**; a **Job Group** filter precedes the **All Jobs** filter; both dropdowns are type-to-search; selecting a group narrows the Jobs dropdown; job/group filters re-query storage so results are not limited to the 200 newest rows.
- G6. Every package upload (Edit Job → Upload) and every Community import **attempts** to create a **History** entry (metadata only) with who/when/what file. History is **best-effort**, like existing History entries: it is skipped when `CodeChangeLogging:Enabled=false` or no authenticated user id exists, and a table-write failure is logged server-side without failing the upload.
- G7. After an upload, the Edit Job **Editor** shows the uploaded package's code, not the previous package's, and the user cannot reach the Editor while an upload is in flight.

### Non-goals

- Restoring or downloading a *previous* package version from History (old blobs are deleted by [UploadJobPackageAsync#L896](../src/BlazorDataOrchestrator.Core/JobManager.cs#L896)).
- Server-side paging of the All Logs grid, or changing the default All Logs window (newest 200 rows from the last 7 days, [JobManager.cs#L282](../src/BlazorDataOrchestrator.Core/JobManager.cs#L282)).
- Fixing generated job projects already committed under `src/<JobName>/` (for example `src/DART_UploadEmail/...`). They are copies of the template; owners pick up fixes by re-downloading the template (see [Risks](#risks-and-mitigations)).
- Fixing the pre-existing de-duplication ordering issue in `CodeChangeLogService.WriteSnapshotAsync` (see [Open questions](#open-questions)).
- Schema changes to SQL. None are required.

---

## Decisions

| ID | Decision | Rejected alternative(s) | Why |
|----|----------|------------------------|-----|
| D1 | New JS helper `downloadFileFromUrl(url, fileName)` does a same-origin `fetch`, checks `response.ok`, then saves via `Blob` + hidden `<a download>`; returns `{ ok, status }` to .NET | (a) Open a blank window synchronously, then set its URL — still a new tab, still blockable; (b) `location.href = url` — on an error response the browser navigates away from the editor and the circuit/unsaved state is lost; (c) plain `<a href download>` click — Chrome shows "Failed – No file" in its download shelf but .NET never learns about the error | `fetch` + Blob is not subject to the popup blocker, keeps the page, and surfaces HTTP errors. Reuses the shape of the existing [downloadFileFromStream](../src/BlazorOrchestrator.Web/wwwroot/js/site.js#L1) |
| D2 | Enable Monaco `automaticLayout: true` on every editor via `monaco.editor.onDidCreateEditor` (template: new hook in `editor-helpers.js`; Web: inside the existing hook in `site.js`) | (a) Replace/fork SimpleBlazorMonaco — large change for a one-option fix; (b) `window.resize` listener calling `forceMonacoLayout` — misses splitter drags and tab visibility changes; (c) CSS-only fix — the host `<div>` is already full size (visible border in the screenshot); Monaco sizes its canvas in JS | `automaticLayout` makes Monaco observe its host element and re-layout on any size change |
| D3 | Recent Activity renders rows from SQL first, then fills **Latest Message** progressively using a **single-partition** query on the job's latest instance (`{jobId}-{instanceId}`), max 4 in parallel, 10 s timeout each | (a) Keep per-job `JobId eq` scans, just parallelise — still N full-table scans; (b) Persist "last message" in SQL — schema change + Agent changes | The latest instance id is already loaded by [GetJobsWithLatestInstanceAsync](../src/BlazorOrchestrator.Web/Services/JobService.cs#L235); a partition query touches only that instance's rows |
| D4 | `GetAllLogsForJobAsync` switches from `JobId eq {id}` to a **PartitionKey range** `PartitionKey ge '{id}-' and PartitionKey lt '{id}.'` and stops passing `maxPerPage: maxResults` | Keep the property filter | Every `JobLogs` writer uses `"{jobId}-{instanceId}"` or `"{jobId}-0"` ([JobManager.cs#L115](../src/BlazorDataOrchestrator.Core/JobManager.cs#L115), [#L622](../src/BlazorDataOrchestrator.Core/JobManager.cs#L622), [#L696](../src/BlazorDataOrchestrator.Core/JobManager.cs#L696)), so the range returns the same rows. `'.'` is the next ASCII char after `'-'`, so job `7` never matches `73-…`. **Limit:** this bounds the scan to one job's partitions, not the row count. RowKeys are GUIDs ([JobManager.cs#L126](../src/BlazorDataOrchestrator.Core/JobManager.cs#L126)), so "newest N" still needs a full enumeration of those partitions |
| D5 | Per-tab loading flags on `/logs`; a page-level `SemaphoreSlim(1,1)` (`_dbGate`) around page SQL calls; one `CancellationTokenSource` **per tab request**, replaced (old one cancelled) on every new request for that tab: refresh, filter change, Clear. Results, notifications and loading-flag resets are published only if the request's token is still the current one | One shared `isLoading` flag (today); a single page-wide CTS | Today one tab's load clears another tab's spinner. `JobService`/`JobGroupService` share one scoped `ApplicationDbContext` ([Program.cs#L109](../src/BlazorOrchestrator.Web/Program.cs#L109), [#L157-L158](../src/BlazorOrchestrator.Web/Program.cs#L157)), and EF Core throws on concurrent use. Per-request ownership stops an older, slower request from overwriting newer results |
| D5a | New Core query APIs **throw** on storage failure; legacy `GetAllLogsForJobAsync`/`GetLatestLogForJobAsync` keep swallowing errors (existing callers rely on it) | Swallow everything (today's pattern) | The UI must distinguish "no logs" (`-`) from "storage failed" (`Unavailable` / error notification) |
| D6 | Load job→group membership with **one** projection query (`JobGroupService.GetJobGroupMembershipsAsync`) | (a) `GetJobGroupsForJobAsync` per job like the dashboard ([Home.razor#L375](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L375)) — N queries; (b) store group in log entities — becomes stale when a job is reassigned | One round trip; always current |
| D7 | Job Group filter lists **all** groups; inactive ones are suffixed " (inactive)" | Active only (dashboard behaviour, [Home.razor#L352](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L352)) | Logs from jobs in now-inactive groups still exist (user choice) |
| D8 | Selecting a group narrows the Jobs dropdown to that group's jobs; a selected job outside the group is cleared | Independent dropdowns | Shorter list; avoids impossible combinations (user choice) |
| D9 | When a Job or Job Group filter is set, re-query storage for those jobs only (partition-range per job, last 7 days, newest 500 rows) | Filter only the 200 rows already loaded | One noisy job can fill all 200 rows, making the group filter show nothing (user choice). The 7-day window matches the default view |
| D10 | Upload/import History entries are **metadata only** (`HasSnapshot = false`); View/Restore are hidden for them | Extract `main.cs`/`main.py` from the package and snapshot it | User choice: an audit entry is the requirement |
| D11 | During an upload, disable the **Mode** select bar (`Disabled="@IsUploading"` on the `RadzenSelectBar` at [JobDetailsDialog.razor#L329](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L329)) so the user stays in Upload mode. After success, reset the loaded-package state (same reset as the language switch, [#L1590-L1595](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1590)) so the next switch to Editor reloads via [LoadPackageFilesAsync](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1776). Confirm first if the editor was loaded this session | Leave as is | Today `LoadPackageFilesAsync` returns early once `hasLoadedPackageFiles` is true, so the Editor keeps showing the **old** package, and Save & Compile ([#L381](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L381), shown only in Editor mode) would overwrite the upload. Mode switching is the only route to the Editor and its Save/Run buttons, so disabling it closes the race |
| D12 | Community import also writes a History entry (`CommunityImport`) | Upload only | It replaces the package too (user choice) |
| D13 | Searchable dropdowns use `AllowFiltering="true"`, `FilterCaseSensitivity.CaseInsensitive`, `FilterOperator="StringFilterOperator.Contains"` | `RadzenDropDownDataGrid` / `RadzenAutoComplete` | Same component, minimal change; `Contains` matches mid-name (for example "Foster"). Existing precedent: [AIServiceSettingsEditor.razor#L152](../src/BlazorOrchestrator.Web/Components/Shared/AIServiceSettingsEditor.razor#L152) |

---

## Current state

### F1 — Create NuGet download

| What | Where |
|------|-------|
| Button | [Home.razor#L88](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L88) → `OnCreatePackage` |
| Handler: save → `ExtractAndSaveDependenciesFromProjectAsync` → `CreatePackageAsync` → `JSRuntime.InvokeVoidAsync("open", downloadUrl, "_blank")` | [Home.razor#L895-L951](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L895) |
| Download endpoint `GET /api/download-package?path=…`: validates with `NuGetPackageBuilderService.IsBuiltPackagePath`, returns `Results.File(bytes, "application/octet-stream", fileName)` (attachment) | [Program.cs#L172-L183](../src/BlazorDataOrchestrator.JobCreatorTemplate/Program.cs#L172), [NuGetPackageBuilderService.cs#L135](../src/BlazorDataOrchestrator.Core/Services/NuGetPackageBuilderService.cs#L135) |
| Template JS: only `forceMonacoLayout` | [editor-helpers.js](../src/BlazorDataOrchestrator.JobCreatorTemplate/wwwroot/js/editor-helpers.js) loaded at [App.razor#L24](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/App.razor#L24) |
| Web equivalents using `open(…, "_blank")` | dashboard [DownloadJobPackage#L1064](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L1064); dialog [DownloadCodePackage#L1203](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1203) → [JobPackageController#L32](../src/BlazorOrchestrator.Web/Controllers/JobPackageController.cs#L32) (`[Authorize(Roles = "Admin")]`, returns `File(...)` attachment) |
| Template distribution: Web build zips the template via `Package-JobTemplate.ps1` | [BlazorOrchestrator.Web.csproj#L9-L14](../src/BlazorOrchestrator.Web/BlazorOrchestrator.Web.csproj#L9), [Package-JobTemplate.ps1](../scripts/Package-JobTemplate.ps1) |

### F2 — Editor sizing

| What | Where |
|------|-------|
| Splitter 70/30 with fixed height `calc(100vh - 180px)` | [Home.razor#L55](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L55) |
| `<CodeEditor Height="100%" Width="100%">` inside a `flex-grow:1; height: calc(100% - 50px)` div | [Home.razor#L95-L103](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L95) |
| Package: `SimpleBlazorMonaco` 1.0.9 | [JobCreatorTemplate.csproj#L46](../src/BlazorDataOrchestrator.JobCreatorTemplate/BlazorDataOrchestrator.JobCreatorTemplate.csproj#L46) |
| Library's create call (read from the package's `staticwebassets/main.js` in the local NuGet cache — not in repo): `n.editor.create(e,{value:o,language:i,minimap:{enabled:!1}})`; Monaco's `automaticLayout` default is `false` | NuGet cache `simpleblazormonaco/1.0.9/staticwebassets/main.js` |
| `forceMonacoLayout()` is only called after AI code updates | [Home.razor#L1255](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L1255) |
| Web already intercepts `window.monaco` assignment and subscribes to `onDidCreateEditor` (to dispose detached editors) | [site.js#L14-L42](../src/BlazorOrchestrator.Web/wwwroot/js/site.js#L14) |
| Web editor | [JobDetailsDialog.razor#L407](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L407) |

### F3 — `/logs` Recent Activity

| What | Where |
|------|-------|
| Page, roles `Admin,ViewOnly`, single `isLoading` flag, refresh `Disabled="@isLoading"` | [Logs.razor#L12](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L12), [#L32](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L32), [#L205](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L205) |
| Initial load `OnInitializedAsync → LoadRecentActivityAsync` (render mode `InteractiveServer`, `prerender: false`) | [Logs.razor#L226](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L226), [App.razor#L18](../src/BlazorOrchestrator.Web/Components/App.razor#L18) |
| Per-job sequential `await JobManager.GetLatestLogForJobAsync(job.Id)` inside the loop | [Logs.razor#L259-L325](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L259) |
| `GetLatestLogForJobAsync` → `GetAllLogsForJobAsync(jobId, 1)` → `QueryAsync(filter: "JobId eq {jobId}", maxPerPage: 1)`, full enumeration, then sort + `Take(1)` | [JobManager.cs#L237-L277](../src/BlazorDataOrchestrator.Core/JobManager.cs#L237) |
| Same `maxPerPage: maxResults` pattern in `GetLogsForJobInstanceAsync` (partition query) | [JobManager.cs#L182-L190](../src/BlazorDataOrchestrator.Core/JobManager.cs#L182) |
| SQL side: jobs + schedules + newest instance per schedule | [JobService.cs#L235](../src/BlazorOrchestrator.Web/Services/JobService.cs#L235) |
| Other callers of `GetAllLogsForJobAsync(jobId)` (benefit from D4, signature must stay compatible) | [Logs.razor#L471](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L471), Web [Home.razor#L736](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L736), [JobDetailsDialog.razor#L810](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L810), template [Home.razor#L1938](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L1938) and generated copies under `src/<JobName>/` |

### F4 — All Logs tab

| What | Where |
|------|-------|
| Filters: Level, Jobs (`TextProperty="Text" ValueProperty="Value"`), search box — no `AllowFiltering` | [Logs.razor#L145-L162](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L145) |
| Columns: Timestamp, Job, Level, Action, Message, Instance | [Logs.razor#L175-L196](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L175) |
| Load: job name map from SQL, `GetRecentLogsAsync(200)` (last 7 days, newest 200), client-side filter | [Logs.razor#L388-L450](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L388), [JobManager.cs#L282](../src/BlazorDataOrchestrator.Core/JobManager.cs#L282) |
| Row model `LogEntry` / `FilterOption` (private nested classes) | [Logs.razor#L724](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L724), [#L745](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L745) |
| Job ↔ group is many-to-many (`Job.JobJobGroups` → `JobJobGroup.JobGroupId`) | [Job.cs#L45](../src/BlazorDataOrchestrator.Core/Data/Job.cs#L45), [JobJobGroup.cs](../src/BlazorDataOrchestrator.Core/Data/JobJobGroup.cs) |
| Group queries available | [JobGroupService.cs#L22-L51](../src/BlazorOrchestrator.Web/Services/JobGroupService.cs#L22) |
| Log entity has `JobId`, `JobInstanceId`, no group | [JobLogEntry#L23](../src/BlazorDataOrchestrator.Core/JobManager.cs#L23) |

### F5 — Upload history

| What | Where |
|------|-------|
| Mode bar with `History ({changeHistoryCount})` | [JobDetailsDialog.razor#L334](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L334) |
| Upload: `<InputFile OnChange=OnFileSelected>` → `UploadCodeFile` (admin check, 100 MB read, `.dll` rejection, `JobManager.UploadJobPackageAsync`) — **no history call** | [#L445](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L445), [#L1146-L1199](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1146) |
| `UploadJobPackageAsync` deletes the old blob, uploads `{jobId}_{guid}_{yyyyMMddHHmmss}{ext}`, updates `Job.JobCodeFile`, writes operational rows to `JobLogs` (not History) | [JobManager.cs#L881-L950](../src/BlazorDataOrchestrator.Core/JobManager.cs#L881) |
| History store: Azure Table `CodeChangeSnapshots`, PK = jobId, RowKey = `yyyyMMddHHmmssfff_guid`; write/read/count | [CodeChangeLogService.cs#L16](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L16), [#L30](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L30), [#L61](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L61), [#L162](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L162), [#L188](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L188) |
| History read uses a fixed `select:` column list (new columns must be added there) | [CodeChangeLogService.cs#L71](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L71) |
| User identity: `NameIdentifier` + `Name`; no user ⇒ write skipped | [CodeChangeLogService.cs#L272](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L272) |
| Config: `CodeChangeLogging:Enabled` (true), `:MaxSnapshotSizeBytes` (1048576), `:DeduplicateSnapshots` (true) | [CodeChangeLogService.cs#L332-L339](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L332) |
| DTO (plain class, not in any `DbSet`) | [JobCodeChangeLog.cs](../src/BlazorOrchestrator.Web/Data/JobCodeChangeLog.cs) |
| History card shows View/Restore whenever `SnapshotRowKey` is set | [JobDetailsDialog.razor#L506](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L506) |
| Background log helper + count refresh; badge colours | [#L2694](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2694), [#L2834](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2834) |
| Community import replaces package without history; called from `PullJobDialog` (inside the user's circuit) | [CommunityImportService.cs#L108](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L108), [PullJobDialog.razor#L95](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/PullJobDialog.razor#L95) |
| DI: `CodeChangeLogService` and `ICommunityImportService` are both scoped | [Program.cs#L274](../src/BlazorOrchestrator.Web/Program.cs#L274), [#L294](../src/BlazorOrchestrator.Web/Program.cs#L294) |

---

## Design

### Structure

```mermaid
flowchart LR
    subgraph Template["Job template - local"]
        THome["Home.razor Code tab"]
        TJs["editor-helpers.js"]
        TApi["GET /api/download-package"]
    end
    subgraph Web["Web app"]
        WLogs["Logs.razor"]
        WDialog["JobDetailsDialog.razor"]
        WHome["Home.razor dashboard"]
        WJs["site.js"]
        WCtl["JobPackageController"]
        WCcl["CodeChangeLogService"]
        WGrp["JobGroupService"]
        WImp["CommunityImportService"]
    end
    JM["Core JobManager"]
    TLogs[("JobLogs table")]
    TSnap[("CodeChangeSnapshots table")]
    Sql[("SQL Job, JobGroup, JobJobGroup")]
    Blob[("jobs blob container")]

    THome -->|"downloadFileFromUrl"| TJs
    TJs -->|"fetch"| TApi
    WHome -->|"downloadFileFromUrl"| WJs
    WDialog -->|"downloadFileFromUrl"| WJs
    WJs -->|"fetch"| WCtl
    WLogs -->|"partition queries"| JM
    WLogs -->|"memberships"| WGrp
    WGrp --> Sql
    JM --> TLogs
    WDialog -->|"LogPackageEventAsync"| WCcl
    WImp -->|"LogPackageEventAsync"| WCcl
    WCcl --> TSnap
    WDialog -->|"UploadJobPackageAsync"| JM
    JM --> Blob
```

### Per-feature design

**F1 — same-window download.** Add `window.downloadFileFromUrl(url, fileName)` to the template's `editor-helpers.js` and to the Web `site.js`. `OnCreatePackage` and the two Web download methods call it with `InvokeAsync<BrowserDownloadResult>` instead of `InvokeVoidAsync("open", …)`. On `ok == false`, the template appends `Download failed (HTTP {status})` to `logOutput`; the Web shows an error notification.

**F2 — editor auto-resize.** In the template's `editor-helpers.js`, hook Monaco creation the same way the Web `site.js` does (intercept `window.monaco` assignment, subscribe to `monaco.editor.onDidCreateEditor`) and call `editor.updateOptions({ automaticLayout: true })`. If `window.monaco` already exists when the script runs, apply the option to `monaco.editor.getEditors()` and subscribe immediately. In the Web `site.js`, add the same `updateOptions` call **inside the existing** `onDidCreateEditor` callback. Do **not** add a second `Object.defineProperty(window, 'monaco', …)`, because that would replace the disposal hook.

**F3 — Recent Activity.**
1. Core: fix `GetAllLogsForJobAsync` (D4). Add `GetLatestLogForJobInstanceAsync`: a single-partition query with `maxPerPage: 1000` that keeps only the newest `Timestamp` while enumerating. It **throws** on storage failure (D5a). Its scan is bounded by one instance's log count.
2. Page: split `isLoading` into `isLoadingRecent`, `isLoadingUpcoming`, `isLoadingLogs`; the refresh button disables only on the **current** tab's flag.
   - Wrap every page-level `JobService`/`JobGroupService` call in `_dbGate` (D5). Neither service accepts a `CancellationToken` ([JobService.cs#L235](../src/BlazorOrchestrator.Web/Services/JobService.cs#L235)), so pass the token only to `_dbGate.WaitAsync(token)`, then check `token.IsCancellationRequested` after the call returns and discard stale results.
   - Implement `IDisposable`: cancel all tab CTSs and dispose `_dbGate`.
   - Dialogs share the circuit's `DbContext`. `OpenLogsDialog` and `OpenScheduleDialog` ([Logs.razor#L526](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor#L526)) first `await _dbGate.WaitAsync()`, release it, then open the dialog. Page SQL phases are short and the modal blocks new page actions, so no page query overlaps the dialog's own queries. Change the `OnJobSaved` callback to set `_reloadUpcomingAfterDialog = true` instead of reloading immediately, and reload after `await DialogService.OpenAsync(...)` returns, because the dialog may still be querying.
3. `LoadRecentActivityAsync` (token = new Recent-tab CTS):
   - Build rows from SQL with `LatestMessage = "Loading…"`, clear `isLoadingRecent`, render.
   - Then fill messages via `Parallel.ForEachAsync` (`MaxDegreeOfParallelism = 4`, linked token + 10 s per-job timeout). Write to the row object only if the token is current. Call `InvokeAsync(StateHasChanged)` at most every 250 ms and once at the end.
   - No instance or no rows → `-`. Exception or timeout → `Unavailable`. Superseded-request cancellation → silent, no state change.

**F4 — All Logs.**
- `LogEntry` gains `List<int> JobGroupIds` and `string JobGroupNames` (comma-joined, `—` when none).
- Column order: **Instance** (90 px, centred) · Timestamp · Job · **Job Group** (160 px) · Level · Action · Message.
- Filter bar order: icon · Level · **Job Group** (searchable) · Jobs (searchable) · Search · Clear.
- Group options: all groups from `GetJobGroupsAsync()`, text `"{name}"` or `"{name} (inactive)"`.
- Pure filter logic moves to a new internal static `LogsFilterHelper` so it can be unit-tested.
- With no job/group selected, the view is unchanged: the 200 newest rows, filtered client-side. With a job or group selected, the page cancels any in-flight All Logs request and starts a new one: `JobManager.GetLogsForJobsAsync(jobIds, sinceUtc: now-7d, maxResults: 500, token)` with a 30 s overall timeout. Level and text filters are then applied client-side.
  - Partial failures (some jobs' queries failed) still render rows, plus a warning notification: "Logs for N job(s) could not be loaded."
  - A total failure (every job query failed, or the timeout fires) shows an error notification and keeps the previous rows.
  - **Clear** cancels any in-flight request and restores the default rows, so a late response can't repopulate filtered rows.

**F5 — Upload history.**
- `JobCodeChangeLog` gains `HasSnapshot` (default `true`, so existing rows behave as today).
- `CodeChangeLogService` gains `LogPackageEventAsync`, which writes a metadata entity with no `Content`, `HasSnapshot = false`, and skips de-duplication. `GetChangeHistoryAsync` adds `"HasSnapshot"` to its `select:` list; `MapEntityToChangeLog` reads it with `?? true`.
- `UploadCodeFile`:
  - Capture `previousBlob = Job.JobCodeFile`.
  - If `hasLoadedPackageFiles`, ask `DialogService.Confirm` ("Uploading replaces the package. The editor will reload from the new package and unsaved editor changes are discarded."). On cancel, abort.
  - `IsUploading = true` also disables the Mode select bar (D11).
  - After success, apply the D11 reset (`hasLoadedPackageFiles = false; loadedCodeModel = null; codeEditorInitialized = false; FileStorage.ClearFiles(JobId)`).
  - `await CodeChangeLog.LogPackageEventAsync(...)` (best-effort; it never throws), then refresh `changeHistoryCount`.
- History card: show View/Restore only when `change.HasSnapshot && !string.IsNullOrEmpty(change.SnapshotRowKey)`. Add badge styles `Upload → BadgeStyle.Primary`, `CommunityImport → BadgeStyle.Secondary` (`FileEdit` also uses Primary; acceptable, or pick another colour in review).
- `CommunityImportService` gets `CodeChangeLogService` injected and logs after its `UpdateJobAsync` succeeds. Logging failures are swallowed by the service and never fail the import.

---

## Contracts

No new configuration keys, CLI parameters, routes or SQL schema. Existing keys that apply: `CodeChangeLogging:Enabled` (bool, default `true`) gates both `LogCodeChangeAsync` and the new `LogPackageEventAsync`.

### Constants (code, not config)

| Name | Location | Type | Value |
|------|----------|------|-------|
| `RecentActivityParallelism` | `Logs.razor` | `int` | `4` |
| `LatestLogTimeout` | `Logs.razor` | `TimeSpan` | `10 s` |
| `FilteredLogsTimeout` | `Logs.razor` | `TimeSpan` | `30 s` |
| `FilteredLogsWindow` | `Logs.razor` | `TimeSpan` | `7 days` |
| `FilteredLogsCap` | `Logs.razor` | `int` | `500` |
| `ChangeTypeUpload` / `ChangeTypeCommunityImport` | `CodeChangeLogService` | `const string` | `"Upload"` / `"CommunityImport"` |

### JavaScript (template `editor-helpers.js` and Web `site.js`)

```js
/**
 * Same-origin download without a popup.
 * @param {string} url      Relative URL starting with "/" (absolute URLs are rejected).
 * @param {string} fileName Suggested file name; the server's Content-Disposition name is used if present.
 * @returns {Promise<{ ok: boolean, status: number }>} status 0 = network error or rejected URL.
 */
window.downloadFileFromUrl = async (url, fileName) => { /* fetch → check ok → Blob → <a download> → revokeObjectURL */ };
```

```csharp
// Template: private nested record in Home.razor. Web: new file Services/BrowserDownloadResult.cs
internal sealed record BrowserDownloadResult(bool Ok, int Status);

var result = await JSRuntime.InvokeAsync<BrowserDownloadResult>("downloadFileFromUrl", downloadUrl, fileName);
```

Sample: `downloadFileFromUrl("/api/job-package/42/download", "job-42.nupkg")` → `{ ok: true, status: 200 }`; same call for a job with no package → `{ ok: false, status: 404 }`.

### Core — `JobManager`

```csharp
// New, internal for unit tests (Core has InternalsVisibleTo Core.Tests)
internal static string BuildJobPartitionRangeFilter(int jobId);
// 7  -> "PartitionKey ge '7-' and PartitionKey lt '7.'"

// New, internal: keeps the newest `capacity` entries by Timestamp while streaming
// (PriorityQueue<JobLogEntry, DateTime> min-heap), so memory stays O(capacity) however many rows are scanned.
internal sealed class NewestLogCollector(int capacity)
{
    public void Add(JobLogEntry entry);
    public List<JobLogEntry> ToNewestFirstList();
}

// Changed filter + uses NewestLogCollector; signature stays source-compatible (new optional token last).
// Legacy behaviour kept: storage errors are swallowed and return what was collected (possibly empty).
public async Task<List<JobLogEntry>> GetAllLogsForJobAsync(int jobId, int maxResults = 500, CancellationToken cancellationToken = default);

// New. Single partition "{jobId}-{jobInstanceId}", maxPerPage 1000, full enumeration, returns newest or null when empty.
// Throws RequestFailedException on storage failure; throws OperationCanceledException on cancellation.
public async Task<JobLogEntry?> GetLatestLogForJobInstanceAsync(int jobId, int jobInstanceId, CancellationToken cancellationToken = default);

// New. Per job: partition-range filter + " and Timestamp ge datetime'<sinceUtc:o>'", max 4 jobs in parallel,
// one shared NewestLogCollector(maxResults). A failing job is recorded in FailedJobIds; others continue.
// Throws OperationCanceledException on cancellation.
public sealed record JobLogQueryResult(List<JobLogEntry> Entries, IReadOnlyList<int> FailedJobIds);
public async Task<JobLogQueryResult> GetLogsForJobsAsync(IReadOnlyCollection<int> jobIds, DateTime sinceUtc, int maxResults = 500, CancellationToken cancellationToken = default);
```

Behaviour rules:
- Newest-by-`Timestamp` correctness requires enumerating **every** page of the matched partitions, because RowKeys are GUIDs, not time-ordered. `maxResults` caps the **returned** rows and memory, not the rows scanned.
- `GetLatestLogForJobAsync(int)` stays for compatibility. It is faster after D4 (one job's partitions instead of the whole table) but still enumerates all of that job's rows.

Sample: `GetLogsForJobsAsync([5, 9], now-7d, 500)` where job 9's query fails → `Entries` = up to 500 rows of job 5, newest first; `FailedJobIds` = `[9]`.

### Web — `JobGroupService`

```csharp
public sealed record JobGroupMembership(int JobId, int JobGroupId, string JobGroupName, bool IsActive);

// Single projection over JobJobGroups join JobGroups, AsNoTracking
public async Task<List<JobGroupMembership>> GetJobGroupMembershipsAsync();
```

### Web — `LogsFilterHelper` (new, `internal static`)

```csharp
internal sealed record LogFilterOption(int Value, string Text);

internal static IReadOnlyList<int> ResolveJobIds(int? jobId, int? groupId, IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob);
internal static IReadOnlyList<LogFilterOption> JobOptionsForGroup(int? groupId, IReadOnlyDictionary<int, string> jobNames, IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob);
internal static int? KeepJobIfInGroup(int? jobId, int? groupId, IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob);
internal static string FormatGroupNames(IEnumerable<string> names); // "" or empty -> "—"
```

| Input | Output |
|-------|--------|
| `ResolveJobIds(jobId: 5, groupId: 2, …)` | `[5]` (job wins when both set and job ∈ group) |
| `ResolveJobIds(null, 2, {5:[2], 9:[2,3], 11:[]})` | `[5, 9]` |
| `ResolveJobIds(null, 99, …)` (empty group) | `[]` → UI shows "No log entries found." without querying |
| `KeepJobIfInGroup(11, 2, …)` | `null` |
| `FormatGroupNames(["Finance", "HR"])` | `"Finance, HR"` |

### Web — `CodeChangeLogService`

```csharp
public const string ChangeTypeUpload = "Upload";
public const string ChangeTypeCommunityImport = "CommunityImport";

public async Task LogPackageEventAsync(int jobId, string changeType, string fileName, string summary, CancellationToken cancellationToken = default);
// Best-effort, never throws: returns without writing when CodeChangeLogging:Enabled is false or no user id;
// catches and logs (ILogger.LogError) any table failure, like LogCodeChangeAsync.
```

Entity written to `CodeChangeSnapshots` (placeholders shown):

| Property | Example |
|----------|---------|
| `PartitionKey` | `"42"` |
| `RowKey` | `"20261215181530123_<guid>"` |
| `ChangeType` | `"Upload"` |
| `FileName` | `"<uploaded-file-name>.nupkg"` (original name chosen by the user) |
| `Summary` | `"Uploaded <uploaded-file-name>.nupkg (1.2 MB). Stored as 42_<guid>_20261215181530.nupkg. Replaced 42_<guid>_20261201000140.nupkg."` (≤ 1000 chars, same truncation as today) |
| `HasSnapshot` | `false` |
| `Content`, `ContentHash` | not written |
| `UserId`, `UserName` | from `GetCurrentUserAsync()` (`<user-id>`, `<user-name>`) |
| `Language` | `""` |
| `LinesAdded`, `LinesRemoved` | `0` |

`JobCodeChangeLog` DTO: add `public bool HasSnapshot { get; set; } = true;`.

---

## Flows

### Flow 1 — Create NuGet, same-window download

```mermaid
sequenceDiagram
    autonumber
    actor U as Developer
    participant H as Template Home
    participant P as NuGetPackageService
    participant J as editor-helpers js
    participant A as download-package endpoint
    U->>H: Click Create NuGet
    H->>H: Save current file
    alt Save fails
        H-->>U: Log Save failed and abort
    else Saved
        H->>P: Extract dependencies and create package
        alt Build throws
            P-->>H: Exception
            H-->>U: Log Error creating package
        else Package created
            P-->>H: Package path
            H->>J: downloadFileFromUrl
            J->>A: Same-origin fetch
            alt HTTP 200
                A-->>J: nupkg as attachment
                J->>J: Blob plus hidden anchor click
                J-->>H: ok true
                H-->>U: Log Download started
            else HTTP 404 or network error
                A-->>J: Error status
                J-->>H: ok false with status
                H-->>U: Log Download failed with HTTP status
            end
        end
    end
```

The Web dashboard and Edit Job download buttons follow the same path against `JobPackageController`. A `401`/`403` (session expired or not Admin) is reported as an error notification.

### Flow 2 — Editor auto-resize

```mermaid
flowchart TD
    A["CodeEditor renders"] --> B["SimpleBlazorMonaco calls editor.create"]
    B --> C{"Creation hook installed?"}
    C -->|"Yes"| D["onDidCreateEditor fires"]
    C -->|"No: monaco existed before script ran"| E["Apply to monaco.editor.getEditors"]
    D --> F["updateOptions automaticLayout true"]
    E --> F
    F --> G["Monaco observes host div size"]
    G --> H{"Host size changed?"}
    H -->|"Window maximized, splitter dragged, tab shown"| I["Editor re-layouts to fill host"]
    H -->|"No"| G
    I --> G
    F -->|"updateOptions throws"| K["console.warn, editor keeps creation size"]
```

### Flow 3 — Recent Activity load

```mermaid
flowchart TD
    S["OnInitializedAsync or Refresh"] --> C1["Cancel previous load, new token"]
    C1 --> Q["SQL GetJobsWithLatestInstanceAsync inside DB gate"]
    Q -->|"Throws"| E1["Error notification, isLoadingRecent false"]
    Q -->|"Cancelled or superseded"| E2["Stop silently"]
    Q -->|"OK"| R["Build rows, LatestMessage = Loading"]
    R --> V["isLoadingRecent false, grid renders"]
    V --> P{"Job has latest instance?"}
    P -->|"No"| N["LatestMessage = dash"]
    P -->|"Yes, max 4 in parallel"| T["GetLatestLogForJobInstanceAsync single partition"]
    T -->|"Found"| M["LatestMessage = Action and Details, 80 chars"]
    T -->|"Empty"| N
    T -->|"Timeout 10s or error"| X["LatestMessage = Unavailable"]
    M --> U["Throttled StateHasChanged"]
    N --> U
    X --> U
    D["Page disposed"] -.->|"cancel token"| T
```

### Flow 4 — All Logs filtering

```mermaid
flowchart TD
    A["All Logs tab opened"] --> B["Load jobs, groups, memberships, recent 200 logs"]
    B -->|"Error"| B1["Error notification, empty grid"]
    B -->|"OK"| D{"Job or Job Group selected?"}
    D -->|"No"| G["Level and text filter on recent 200"]
    D -->|"Yes"| C0["Cancel previous All Logs request, new token"]
    C0 --> E["ResolveJobIds"]
    E --> E0{"Any job ids?"}
    E0 -->|"No, empty group"| G0["Show No log entries found"]
    E0 -->|"Yes"| F["GetLogsForJobsAsync, 7 days, cap 500, 30s"]
    F -->|"All OK"| H["Level and text filter, render grid"]
    F -->|"Some jobs failed"| W["Render rows plus warning N jobs not loaded"]
    F -->|"All failed or timeout"| I["Error notification, keep previous rows"]
    F -->|"Superseded"| Z["Discard silently"]
    J["Job Group changed"] --> K["JobOptionsForGroup, KeepJobIfInGroup"]
    K --> D
    L["Clear clicked"] --> L1["Cancel in-flight request"]
    L1 --> G
```

### Flow 5 — Package upload recorded in History

```mermaid
sequenceDiagram
    autonumber
    actor U as Admin
    participant D as JobDetailsDialog
    participant M as JobManager
    participant C as CodeChangeLogService
    participant T as CodeChangeSnapshots table
    U->>D: Choose nupkg file
    alt Editor loaded this session
        D->>U: Confirm editor will reload
        U-->>D: Cancel ends here, nothing changes
    end
    D->>D: Disable Mode bar, EnsureAdmin, read up to 100 MB, reject dll entries
    alt Rejected or read fails
        D-->>U: Error notification, no history entry
    else Valid package
        D->>M: UploadJobPackageAsync
        alt Upload throws
            M-->>D: Exception
            D-->>U: Failed to upload, no history entry
        else Uploaded
            M-->>D: New blob name
            D->>D: Reset loaded package state
            D->>C: LogPackageEventAsync Upload
            alt Logging disabled, no user id, or table write fails
                C-->>D: Skipped, error logged server side
            else Written
                C->>T: Add metadata entity HasSnapshot false
            end
            D->>C: GetChangeCountAsync
            D-->>U: Success, History count refreshed
        end
    end
```

Community import uses the same `LogPackageEventAsync` call (`CommunityImport`) after `jobService.UpdateJobAsync(job)` succeeds. If the import later fails and the job is deleted, the orphan History rows stay under a job id that no longer exists (harmless; see Risks).

---

## File-by-file changes

| File | New/Modified | Change |
|------|--------------|--------|
| [editor-helpers.js](../src/BlazorDataOrchestrator.JobCreatorTemplate/wwwroot/js/editor-helpers.js) | Modified | Add `downloadFileFromUrl`; add Monaco creation hook setting `automaticLayout: true` (handles "monaco already defined") |
| [Template Home.razor](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L895) | Modified | `OnCreatePackage`: replace `InvokeVoidAsync("open", …)` with `InvokeAsync<BrowserDownloadResult>("downloadFileFromUrl", …)`; log failure; private `BrowserDownloadResult` record |
| [site.js](../src/BlazorOrchestrator.Web/wwwroot/js/site.js) | Modified | Add `downloadFileFromUrl`; call `editor.updateOptions({ automaticLayout: true })` inside the existing `onDidCreateEditor` callback |
| `src/BlazorOrchestrator.Web/Services/BrowserDownloadResult.cs` | New | `internal sealed record BrowserDownloadResult(bool Ok, int Status)` |
| [Web Home.razor](../src/BlazorOrchestrator.Web/Components/Pages/Home.razor#L1064) | Modified | `DownloadJobPackage` uses `downloadFileFromUrl`; notify on failure |
| [JobDetailsDialog.razor](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor) | Modified | `DownloadCodePackage` uses `downloadFileFromUrl`; Mode `RadzenSelectBar` gets `Disabled="@IsUploading"`; `UploadCodeFile` adds confirm + reset + `LogPackageEventAsync` + count refresh; History card gates View/Restore on `HasSnapshot`; `GetChangeTypeBadgeStyle` adds `Upload`, `CommunityImport` |
| [JobManager.cs](../src/BlazorDataOrchestrator.Core/JobManager.cs) | Modified | `BuildJobPartitionRangeFilter`; `NewestLogCollector`; `GetAllLogsForJobAsync` uses range filter, default page size, optional token; new `GetLatestLogForJobInstanceAsync`, `GetLogsForJobsAsync` + `JobLogQueryResult` |
| [Logs.razor](../src/BlazorOrchestrator.Web/Components/Pages/Logs.razor) | Modified | `@inject JobGroupService`; `@implements IDisposable`; per-tab flags; `_dbGate`; per-tab CTS with stale-result guard; dialog gating + deferred `OnJobSaved` reload; progressive Recent Activity; column reorder + Job Group column; Job Group filter; searchable dropdowns; cascade; refetch on job/group filter with partial-failure warning |
| `src/BlazorOrchestrator.Web/Services/LogsFilterHelper.cs` | New | Pure filter/option helpers + `LogFilterOption` record |
| [JobGroupService.cs](../src/BlazorOrchestrator.Web/Services/JobGroupService.cs) | Modified | `JobGroupMembership` record + `GetJobGroupMembershipsAsync()` |
| [CodeChangeLogService.cs](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs) | Modified | Change-type constants; `LogPackageEventAsync`; add `HasSnapshot` to `select:`; map `HasSnapshot` (`?? true`); make `MapEntityToChangeLog` `internal` for tests |
| [JobCodeChangeLog.cs](../src/BlazorOrchestrator.Web/Data/JobCodeChangeLog.cs) | Modified | `public bool HasSnapshot { get; set; } = true;` |
| [CommunityImportService.cs](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs) | Modified | Inject `CodeChangeLogService`; log `CommunityImport` after successful `UpdateJobAsync` |
| `tests/BlazorDataOrchestrator.Core.Tests/JobLogQueryTests.cs` | New | Partition-range filter tests |
| `tests/BlazorOrchestrator.Web.Tests/LogsFilterHelperTests.cs` | New | Group/job resolution, cascade, formatting |
| `tests/BlazorOrchestrator.Web.Tests/CodeChangeLogServiceTests.cs` | New | `MapEntityToChangeLog` `HasSnapshot` mapping |
| [wiki-content/Online.md](../wiki-content/Online.md#L35) | Modified | Upload row: "Each upload is recorded in **History** (metadata only)." |

---

## Security and privacy

| Topic | Handling |
|-------|----------|
| Download helper misuse | `downloadFileFromUrl` accepts only relative URLs starting with `/` (not `//`), uses `credentials: 'same-origin'`, and revokes the Blob URL after the click. Server authorization is unchanged: the template endpoint still requires `IsBuiltPackagePath`; the Web controller stays `[Authorize(Roles = "Admin")]` |
| OData filter injection | All new table filters are built from `int` job/instance ids and a formatted `DateTime`; there is no user text in filters |
| Role exposure on `/logs` | `ViewOnly` users can now see job **group names** on `/logs`. Group names are already visible to anyone who can see the dashboard group filter **(assumed: `ViewOnly` can open the dashboard; confirm)** |
| History data | Upload entries store the user id/name (as existing entries do), the original file name and the blob names. No package content or secrets are stored. Reserved connection strings are blanked inside the package by `PackageAppSettingsStamper` before storage ([JobManager.cs#L920](../src/BlazorDataOrchestrator.Core/JobManager.cs#L920)) and are not read by this feature |
| Community imports | Attributed to the importing user, which makes third-party code introduction auditable |
| Memory | A Blob download buffers the package in the browser. Uploads are capped at 100 MB ([JobDetailsDialog.razor#L1156](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1156)) and imports at 15 MB, so the worst case is about 100 MB |

---

## Test plan

### Automated (xUnit v3; Web tests also have bUnit, see [Web.Tests.csproj](../tests/BlazorOrchestrator.Web.Tests/BlazorOrchestrator.Web.Tests.csproj))

| Test file | Cases |
|-----------|-------|
| `Core.Tests/JobLogQueryTests.cs` | `BuildJobPartitionRangeFilter(7)` equals `"PartitionKey ge '7-' and PartitionKey lt '7.'"`. Using `string.CompareOrdinal` against the bounds: `"7-0"`, `"7-734"` are inside; `"73-1"`, `"70-1"`, `"8-1"`, `"6-9"` are outside. `NewestLogCollector(3)` fed 10 entries in **shuffled** timestamp order (simulating GUID-ordered pages) returns the 3 newest, newest first; capacity 0 returns empty; equal timestamps don't throw |
| `Web.Tests/LogsFilterHelperTests.cs` | Group → job ids (multi-group job counted once); empty group → `[]`; job outside group cleared by `KeepJobIfInGroup`; `JobOptionsForGroup(null)` returns all jobs; `FormatGroupNames` empty → `"—"` |
| `Web.Tests/CodeChangeLogServiceTests.cs` | Entity without `HasSnapshot` → `true`; with `HasSnapshot=false` → `false`; `ChangeType` round-trips |

Run: `dotnet test tests/BlazorDataOrchestrator.Core.Tests` and `dotnet test tests/BlazorOrchestrator.Web.Tests` (the `TemplateZipTests` in Web.Tests also guard that the template still packages).

### Manual (start the platform with `aspire run`; Chrome with default popup settings)

| # | Scenario | Expected |
|---|----------|----------|
| M1 | Template: Create NuGet | `.nupkg` lands in Downloads; no popup-blocked icon in the address bar; output log shows "Download started" |
| M2 | Template: delete the built package file between build and download (or point to a bad path in devtools) | Output log shows `Download failed (HTTP 404)`; page stays |
| M3 | Web: dashboard + Edit Job → Download NuGet Package | Same-tab download |
| M4 | Template: load page in a small window, then maximize; drag splitter; switch Logs ↔ Code tabs | Editor always fills its bordered area |
| M5 | Web Edit Job: resize the browser while the Editor mode is open | Editor fills its area |
| M6 | `/logs` with ≥ 20 jobs and a large `JobLogs` table | Grid visible in < 5 s **(target, assumed acceptable)**; messages fill in progressively; refresh button re-enables |
| M7 | `/logs`: switch tabs rapidly during load; open **View Full Schedule** while Recent Activity messages are still filling; save the job in that dialog | No EF "second operation" error; each tab shows its own spinner; Upcoming Runs reloads after the dialog closes |
| M7a | All Logs: pick group A, then immediately group B (use devtools network throttling to slow A); then pick a job and press **Clear** before it returns | Grid shows group B results only; after Clear it shows the default 200 rows and never flips back |
| M8 | Stop Azurite while on Recent Activity, then Refresh | Grid renders from SQL; messages show `Unavailable` (not `-`) |
| M8a | All Logs with a group whose jobs include one non-existent/failing partition (or stop Azurite mid-query) | Partial: rows + "Logs for N job(s) could not be loaded." Total: error notification, previous rows kept |
| M9 | All Logs: column order, Job Group column, multi-group job shows "A, B", job with no group shows "—" | As specified |
| M10 | All Logs: type "fost" in Jobs dropdown | Matches names containing "Fost…" (case-insensitive, mid-string) |
| M11 | Select group → Jobs list narrows; pick group not containing selected job → job cleared | As specified |
| M12 | Select a noisy job's sibling in a group | Rows from all group jobs within 7 days (≤ 500), not only from the 200 default rows |
| M13 | Edit Job → Upload `.nupkg` | `History (n+1)`; entry badge `Upload`, file name, summary, user, time; no View/Restore buttons |
| M14 | Open Editor, then Upload, then Editor again | Confirm shown before upload; Editor shows uploaded code |
| M14a | Upload a large package (throttle network) and try to click **Editor** or **History** while "Uploading..." shows | Mode bar is disabled until the upload finishes |
| M15 | Upload a package with a `.dll` | Rejected; History count unchanged |
| M16 | Pull a job from Community | New job's History has one `CommunityImport` entry |
| M17 | Set `CodeChangeLogging:Enabled=false` and upload | Upload succeeds; no History entry |

---

## Risks and mitigations

| Risk | Likelihood | Mitigation |
|------|-----------|------------|
| Generated job projects under `src/<JobName>/` and already-downloaded templates keep the popup and editor bugs | High | The template zip is rebuilt from source on every Web build ([Web.csproj#L9](../src/BlazorOrchestrator.Web/BlazorOrchestrator.Web.csproj#L9)); add a release note telling users to re-download the template, or copy the two-line `editor-helpers.js`/`OnCreatePackage` change into an existing project |
| Partition-range change misses logs written with a different partition format | Low | All writers verified (D4). Logs with `JobId=0` (Python logger unable to resolve the job id) were already excluded by `JobId eq` |
| Concurrent EF use on `/logs` (page tabs and the `JobDetailsDialog` it opens share one circuit-scoped `DbContext`) | Medium today | `_dbGate` for page calls; dialogs open only after the gate is free; `OnJobSaved` reload deferred until the dialog closes (see F3 design). Table queries don't touch EF |
| Out-of-order completion overwrites newer results | Medium | Per-tab CTS replaced on every request; publish only when the token is current (D5); manual M7a |
| Noisy jobs make filtered All Logs slow (range ≠ bounded scan) | Medium | 4-way parallelism, 30 s overall timeout, `NewestLogCollector` caps memory; partial-failure warning |
| History missing for an upload (logging disabled, no user id, table failure, or the process stops between blob commit and history write) | Low | Explicitly best-effort (G6), same as existing History entries. Durable exactly-once audit would need an outbox; out of scope |
| `GetRecentLogsAsync` (default All Logs) is still a non-key `Timestamp` scan and will slow as `JobLogs` grows | Medium, long term | Out of scope; listed in Open questions |
| Monaco hook installed after `window.monaco` is set (script-order change) | Low | Helper applies `automaticLayout` to existing editors and subscribes immediately when `monaco` already exists |
| Overwriting the Web disposal hook in `site.js` | Medium if done carelessly | Extend the existing callback; don't redefine the property (called out in design) |
| Duplicate History rows if a user double-uploads | Low | Acceptable: each upload is a real event; the `InputFile` is disabled while `IsUploading` |
| Orphan History rows after a failed Community import deletes the job | Low | Rows are keyed by the deleted job id and never shown; no cleanup needed |
| Pre-existing de-dup check reads the **oldest** row (RowKey is ascending) | Exists today | `LogPackageEventAsync` bypasses de-dup; fixing it is a separate follow-up |
| `GetLogsForJobInstanceAsync` has the same `maxPerPage` misuse for small `maxResults` | Exists today | Not called by this feature's hot paths; note for follow-up |

---

## Implementation tasks

Ordered; each is one PR.

- [x] **T1 — Same-window downloads (F1).** Add `downloadFileFromUrl` to `editor-helpers.js` and `site.js`; add `BrowserDownloadResult`; update template `OnCreatePackage`, Web `DownloadJobPackage`, and `DownloadCodePackage`.
  *Done when:* M1–M3 pass, `grep 'InvokeVoidAsync("open", downloadUrl'` finds no matches in the template or Web, and `TemplateZipTests` pass (the zip must match the edited template source).
- [x] **T2 — Editor auto-resize (F2).** Monaco creation hook in `editor-helpers.js`; `updateOptions` in the existing `site.js` callback.
  *Done when:* M4–M5 pass, and the Web editor-disposal behaviour still works: open and close Edit Job twice, and `monaco.editor.getEditors().length` doesn't grow (check in devtools).
- [x] **T3 — Core log queries (F3/F4 foundation).** `BuildJobPartitionRangeFilter`; `NewestLogCollector`; range filter in `GetAllLogsForJobAsync`; `GetLatestLogForJobInstanceAsync` (throws); `GetLogsForJobsAsync` + `JobLogQueryResult`; `JobLogQueryTests`.
  *Done when:* Core tests pass, and the Edit Job → Logs tab plus the template Logs tab still show the same entries as before for a sample job.
- [x] **T4 — Recent Activity loading (F3).** Per-tab flags, `_dbGate`, per-tab CTS + `IDisposable`, dialog gating and deferred `OnJobSaved` reload, progressive Latest Message.
  *Done when:* M6–M8 pass.
- [x] **T5 — All Logs columns and group data (F4 part 1).** `GetJobGroupMembershipsAsync`; `LogEntry` group fields; column reorder; Job Group column; `LogsFilterHelper.FormatGroupNames`.
  *Done when:* M9 passes.
- [x] **T6 — All Logs filters (F4 part 2).** Job Group dropdown (all groups, inactive labelled); searchable dropdowns (D13); cascade; refetch via `GetLogsForJobsAsync` with request cancellation, partial-failure warning and Clear cancellation; `LogsFilterHelperTests`.
  *Done when:* M10–M12, M7a and M8a pass, and the Web tests pass.
- [x] **T7 — Upload history + editor reset (F5).** `HasSnapshot` DTO and mapping; `LogPackageEventAsync`; dialog upload changes (confirm, Mode bar disabled while uploading, reset, log); History gating; badge styles; `CodeChangeLogServiceTests`; wiki `Online.md` line.
  *Done when:* M13–M15, M14a and M17 pass.
- [x] **T8 — Community import history (F5).** Inject the logger into `CommunityImportService`; log after success.
  *Done when:* M16 passes and existing community import behaviour is unchanged (job still created disabled).

---

## Acceptance criteria

1. With Chrome's default settings, **Create NuGet** (template) and **Download NuGet Package** (Web dashboard and Edit Job) download in the same tab, and no popup-blocked indicator appears.
2. Download failures are visible to the user (template output log / Web notification) and the page doesn't navigate.
3. The template and Web Monaco editors fill their containers after load, window maximize/restore, splitter drag and tab switches.
4. `/logs` Recent Activity shows its grid without waiting for table storage; every row ends with a message, `-` (no logs), or `Unavailable` (lookup failed or timed out); the refresh button re-enables.
5. All Logs columns are, in order: Instance, Timestamp, Job, Job Group, Level, Action, Message.
6. The All Logs filter bar has, in order: Level, Job Group, Jobs, Search. Job Group and Jobs filter by typed text (case-insensitive, contains).
7. Choosing a group limits the Jobs list to that group, and job/group filters return matching rows from the last 7 days (up to 500), not only from the default 200. A newer filter selection or Clear always wins over an older in-flight request.
8. With logging enabled and an authenticated user, every successful Edit Job upload and Community import adds exactly one History entry (`Upload` / `CommunityImport`) with user, time and file name, and the History count updates. Rejected or failed uploads add none. If the history write itself fails, the upload still succeeds (best-effort).
9. Upload/import entries show no View/Restore buttons; existing entries still do.
10. After an upload, the Editor shows the uploaded package's code, and the Mode bar is disabled while the upload is in progress.
11. All existing and new tests in `Core.Tests` and `Web.Tests` pass.

---

## Open questions

1. **Recent Activity target:** is "grid visible in < 5 s with ~50 jobs" the right bar, or is there a known job count to test against?
2. **Default All Logs view** (`GetRecentLogsAsync`) still scans the table on `Timestamp`. Should a follow-up add a time-bucketed partition or secondary index table?
3. **De-dup bug** in `CodeChangeLogService.WriteSnapshotAsync` (compares against the oldest row, not the newest): fix in a separate PR?
4. **Generated job projects** under `src/<JobName>/`: should they be refreshed from the template in this repo, or left to their owners?
5. **ViewOnly role** seeing group names on `/logs`: acceptable? (assumed yes)
6. **Badge colours** for `Upload`/`CommunityImport`: Primary is shared with `FileEdit`; any preference?
