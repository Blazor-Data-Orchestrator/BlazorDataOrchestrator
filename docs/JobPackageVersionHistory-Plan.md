# Job Package Version History Plan

> **Execution order: 3 of 3.** Independent of [JobErrorRowsInParameters-Plan.md](./JobErrorRowsInParameters-Plan.md) (1 of 3) and [DashboardLastRunAndStatus-Plan.md](./DashboardLastRunAndStatus-Plan.md) (2 of 3); no file is changed by more than one plan. It goes last because it is the largest. It changes how package blobs are stored, touches Core, Web, the local job template and Community import, and needs the most manual testing.

## Summary

**Edit Job → Code → History** lists per-file text snapshots (mostly repeated `LOAD main.cs, Code loaded from package` rows). A user cannot get back a previous **package**: every save or upload deletes the old `.nupkg`. This plan keeps each package as a version, lets an Admin download any version, and lets an Admin revert the job to it in one click.

| # | Area | Reported problem | Root cause (verified in code) |
|---|------|------------------|-------------------------------|
| V1 | Package storage | Previous packages can't be restored or downloaded | [`JobManager.UploadJobPackageAsync`](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1053) deletes the current blob **before** uploading the new one ([#L1064-L1070](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1064)). Every package write goes through it: Edit Job upload ([JobDetailsDialog.razor#L1198](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1198)), Save & Compile and Run Job Now with editor code (via [WebNuGetPackageService.cs#L143](../src/BlazorOrchestrator.Web/Services/WebNuGetPackageService.cs#L143), called at [#L2204](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2204) and [#L2344](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2344)), Community import ([CommunityImportService.cs#L55](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L55)), and the local job template ([JobCreatorTemplate Home.razor#L668](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L668)) |
| V2 | History list | Only file-level text, no package | History reads the `CodeChangeSnapshots` table of per-file `Content` ([CodeChangeLogService.cs#L16](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L16), [#L219-L265](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L219)). **Restore** puts one file's text into the editor and asks for Save & Compile ([JobDetailsDialog.razor#L2832-L2883](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2832)). Upload entries are metadata only, with no buttons ([#L1212](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1212), [#L506](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L506)) |
| V3 | History noise | Many identical `LOAD` rows | Opening the Editor logs a `Load` snapshot ([JobDetailsDialog.razor#L1904](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1904)). The de-dup check is meant to skip unchanged content, but it reads the **first** row of the job+file query ([CodeChangeLogService.cs#L231-L245](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L231)). RowKeys start with `yyyyMMddHHmmssfff` and Table Storage returns them in ascending order, so that is the **oldest** row, and an unchanged re-open is rarely skipped |

---

## Goals and non-goals

### Goals

- G1. Every package write keeps the previous package blob and records a **package version**: who, when, source, original file name, size.
- G2. History shows package versions mixed with file snapshots, newest first. Each version row has **Download** (export the `.nupkg`). Every version except the current one also has **Revert**.
- G3. **Revert** makes the chosen version the job's current package immediately and records a new `Revert` version. The next run, including runs already queued but not started, uses it.
- G4. At most `PackageHistory:MaxVersionsPerJob` (default 20) versions per job are kept, and the current package counts as one of them. Older ones and their blobs are pruned. The current package is never pruned.
- G5. The package in place when this ships becomes revertable after the first change (a `Baseline` version).
- G6. `LOAD` rows are no longer written or shown, and the de-dup check compares against the **newest** snapshot.
- G7. A package write never leaves the job pointing at a deleted blob, which today's delete-first order can do.

### Non-goals

- Diffs between packages, or browsing files inside an old package. Download it and open locally.
- Restoring versions that were deleted before this ships. Those blobs are gone.
- Deleting versions or blobs when a job is deleted. Today's job delete already leaves the current blob behind ([JobService.cs#L83-L106](../src/BlazorOrchestrator.Web/Services/JobService.cs#L83), [JobManager.cs#L546-L571](../src/BlazorDataOrchestrator.Core/JobManager.cs#L546)); see Open questions.
- A manual "delete this version" button.
- Changing the per-file **View/Restore** feature, or Agent and Scheduler code.
- SQL schema changes.

---

## Decisions

| ID | Decision | Rejected alternative(s) | Why |
|----|----------|------------------------|-----|
| D1 | Keep old blobs in the existing `jobs` container, and record versions in a new Azure **Table** `JobPackageVersions` | (a) Azure Blob versioning / soft delete: an infrastructure change in every environment, not available in Azurite for local Podman runs **(assumed)**, and no who/why metadata. (b) New SQL table: needs a `!SQL` script, a version bump ([ApplicationVersion.cs#L25](../src/BlazorDataOrchestrator.Core/ApplicationVersion.cs#L25)) and an Upgrade Wizard run. (c) Add columns to `CodeChangeSnapshots`: that table is owned by the Web service, so writes from the Core funnel and the local template would be missed | Tables are already used for history (`CodeChangeSnapshots`) and logs (`JobLogs`) and are created on demand, so this works the same under Azurite and Azure |
| D2 | Record the version inside Core `UploadJobPackageAsync`, the single funnel | Record in each Web caller | Covers every writer in V1, including the local template and any future caller |
| D3 | Add a **new overload** `UploadJobPackageAsync(int, Stream, string, PackageVersionContext)`; the 3-argument method calls it with source `Upload` | An optional 4th parameter | `CommunityImportService` binds the method as a method group to `Func<int, Stream, string, Task<string>>` ([#L55](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L55), [#L66](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L66)). Optional parameters don't apply to method-group conversion, so it would stop compiling. The ~13 generated job projects under `src/<JobName>/` also call the 3-argument form |
| D4 | New order: upload the new blob → update `Job.JobCodeFile` → write the version (plus a Baseline if needed) → prune. Never delete the previous blob directly. If the SQL save throws, re-read `JobCodeFile` with a fresh context: delete the new blob only if that read **succeeds** and shows a different blob; otherwise keep it and log it as a possible orphan | Keep delete-first; or always delete the new blob on a save exception | Today, if the upload or the SQL save fails after the delete, the job points at a deleted blob. A save can also commit and then fail to acknowledge; deleting unconditionally would break the job. An orphan blob is cheaper than a broken pointer |
| D5 | **Revert** copies the old version into a new blob through the same upload overload (source `Revert`) | (a) Point `JobCodeFile` at the old blob: two version rows would share one blob, and pruning one would delete the other's package; it would also break invariant I1 (D15). (b) Server-side `StartCopyFromUri`: needs a SAS or extra RBAC under managed identity **(assumed)** | One blob per version row keeps pruning safe. Packages are capped at 100 MB ([JobDetailsDialog.razor#L1173](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1173)), so a download and re-upload is fine. The upload re-runs appsettings stamping, which rewrites every appsettings entry ([PackageAppSettingsStamper.cs#L67-L78](../src/BlazorDataOrchestrator.Core/Services/PackageAppSettingsStamper.cs#L67)). The reverted package is therefore **semantically** equal to the old version (same files; appsettings with the same values, since reserved keys are already blank), **not byte-identical** |
| D6 | Revert is immediate after a confirm dialog | Load into the Editor and require Save & Compile | User decision: fastest rollback |
| D7 | At most `MaxVersionsPerJob` version rows per job (default 20, configurable; `<= 0` keeps all). The current package always occupies one of those slots | Keep all; time-based; "max plus current" | User decision; a hard bound on storage |
| D8 | Versions appear **inside** the History list, with Download and Revert buttons and a **Current** badge | A separate "Versions" mode | User decision |
| D9 | Stop writing the metadata-only `Upload` / `CommunityImport` rows (`LogPackageEventAsync`). The version row replaces them; old rows still display | Keep both | They would duplicate every package write in the list |
| D10 | Stop writing `Load` rows; filter existing `Load` rows out of the list and the count; fix the de-dup to compare with the newest row | Only fix de-dup | User decision: stop writing them. Hiding existing rows was decided while writing this plan (they carry no change), see Open questions |
| D11 | Version id = `{(DateTime.MaxValue.Ticks - createdUtc.Ticks):D19}_{guid:N}`, used as the RowKey | Timestamp-first like `CodeChangeSnapshots` | Table Storage returns rows in RowKey order, so listing is newest-first without sorting. The id is validated with a regex and the client never sends blob names |
| D12 | Version download is a new route on the existing `[Authorize(Roles = "Admin")]` [JobPackageController](../src/BlazorOrchestrator.Web/Controllers/JobPackageController.cs#L11) | New controller | Same auth, logging and file-name rules |
| D13 | Kill switch `PackageHistory:Enabled` (default `true`). `false` restores today's delete-previous behavior and writes no versions | No switch | Safe rollback if storage cost or bugs appear |
| D14 | Version bookkeeping (Baseline, version row, prune) is **best-effort**: failures are logged to `JobLogs` and never fail the package write | Fail the write | Same stance as existing History writes. The job's runnable package matters more than its history |
| D15 | Pruning safety rests on two invariants plus a fresh pointer read. **I1:** a blob that has a version row never *becomes* current again after the save that first made it current (rows are written only after that save; revert copies; no other code writes `JobCodeFile`, see D16). **I2:** prune reads `Job.JobCodeFile` fresh from SQL at its start and again immediately before each blob delete, and never deletes that blob. It does not use the caller's `newBlob` | A distributed per-job lock (blob lease or SQL app lock) around pointer + prune | With I1, a blob seen as non-current can't become current later, so "read, then delete" is safe without a lock. Using `newBlob` is unsafe: a slower writer would treat its own, already superseded, blob as current and could prune the winner's blob |
| D16 | Stop every other `JobCodeFile` writer: `JobService.UpdateJobAsync` marks `JobCodeFile` as not modified, and `JobManager.UpdateJobCodeFileAsync` (no callers) is marked `[Obsolete]` and throws `NotSupportedException` | Leave them | `UpdateJobAsync` saves the whole entity ([JobService.cs#L71-L77](../src/BlazorOrchestrator.Web/Services/JobService.cs#L71)). An Edit Job dialog opened before a revert would write its stale `JobCodeFile` back on **Save** ([JobDetailsDialog.razor#L926-L933](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L926)). That breaks I1, and the blob may already be pruned |
| D17 | One mutation guard in the dialog: `IsPackageMutationBusy => IsUploading \|\| isRevertingPackage \|\| isCompilingCode \|\| isRunningJobWithCode`. It disables the mode bar, Upload, Save & Compile, Run Job Now and the version buttons, **and** every one of those handlers returns early when it is true | Separate flags per button | A pending Save & Compile could otherwise upload after a revert and silently undo it |
| D18 | `PackageHistory:*` settings are **per writer**. Web reads them from its configuration; the local job template reads the same keys from its own configuration ([JobCreatorTemplate Program.cs#L85-L92](../src/BlazorDataOrchestrator.JobCreatorTemplate/Program.cs#L85)) | One installation-wide setting in SQL | No settings table exists for this; documented in the release note. Pruning still protects the current package whichever writer runs it |

---

## Current state

| What | Where |
|------|-------|
| `JobManager` holds `_packageContainerClient` for container `jobs` and an optional `_tableServiceClient`; two public constructors and an internal test constructor | [JobManager.cs#L96-L190](../src/BlazorDataOrchestrator.Core/JobManager.cs#L96) |
| `UploadJobPackageAsync(int jobId, Stream fileStream, string fileName)`: delete current blob, name `{jobId}_{guid:N}_{yyyyMMddHHmmss}{ext}`, stamp reserved connection strings blank (`PackageAppSettingsStamper`), upload, set `JobCodeFile`, save, log | [JobManager.cs#L1053-L1123](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1053) |
| `GetJobCodeFileAsync`, `JobPackageExistsAsync`, `DownloadJobPackageAsync(int jobId)` (current package only) | [JobManager.cs#L1132](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1132), [#L1142](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1142), [#L1161](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1161) |
| Agent downloads `job.JobCodeFile` when the run is **processed**, not when it is queued | [JobManager.cs#L1493](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1493) |
| Maintenance method `BlankReservedConnectionStringsInStoredPackagesAsync` re-stamps **every** `.nupkg`/`.zip` blob in `jobs` in place, so retained versions are covered too | [JobManager.cs#L1199-L1236](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1199) |
| Stamper rewrites every valid appsettings entry and lists it in `StampedFiles`, even if the content didn't change | [PackageAppSettingsStamper.cs#L67-L78](../src/BlazorDataOrchestrator.Core/Services/PackageAppSettingsStamper.cs#L67) |
| Other `JobCodeFile` writers: `JobService.UpdateJobAsync` (whole entity, called by the dialog's **Save**) and `JobManager.UpdateJobCodeFileAsync` (no callers) | [JobService.cs#L71-L77](../src/BlazorOrchestrator.Web/Services/JobService.cs#L71), [JobDetailsDialog.razor#L926-L933](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L926), [JobManager.cs#L1616](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1616) |
| Existing busy flags: `IsUploading`, `isCompilingCode` (Save & Compile), `isRunningJobWithCode` | [JobDetailsDialog.razor#L329-L330](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L329), [#L381-L386](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L381), [#L2262](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2262) |
| Source-contract test pinning dialog text: `Disabled="@IsUploading"`, `CodeChangeLogService.ChangeTypeUpload`, `"Upload" => BadgeStyle.Success`, `"CommunityImport" => BadgeStyle.Info` | [CodeChangeLogServiceTests.cs#L113-L127](../tests/BlazorOrchestrator.Web.Tests/CodeChangeLogServiceTests.cs#L113) |
| Core and Web expose internals to their test projects | [Core.csproj#L13](../src/BlazorDataOrchestrator.Core/BlazorDataOrchestrator.Core.csproj#L13), [Web.csproj#L83](../src/BlazorOrchestrator.Web/BlazorOrchestrator.Web.csproj#L83) |
| Placeholder `JobCodeFile = "Designer.cs"` for designer-created jobs (no blob) | [JobManager.cs#L1011](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1011) |
| `JobStorageService` (same container, also delete-then-upload in `UpdatePackageAsync`); not on the upload paths above | [JobStorageService.cs#L80](../src/BlazorDataOrchestrator.Core/Services/JobStorageService.cs#L80) |
| Web registers `JobManager` per scope from DI clients | [Program.cs#L261-L269](../src/BlazorOrchestrator.Web/Program.cs#L261) |
| Template registers `JobManager` from connection strings | [JobCreatorTemplate Program.cs#L85-L92](../src/BlazorDataOrchestrator.JobCreatorTemplate/Program.cs#L85) |
| Code tab mode bar (`Disabled="@IsUploading"`), Upload panel (current package name, Download, `InputFile accept=".nupkg,.zip"`), History panel and card buttons | [JobDetailsDialog.razor#L329-L338](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L329), [#L416-L455](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L416), [#L457-L520](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L457) |
| Admin gating: `IsAdmin` from role, `EnsureAdmin()` | [JobDetailsDialog.razor#L618-L624](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L618), [#L718](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L718) |
| `UploadCodeFile`: confirm if the editor was loaded, 100 MB read, `.dll` rejection, upload, `ResetLoadedPackageState()`, `LogPackageEventAsync(Upload)`, count refresh | [JobDetailsDialog.razor#L1146-L1230](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1146), [#L1689](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1689) |
| Current-package download via `downloadFileFromUrl` → `/api/job-package/{jobId}/download` | [JobDetailsDialog.razor#L1241-L1262](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L1241), [JobPackageController.cs#L33-L74](../src/BlazorOrchestrator.Web/Controllers/JobPackageController.cs#L33) |
| History load/paging (`historyPageSize = 20`) and count refresh points | [JobDetailsDialog.razor#L685](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L685), [#L748](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L748), [#L2745-L2760](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2745), [#L2764-L2803](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2764) |
| Badge colours by change type | [JobDetailsDialog.razor#L2885](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor#L2885) |
| `CodeChangeLogService`: `LogCodeChangeAsync`, `virtual LogPackageEventAsync`, `GetChangeHistoryAsync` (loads the whole partition, sorts, skip/take; fixed `select:` list), `GetChangeCountAsync`, private `GetCurrentUserAsync` | [CodeChangeLogService.cs#L32](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L32), [#L63](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L63), [#L92-L125](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L92), [#L193](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L193), [#L328](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L328) |
| History DTO (`HasSnapshot` gates View/Restore) | [JobCodeChangeLog.cs](../src/BlazorOrchestrator.Web/Data/JobCodeChangeLog.cs) |
| `WebNuGetPackageService.UploadPackageAsync` / `CreateAndUploadPackageAsync(int jobId, JobCodeModel codeModel)` | [WebNuGetPackageService.cs#L138-L170](../src/BlazorOrchestrator.Web/Services/WebNuGetPackageService.cs#L138) |
| Community import: upload delegate, then `SafeLogPackageEventAsync` | [CommunityImportService.cs#L43-L79](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L43), [#L141-L160](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L141), [#L262](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L262) |
| Tests that depend on these: fake `CodeChangeLogService` overriding `LogPackageEventAsync`; upload delegate parameter | [CommunityImportServiceTests.cs#L123](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs#L123), [#L242](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs#L242), [CodeChangeLogServiceTests.cs#L73-L110](../tests/BlazorOrchestrator.Web.Tests/CodeChangeLogServiceTests.cs#L73) |
| Wiki says uploads are recorded in History "(metadata only)" | [wiki-content/Online.md#L35](../wiki-content/Online.md#L35) |

---

## Design

### Structure

```mermaid
flowchart LR
    subgraph Callers["Package writers"]
        Up["Edit Job Upload"]
        Save["Save and Compile, Run with code"]
        Imp["Community import"]
        Tpl["Local job template"]
    end
    Dlg["JobDetailsDialog History"]
    Ctl["JobPackageController"]
    JM["Core JobManager"]
    Store["JobPackageVersionStore"]
    CCL["CodeChangeLogService"]
    Blob[("Blob container jobs")]
    Ver[("Table JobPackageVersions")]
    Snap[("Table CodeChangeSnapshots")]
    Sql[("SQL Job.JobCodeFile")]
    Up --> JM
    Save --> JM
    Imp --> JM
    Tpl --> JM
    Dlg -->|"versions, revert"| JM
    Dlg -->|"file snapshots, merge"| CCL
    Ctl -->|"download version"| JM
    JM --> Store
    JM --> Blob
    JM --> Sql
    Store --> Ver
    CCL --> Snap
```

### Core

- **`JobPackageVersionStore`** (new, `Core/Services`) wraps the `JobPackageVersions` table and blob deletes for pruning. `JobManager` creates it when `_tableServiceClient` is not null. With the internal test constructor there is no store, and versioning is skipped.
- **`PackageWriteCoordinator`** (new, `internal`, `Core/Services`) holds the ordered write algorithm below. It works through delegates (upload blob, save pointer, read pointer fresh, blob exists/last-modified, delete blob, store operations, log), so Core.Tests can inject failures and interleavings. `JobManager` wires the real implementations; the pointer read uses a **new** `ApplicationDbContext` each time.
- **`UploadJobPackageAsync(…, PackageVersionContext)`** (D4) calls the coordinator:
  1. Load the job and set `previousBlob = job.JobCodeFile`.
  2. Stamp and upload the new blob under the existing naming rule. If this throws, rethrow; nothing else has changed.
  3. Set `JobCodeFile` and save. **If this throws:** read the pointer fresh. If the read succeeds and the pointer is not `newBlob`, delete `newBlob` (best-effort). Otherwise keep `newBlob` and log `possible orphan {newBlob}`. Then rethrow.
  4. If `KeepPackageHistory` is false: delete `previousBlob` as today and return.
  5. Bookkeeping, best-effort (D14):
     - If `previousBlob` is non-empty, its blob exists, and no version row references it, add a `Baseline` row. Its `CreatedUtc` is the blob's `LastModified`.
     - Add the row for the new blob.
     - `PruneAsync(jobId, MaxPackageVersionsPerJob)` (D15).
  6. Each step writes a `JobLogs` entry (`Action = "PackageVersion"`).
- **`RevertJobPackageAsync`**:
  1. Validate the id.
  2. `GetAsync(jobId, versionId)`; if not found, throw `KeyNotFoundException`.
  3. If its blob is the current `JobCodeFile`, throw `InvalidOperationException("already current")`.
  4. Download the blob; if it is missing, throw `FileNotFoundException`.
  5. Call the upload overload with `Source = Revert`, `RevertedFromVersionId = versionId` and the version's original file name. Return the new blob name.
- **Pruning** (`PruneAsync`, D7 + D15):
  1. `current = ReadPointerFresh(jobId)`. If the read fails, skip pruning this time.
  2. `rows = ListAsync(jobId)` (newest first).
  3. `SelectForPruning(rows, current, max)`, which is pure: keep the row whose `BlobName == current` (if any) plus the newest other rows up to `max` in total; return the rest.
  4. For each returned row:
     - Re-read the pointer. If it equals the row's blob, or the read fails, skip the row.
     - Otherwise delete the blob if `ShouldDeleteBlob` is true, then delete the row.
     - A failure on one row is logged and the loop continues; it is retried on the next write.

### Web

- **Program.cs (Web) and JobCreatorTemplate Program.cs:** after constructing `JobManager`, set `KeepPackageHistory = config.GetValue("PackageHistory:Enabled", true)` and `MaxPackageVersionsPerJob = config.GetValue("PackageHistory:MaxVersionsPerJob", 20)` (D18). The Agent never writes packages and keeps the defaults.
- **`JobService.UpdateJobAsync`:** after `_dbContext.Jobs.Update(job)`, set `_dbContext.Entry(job).Property(j => j.JobCodeFile).IsModified = false` (D16). Community import's `job.JobCodeFile = blobName` before `UpdateJobAsync` ([CommunityImportService.cs#L152-L153](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs#L152)) then only updates the tracked copy; the database already holds that value from the upload.
- **`CodeChangeLogService`:**
  - `GetCurrentUserAsync` becomes `public virtual`, so the test fake can override it.
  - `GetChangeHistoryAsync` gains `packageVersions` and `currentPackageBlob` parameters. It queries snapshots in **its own** `try`, adding `ChangeType ne 'Load'` to the filter. A failure there, including a 404 because `CodeChangeSnapshots` doesn't exist yet on a fresh install, is logged and treated as "no snapshots". It then always merges the mapped versions before the sort and skip/take.
  - `GetChangeCountAsync` gains `packageVersionCount`, excludes `Load`, and returns `snapshotCount + packageVersionCount` even if the snapshot count fails (that part counts as 0).
  - The de-dup in `WriteSnapshotAsync` enumerates the job+file rows (`RowKey`, `ContentHash`) and compares against the hash of the **max** RowKey, via the pure `FindNewestHash`.
- **`JobCodeChangeLog`:** add `PackageVersionId`, `PackageSizeBytes`, `IsCurrentPackage` and `IsPackageVersion => !string.IsNullOrEmpty(PackageVersionId)`. Version rows have `HasSnapshot = false`, so View/Restore stay hidden.
- **`JobDetailsDialog`:**
  - Every package write passes a `PackageVersionContext` built from `CodeChangeLog.GetCurrentUserAsync()`: Upload `Upload`, Save & Compile `EditorSave`, Run Job Now with code `EditorRun`.
  - Remove the `LogPackageEventAsync` call at L1212 and the `Load` log at L1904.
  - A new helper `RefreshHistoryAsync(reset)` loads `JobManager.GetPackageVersionsAsync(JobId)` once per refresh and passes the list to `GetChangeHistoryAsync`/`GetChangeCountAsync`. It replaces the four count/load sites.
  - History card: for `IsPackageVersion`, show a **Current** badge when `IsCurrentPackage`, **Download** (Admin), and **Revert** (Admin, not current).
  - New `isRevertingPackage` flag and the shared guard `IsPackageMutationBusy` (D17). The mode bar uses `Disabled="@IsPackageMutationBusy"`. The Upload input, Save & Compile, Run Job Now and the version buttons are disabled by it. `UploadCodeFile`, `SaveAndCompileCode`, `RunJobWithCode` and `RevertPackageVersion` return early when it is true.
  - New badge styles; display names are in [Contracts](#contracts).
- **`WebNuGetPackageService`:** `UploadPackageAsync` and `CreateAndUploadPackageAsync` gain an optional `PackageVersionContext? version = null` (no method-group use exists, so an optional parameter is safe) and call the overload with `version ?? new(PackageVersionSources.Upload)`.
- **`CommunityImportService`:**
  - The delegate becomes `Func<int, Stream, string, PackageVersionContext, Task<string>>`.
  - The public constructor binds the 4-argument overload.
  - `ImportAsync` builds the context (`CommunityImport`, user from `GetCurrentUserAsync`, note `Imported community package {id} v{version}`).
  - Remove `SafeLogPackageEventAsync` and its call.
- **`JobPackageController`:** add `DownloadPackageVersion` (route below).
- **Local job template** (`Home.razor#L668`): call the overload with `new PackageVersionContext(PackageVersionSources.DesignerUpload)`.
- **`JobManager.UpdateJobCodeFileAsync`:** `[Obsolete("Use UploadJobPackageAsync; direct pointer writes break package version pruning.")]`; the body throws `NotSupportedException` (D16).

---

## Contracts

### Core types (new file `src/BlazorDataOrchestrator.Core/Services/JobPackageVersionStore.cs`)

```csharp
namespace BlazorDataOrchestrator.Core.Services;

public static class PackageVersionSources
{
    public const string Upload = "Upload";
    public const string EditorSave = "EditorSave";
    public const string EditorRun = "EditorRun";
    public const string CommunityImport = "CommunityImport";
    public const string DesignerUpload = "DesignerUpload";
    public const string Revert = "Revert";
    public const string Baseline = "Baseline";
}

public sealed record PackageVersionContext(
    string Source,
    string? UserId = null,
    string? UserName = null,
    string? Note = null,                 // stored truncated to 1000 chars
    string? RevertedFromVersionId = null);

public sealed record JobPackageVersion(
    int JobId,
    string VersionId,                    // RowKey, see NewVersionId
    string BlobName,
    string OriginalFileName,
    string Source,
    long? SizeBytes,
    string? UserId,
    string? UserName,
    string? Note,
    string? RevertedFromVersionId,
    DateTime CreatedUtc);

public sealed record PackageVersionDownload(JobPackageVersion Version, Stream Content);

public sealed class JobPackageVersionStore
{
    public const string TableName = "JobPackageVersions";
    public JobPackageVersionStore(TableServiceClient tables, BlobContainerClient packages);

    public static string NewVersionId(DateTime createdUtc);        // "{(DateTime.MaxValue.Ticks - createdUtc.Ticks):D19}_{Guid.NewGuid():N}"
    public static bool IsValidVersionId(string? versionId);        // ^\d{19}_[0-9a-f]{32}$
    public static IReadOnlyList<JobPackageVersion> SelectForPruning(
        IReadOnlyList<JobPackageVersion> newestFirst, string? currentBlobName, int maxVersions);   // rows to delete; kept rows = current + newest others, total <= max
    public static bool ShouldDeleteBlob(JobPackageVersion pruned, IEnumerable<JobPackageVersion> kept, string? currentBlobName);
        // false when the blob is the current package or a kept row references the same BlobName

    public Task AddAsync(JobPackageVersion version, CancellationToken ct = default);
    public Task<IReadOnlyList<JobPackageVersion>> ListAsync(int jobId, CancellationToken ct = default);   // newest first
    public Task<JobPackageVersion?> GetAsync(int jobId, string versionId, CancellationToken ct = default);
    public Task<bool> ExistsForBlobAsync(int jobId, string blobName, CancellationToken ct = default);
    public Task DeleteRowAsync(int jobId, string versionId, CancellationToken ct = default);
}

// Same folder, internal: the ordered write and prune algorithm, testable with fakes.
internal sealed class PackageWriteCoordinator
{
    internal PackageWriteCoordinator(
        Func<string, Stream, CancellationToken, Task> uploadBlob,                 // blobName, stamped content
        Func<int, string, CancellationToken, Task> savePointer,                    // jobId, blobName (throws on failure)
        Func<int, CancellationToken, Task<string?>> readPointerFresh,              // new DbContext per call
        Func<string, CancellationToken, Task<DateTimeOffset?>> getBlobLastModified, // null = blob missing
        Func<string, CancellationToken, Task> deleteBlob,
        JobPackageVersionStore? store,                                              // null = no versioning
        Func<string, string, Task> log);                                            // level, message

    internal Task<string> WriteAsync(int jobId, string? previousBlob, string newBlob, Stream stamped,
        string originalFileName, long? sizeBytes, PackageVersionContext context,
        bool keepHistory, int maxVersions, CancellationToken ct = default);
    internal Task<int> PruneAsync(int jobId, int maxVersions, CancellationToken ct = default);
}
```

### `JobManager` additions

```csharp
public bool KeepPackageHistory { get; set; } = true;
public int MaxPackageVersionsPerJob { get; set; } = 20;   // <= 0 keeps all

public Task<string> UploadJobPackageAsync(int jobId, Stream fileStream, string fileName);                     // existing; delegates with Source = Upload
public Task<string> UploadJobPackageAsync(int jobId, Stream fileStream, string fileName, PackageVersionContext version);
public Task<IReadOnlyList<JobPackageVersion>> GetPackageVersionsAsync(int jobId, CancellationToken ct = default);   // empty when no store
public Task<PackageVersionDownload?> DownloadPackageVersionAsync(int jobId, string versionId, CancellationToken ct = default); // null: invalid id, no row, or blob missing
public Task<string> RevertJobPackageAsync(int jobId, string versionId, PackageVersionContext version, CancellationToken ct = default);
// Revert throws: ArgumentException (invalid id), KeyNotFoundException (no row),
// InvalidOperationException (already current), FileNotFoundException (blob missing).
```

### Table `JobPackageVersions` (Azure Table, created on first write)

| Property | Type | Example |
|----------|------|---------|
| `PartitionKey` | string | `"42"` (job id) |
| `RowKey` | string | `"2517489160133000000_3f2a…"` (`NewVersionId`) |
| `BlobName` | string | `"42_<guid>_20261217093000.nupkg"` |
| `OriginalFileName` | string | `"FYExchange.1.0.0.nupkg"` |
| `Source` | string | `"Upload"` |
| `SizeBytes` | long? | `48211` |
| `UserId` / `UserName` | string? | `"<user-id>"` / `"<user-name>"` |
| `Note` | string? | `"Uploaded FYExchange.1.0.0.nupkg (47.08 KB)"` |
| `RevertedFromVersionId` | string? | `null` |
| `CreatedUtc` | DateTime | `2026-12-17T09:30:00Z` |

### Configuration (Web `appsettings` / environment)

| Key | Type | Default | Meaning |
|-----|------|---------|---------|
| `PackageHistory:Enabled` | bool | `true` | `false` = today's behavior: delete previous blob, no versions |
| `PackageHistory:MaxVersionsPerJob` | int | `20` | Versions kept per job, current always kept; `<= 0` keeps all |

Existing keys still apply to file snapshots: `CodeChangeLogging:Enabled`, `:MaxSnapshotSizeBytes`, `:DeduplicateSnapshots` ([CodeChangeLogService.cs#L388-L395](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs#L388)).

### HTTP

```
GET /api/job-package/{jobId:int}/versions/{versionId}/download      [Authorize(Roles = "Admin")]

200  application/octet-stream
     Content-Disposition: attachment; filename="<SafeJobName>_<CreatedUtc:yyyyMMdd_HHmmss><ext of BlobName>"
400  { "error": "Invalid version id" }
404  { "error": "Version not found" }   |   { "error": "Package for this version is no longer in storage" }
500  { "error": "An error occurred while downloading the package" }
```

### Web changes to existing signatures

```csharp
// CodeChangeLogService
public virtual Task<(string userId, string userName)> GetCurrentUserAsync();          // was private
public Task<List<JobCodeChangeLog>> GetChangeHistoryAsync(int jobId, int? take = 20, int? skip = 0,
    IReadOnlyList<JobPackageVersion>? packageVersions = null, string? currentPackageBlob = null);
public Task<int> GetChangeCountAsync(int jobId, int packageVersionCount = 0);
internal static JobCodeChangeLog MapPackageVersion(JobPackageVersion version, string? currentPackageBlob);
internal static string? FindNewestHash(IEnumerable<(string RowKey, string? ContentHash)> rows);

// WebNuGetPackageService
public Task<string> UploadPackageAsync(int jobId, MemoryStream packageStream, string fileName, PackageVersionContext? version = null);
public Task<string> CreateAndUploadPackageAsync(int jobId, JobCodeModel codeModel, PackageVersionContext? version = null);
```

### History display names (badge text)

| Source | Badge text | Badge style |
|--------|-----------|-------------|
| `Upload` | Upload | Success (unchanged from today) |
| `EditorSave` | Save & Compile | Success |
| `EditorRun` | Run with code | Success |
| `CommunityImport` | Community import | Info (unchanged from today) |
| `DesignerUpload` | Designer upload | Info |
| `Revert` | Revert | Warning |
| `Baseline` | Baseline | Light |

Version row: badge, **Current** badge if current, `OriginalFileName`, `Note`, `UserName — CreatedUtc UTC`, size. Buttons: **Download** (Admin), **Revert** (Admin, not current).

---

## Flows

### Flow 1 — Any package write (upload, save, import, template, revert)

```mermaid
sequenceDiagram
    autonumber
    participant C as Caller
    participant M as JobManager
    participant B as Blob jobs
    participant S as SQL Job
    participant V as Table JobPackageVersions
    C->>M: UploadJobPackageAsync with context
    M->>B: Stamp and upload new blob
    alt Upload fails
        B-->>M: Exception
        M-->>C: Rethrow, job unchanged
    else Uploaded
        M->>S: Set JobCodeFile, save
        alt Save throws
            M->>S: Read pointer with a fresh context
            alt Read OK and pointer is not the new blob
                M->>B: Delete new blob, best effort
            else Read failed or pointer is the new blob
                M->>M: Keep new blob, log possible orphan
            end
            M-->>C: Rethrow
        else Saved
            opt Previous blob exists and has no row
                M->>V: Add Baseline row
            end
            M->>V: Add version row
            M->>M: Prune, see Flow 5
            Note over M,V: Any bookkeeping failure is logged to JobLogs, the write still succeeds
            M-->>C: New blob name
        end
    end
```

### Flow 2 — Revert from History

```mermaid
sequenceDiagram
    autonumber
    actor U as Admin
    participant D as JobDetailsDialog
    participant M as JobManager
    participant V as Table JobPackageVersions
    participant B as Blob jobs
    U->>D: Click Revert on a version
    D->>U: Confirm, next runs including queued ones use it, editor reloads
    alt Cancel
        U-->>D: Nothing changes
    else Confirm
        alt IsPackageMutationBusy
            D-->>U: Ignored, another package change is running
        else Idle
        D->>D: isRevertingPackage, disable mode bar, Save, Run and version buttons
        D->>M: RevertJobPackageAsync
        M->>V: Get row
        alt Invalid id, no row, already current, or blob missing
            M-->>D: Exception
            D-->>U: Error notification, job unchanged
        else Found
            M->>B: Download old blob
            M->>M: Flow 1 with Source Revert
            M-->>D: New blob name
            D->>D: Update JobCodeFile, ResetLoadedPackageState, RefreshHistoryAsync
            D-->>U: Reverted notification, new Revert row marked Current
        end
        end
    end
```

### Flow 3 — Download a version

```mermaid
flowchart TD
    A["Admin clicks Download"] --> B["downloadFileFromUrl to versions route"]
    B --> C{"Authenticated Admin?"}
    C -->|"No"| X1["401 or 403, error notification"]
    C -->|"Yes"| D{"IsValidVersionId?"}
    D -->|"No"| X2["400, error notification"]
    D -->|"Yes"| E{"Row exists for this job?"}
    E -->|"No"| X3["404 Version not found"]
    E -->|"Yes"| F{"Blob exists?"}
    F -->|"No"| X4["404 no longer in storage"]
    F -->|"Yes"| G["200 file download"]
```

### Flow 4 — History list load

```mermaid
flowchart TD
    A["Open History or Load More"] --> B["JobManager.GetPackageVersionsAsync"]
    B -->|"Throws"| B1["Log, use empty list"]
    B --> C["CodeChangeLog.GetChangeHistoryAsync with versions"]
    B1 --> C
    C --> D["Query snapshots, exclude Load"]
    D -->|"Throws, including table not found"| D1["Log, treat as no snapshots"]
    D --> E["Map versions, mark Current"]
    D1 --> E
    E --> F["Merge, sort newest first, skip and take"]
    F --> G["Render cards"]
```

### Flow 5 — Prune

```mermaid
flowchart TD
    A["PruneAsync"] --> B["Read pointer fresh from SQL"]
    B -->|"Read fails"| Z["Skip pruning this time"]
    B --> C["List rows newest first"]
    C -->|"List fails"| Z
    C --> D["SelectForPruning: keep current plus newest, total max"]
    D --> E{"Next pruned row?"}
    E -->|"None"| Y["Done"]
    E -->|"Row"| F["Re-read pointer"]
    F -->|"Fails or equals row blob"| E
    F --> G{"ShouldDeleteBlob?"}
    G -->|"No"| H["Delete row only"]
    G -->|"Yes"| I["Delete blob, then row"]
    I -->|"Error"| J["Log, keep row for next time"]
    H --> E
    I --> E
    J --> E
```

---

## File-by-file changes

| File | New/Modified | Change |
|------|--------------|--------|
| `src/BlazorDataOrchestrator.Core/Services/JobPackageVersionStore.cs` | New | Types and store in [Contracts](#contracts) |
| `src/BlazorDataOrchestrator.Core/Services/PackageWriteCoordinator.cs` | New | Internal write and prune algorithm (D4, D15) |
| [JobManager.cs](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1053) | Modified | Properties; store and coordinator creation in both public constructors; 4-argument upload overload via the coordinator; 3-argument method delegates to it; `GetPackageVersionsAsync`, `DownloadPackageVersionAsync`, `RevertJobPackageAsync`; `UpdateJobCodeFileAsync` obsolete + throws |
| [JobService.cs](../src/BlazorOrchestrator.Web/Services/JobService.cs#L71) | Modified | `UpdateJobAsync` never writes `JobCodeFile` (D16) |
| [Web Program.cs](../src/BlazorOrchestrator.Web/Program.cs#L261) | Modified | Set `KeepPackageHistory` and `MaxPackageVersionsPerJob` from configuration |
| [JobCreatorTemplate Program.cs](../src/BlazorDataOrchestrator.JobCreatorTemplate/Program.cs#L85) | Modified | Same two settings from the template's configuration (D18) |
| [JobPackageController.cs](../src/BlazorOrchestrator.Web/Controllers/JobPackageController.cs) | Modified | `DownloadPackageVersion` action; share the file-name sanitiser with `DownloadPackage` |
| [CodeChangeLogService.cs](../src/BlazorOrchestrator.Web/Services/CodeChangeLogService.cs) | Modified | Public virtual `GetCurrentUserAsync`; merge + `Load` filter in list/count; `MapPackageVersion`; `FindNewestHash` de-dup fix |
| [JobCodeChangeLog.cs](../src/BlazorOrchestrator.Web/Data/JobCodeChangeLog.cs) | Modified | `PackageVersionId`, `PackageSizeBytes`, `IsCurrentPackage`, `IsPackageVersion` |
| [JobDetailsDialog.razor](../src/BlazorOrchestrator.Web/Components/Pages/Dialogs/JobDetailsDialog.razor) | Modified | Contexts on all package writes; remove L1212 package-event and L1904 `Load` logs; `RefreshHistoryAsync`; version card UI; `DownloadPackageVersion`, `RevertPackageVersion`; `isRevertingPackage` + `IsPackageMutationBusy` guard in markup and handlers; badge map |
| [WebNuGetPackageService.cs](../src/BlazorOrchestrator.Web/Services/WebNuGetPackageService.cs#L138) | Modified | Optional `PackageVersionContext` on `UploadPackageAsync` / `CreateAndUploadPackageAsync` |
| [CommunityImportService.cs](../src/BlazorOrchestrator.Web/Services/Community/CommunityImportService.cs) | Modified | Delegate with context; build `CommunityImport` context; remove `SafeLogPackageEventAsync` |
| [JobCreatorTemplate Home.razor](../src/BlazorDataOrchestrator.JobCreatorTemplate/Components/Pages/Home.razor#L668) | Modified | Pass `DesignerUpload` context |
| `tests/BlazorDataOrchestrator.Core.Tests/JobPackageVersionStoreTests.cs` | New | Pure-logic tests |
| `tests/BlazorDataOrchestrator.Core.Tests/PackageWriteCoordinatorTests.cs` | New | Fault-injection and interleaving tests |
| `tests/BlazorOrchestrator.Web.Tests/JobServicePointerTests.cs` | New | `UpdateJobAsync` does not overwrite `JobCodeFile` |
| [CodeChangeLogServiceTests.cs](../tests/BlazorOrchestrator.Web.Tests/CodeChangeLogServiceTests.cs) | Modified | Mapping, merge, missing-table, `FindNewestHash`; update the source-contract test `UploadDialog_UsesExpectedUploadHistoryAndResetContract` ([#L113](../tests/BlazorOrchestrator.Web.Tests/CodeChangeLogServiceTests.cs#L113)) |
| [CommunityImportServiceTests.cs](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs) | Modified | New delegate shape; assert `CommunityImport` context; remove package-event assertions |
| [wiki-content/Online.md](../wiki-content/Online.md#L35) | Modified | Upload row and History description: versions, Download, Revert, retention |

---

## Security and privacy

| Topic | Handling |
|-------|----------|
| Authorization | Download route is under the controller's `[Authorize(Roles = "Admin")]`. Dialog buttons render only when `IsAdmin` and call `EnsureAdmin()`. `RevertJobPackageAsync` is reachable only from the dialog |
| IDOR / path tampering | The client sends only `jobId` and `versionId`. The row is looked up with `PartitionKey = jobId`, so a version of job A can't be fetched as job B, and the blob name always comes from the row |
| OData filter injection | PartitionKey is built from `int`; RowKey is validated by `^\d{19}_[0-9a-f]{32}$` before any query |
| Secrets inside old packages | Reserved connection strings are blanked by `PackageAppSettingsStamper` on every upload ([JobManager.cs#L1092](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1092)), and the maintenance re-stamp rewrites retained versions too ([#L1199](../src/BlazorDataOrchestrator.Core/JobManager.cs#L1199)). Other `appsettings` values, such as API keys, stay in old versions after rotation, for up to `MaxVersionsPerJob` versions. Release note: rotate by uploading a new package and lowering retention if needed. See Open questions |
| Personal data | Version rows store user id and name, as `CodeChangeSnapshots` already does. The template stores no user |
| Storage cost / DoS | At most `MaxVersionsPerJob` blobs per job, each ≤ 100 MB on upload and ≤ 15 MB on import |

---

## Test plan

### Automated (xUnit v3)

| Test file | Cases |
|-----------|-------|
| `Core.Tests/JobPackageVersionStoreTests.cs` | `NewVersionId(t2)` sorts before `NewVersionId(t1)` (ordinal) when `t2 > t1`; the format matches the regex. `IsValidVersionId`: valid id; `null`; `""`; 18 digits; upper-case hex; `"../x"`; OData quote `"'"` → false. `SelectForPruning`: 5 rows, max 3, current is row 5 → keeps current + rows 1–2, prunes rows 3–4 (**kept total == 3**); current is row 1 → prunes 4–5; current not in any row → keeps 1–3; max 1 → keeps only current; max 0 → prunes nothing; max ≥ count → prunes nothing. `ShouldDeleteBlob`: pruned row whose `BlobName` is also on a kept row → false; equal to current → false; otherwise true |
| `Core.Tests/PackageWriteCoordinatorTests.cs` (fake delegates, in-memory store fake via an internal seam) | Blob upload throws → no pointer save, no delete, exception surfaces. Pointer save throws and fresh read returns the **old** blob → new blob deleted. Save throws but fresh read returns the **new** blob (commit succeeded, ack lost) → new blob kept, orphan **not** logged, exception surfaces. Save throws and fresh read also throws → new blob kept, "possible orphan" logged. Store `AddAsync` throws → write still returns the new blob; warning logged. **Interleaving, retention 1:** writer A saves pointer A1; writer B saves B1 and adds its row; A then adds its row and prunes → B1 (current by fresh read) survives and A1 is pruned. Pointer changes between prune start and a delete → that row is skipped. `keepHistory = false` → previous blob deleted, no row |
| `Web.Tests/JobServicePointerTests.cs` (EF InMemory) | Load a job in context A (`JobCodeFile = "old"`); context B sets `"new"`; context A changes `JobName` and calls `UpdateJobAsync` → the database still has `"new"` and the new name |
| `Web.Tests/CodeChangeLogServiceTests.cs` | `MapPackageVersion`: `HasSnapshot == false`, `IsPackageVersion`, `IsCurrentPackage` true only for the current blob, `ChangeType == Source`. Merge: versions and snapshots interleave by date; skip/take span both. With the snapshot query failing (fake throws 404), versions are still returned and counted. `FindNewestHash`: rows in ascending RowKey order return the last hash; empty → `null`. **Source-contract test** updated: expects `Disabled="@IsPackageMutationBusy"`, `PackageVersionSources.Upload` and `PackageVersionSources.EditorSave` in the dialog, no `CodeChangeLogService.ChangeTypeUpload`, and the existing `"Upload" => BadgeStyle.Success` / `"CommunityImport" => BadgeStyle.Info` lines |
| `Web.Tests/CommunityImportServiceTests.cs` | Upload delegate receives `Source == CommunityImport` and the fake user (override `GetCurrentUserAsync` in the existing fake at [#L242](../tests/BlazorOrchestrator.Web.Tests/CommunityImportServiceTests.cs#L242)); import result unchanged |

Run: `dotnet test tests/BlazorDataOrchestrator.Core.Tests` and `dotnet test tests/BlazorOrchestrator.Web.Tests`. `TemplateZipTests` confirm the template change still packages.

Real table and blob calls are covered by the manual list below, against Azurite (`aspire run`) and once against Azure.

### Manual (`aspire run`; inspect storage with Azure Storage Explorer pointed at the local emulator)

| # | Scenario | Expected |
|---|----------|----------|
| M1 | Existing job with a package: Upload a new `.nupkg` | History shows **Upload** (Current) and **Baseline** (the previous package). Both blobs exist |
| M2 | Save & Compile from the Editor | New **Save & Compile** row is Current; the previous row loses Current |
| M3 | Run Job Now with editor code | **Run with code** row; the run uses the new package |
| M4 | Download on a non-current version | `.nupkg` file named `<Job>_<yyyyMMdd_HHmmss>.nupkg`; opens as a zip with the old `main.cs` |
| M5 | Revert to the Baseline | Confirm text shown; new **Revert** row is Current; the Editor shows the old code; Run Now executes the old code. Unzip the downloaded Baseline and the downloaded Revert: same file list, same `main.cs` bytes, appsettings with equal JSON values (bytes may differ, D5) |
| M6 | Revert while a run is queued (Agent stopped) then start the Agent | The queued run uses the reverted package |
| M7 | Set `PackageHistory:MaxVersionsPerJob=3`, make 5 writes, then revert to the oldest remaining version twice | Never more than 3 rows; pruned blobs deleted; the current blob always exists |
| M8 | Delete a version's blob in Storage Explorer, then Download and Revert on it | "no longer in storage" notification for both; job unchanged |
| M9 | Open Edit Job in two browsers. Revert in browser 1 with retention 1. In browser 2, change only the job name and **Save** | The job still runs the reverted package; Upload panel in a fresh dialog shows the reverted blob name |
| M9a | Start Save & Compile on a large job and, while it is compiling, try to open History and Revert | Mode bar and Revert are disabled until Save & Compile finishes |
| M10 | `PackageHistory:Enabled=false`, upload | Previous blob deleted (today's behavior); no version row |
| M11 | Open the Editor 3 times without changes | No new History rows; existing `Load` rows no longer listed; count drops accordingly |
| M12 | Edit `main.cs` with the same content as the newest snapshot, then save | No duplicate snapshot (de-dup compares newest) |
| M13 | `ViewOnly` user opens History | Version rows visible, no Download/Revert; calling the versions URL directly returns 403 |
| M14 | Community import | **Community import** row with the importing user |
| M15 | Local job template with `PackageHistory:MaxVersionsPerJob=2` in its `appsettings`: upload to the platform 3 times | **Designer upload** rows; at most 2 rows |
| M16 | Request the versions URL with job B's id and job A's version id | 404 |
| M17 | Fresh storage with no `CodeChangeSnapshots` table: upload a package, open History | The version row is listed and counted |

---

## Risks and mitigations

| Risk | Likelihood | Mitigation |
|------|-----------|------------|
| Storage growth | Medium | Retention default 20; kill switch D13; packages are usually small **(assumed)** |
| Old clients (not-rebuilt job template copies, an older Web replica during a rolling deploy) still delete the previous blob | Medium | That version's Download/Revert fails with a clear 404 or notification (M8). Template copies pick up the change on rebuild because they use a `ProjectReference` to Core ([FYExchange.csproj#L47](../src/FYExchange/BlazorDataOrchestrator.FYExchange/BlazorDataOrchestrator.FYExchange.csproj#L47)) |
| Version row write fails after the blob and SQL succeed: the blob is kept but unlisted and never pruned | Low | Logged to `JobLogs` with the blob name. Ops can delete it; see Open questions for a sweeper |
| Revert affects queued runs | Certain, intended | Stated in the confirm dialog (M6) |
| Two admins write concurrently | Low | Last writer wins on `JobCodeFile` (as today); both versions recorded; prune protects the blob the **fresh** pointer read returns (D15), covered by the retention-1 interleaving test |
| A future code path writes `JobCodeFile` directly and breaks invariant I1 | Medium | D16 closes today's two writers; the `[Obsolete]` message and an XML-doc note on `Job.JobCodeFile` explain the rule |
| Save commits but its acknowledgement fails | Low | Pointer re-read before deleting the new blob (D4); at worst an orphan blob |
| Prune races a revert of the version being pruned | Low | Revert fails with "no longer in storage"; the user retries with another version |
| Hiding old `Load` rows hides something someone wanted | Low | They contain the package's `main.cs` at open time, which is now available as a full package version. Can be shown again by removing the filter |
| Revert output is not byte-identical to the old version | Certain, accepted | Stamper rewrites appsettings entries ([PackageAppSettingsStamper.cs#L67-L78](../src/BlazorDataOrchestrator.Core/Services/PackageAppSettingsStamper.cs#L67)); semantic equality is checked in M5 |
| Template and Web use different retention settings | Low | D18; documented in the release note |
| `CommunityImportServiceTests` and `CodeChangeLogServiceTests` (including the source-contract test) break on signature or text changes | Certain | Updated in the PR that makes the change (T4 and T6) |

---

## Implementation tasks

Ordered; each is one PR. T7 is independent and can go first. T2 must merge before T3 enables pruning.

- [x] **T1 — Core version store (no behavior change).** Add `JobPackageVersionStore.cs` with types, `NewVersionId`, `IsValidVersionId`, `SelectForPruning`, `ShouldDeleteBlob` and the table methods; add `JobPackageVersionStoreTests`.
  *Done when:* Core tests pass; nothing calls the store yet.
- [x] **T2 — Single pointer writer (D16).** `JobService.UpdateJobAsync` stops writing `JobCodeFile`; `UpdateJobCodeFileAsync` obsolete + throws; `JobServicePointerTests`.
  *Done when:* Web tests pass; editing job details in the dialog still saves name, queue, environment and groups.
- [x] **T3 — Core write path, read and revert.** `PackageWriteCoordinator` + tests; `KeepPackageHistory`/`MaxPackageVersionsPerJob`; 4-argument overload via the coordinator; 3-argument delegation; `GetPackageVersionsAsync`, `DownloadPackageVersionAsync`, `RevertJobPackageAsync`; config wiring in Web and template `Program.cs`.
  *Done when:* every `PackageWriteCoordinatorTests` case passes (upload failure, save failure with each pointer-read outcome, store failure, retention-1 interleaving, kill switch); existing tests pass; after an upload from the unchanged UI, Storage Explorer shows the Baseline and Upload rows and both blobs; M10 passes.
- [x] **T4 — Callers pass context.** Dialog upload / Save & Compile / Run with code; `WebNuGetPackageService`; `CommunityImportService` (+ tests); template `Home.razor`; remove `LogPackageEventAsync` calls; make `GetCurrentUserAsync` public virtual; update the source-contract test for the removed `ChangeTypeUpload` reference.
  *Done when:* Web tests pass (including `TemplateZipTests` and the source-contract test); version rows in storage carry the right `Source` and user for M1–M3, M14 and M15.
- [x] **T5 — Version download endpoint.**
  *Done when:* M4, M8 (download part) and M16 pass; the URL returns 403 for `ViewOnly`.
- [x] **T6 — History UI: list, download, revert, mutation guard.** `JobCodeChangeLog` fields; `MapPackageVersion` + independent merge; `RefreshHistoryAsync`; card UI, badges; `isRevertingPackage` + `IsPackageMutationBusy` in markup and handlers; Revert flow; `CodeChangeLogServiceTests` additions and source-contract test update.
  *Done when:* M1–M9a, M13 and M17 pass.
- [x] **T7 — History noise.** Remove the `Load` log; filter `Load` in list and count; `FindNewestHash` de-dup fix + tests.
  *Done when:* M11 and M12 pass.
- [x] **T8 — Docs and release note.** Update [Online.md](../wiki-content/Online.md#L35). Release note covers retention per writer, the kill switch, secret rotation, hidden `Load` rows, and that the job dialog's Save no longer changes the package.
  *Done when:* reviewed and merged.

---

## Acceptance criteria

1. After any package write (upload, Save & Compile, Run with code, Community import, template upload), History shows a new version row marked **Current**, with source, user (when known), time, file name and size.
2. Admins can download any listed version as a `.nupkg` whose content equals what was stored.
3. Admins can revert to any non-current version in one confirm. The job's next run uses it, and a **Revert** row becomes Current. Its content is semantically equal to the chosen version: same files, and appsettings with the same values.
4. After any write or prune finishes, no more than `PackageHistory:MaxVersionsPerJob` version rows exist per job (as configured for the writer that ran it), and the blob `Job.JobCodeFile` points to always exists, including under concurrent writes.
5. The package in place at deploy time becomes a **Baseline** version on the first write after deploy.
6. A failed upload or SQL save leaves the job pointing at a blob that exists.
7. Saving job details (name, queue, schedule fields) never changes `JobCodeFile`.
8. While an upload, Save & Compile, Run with code or revert is running, the other three cannot start.
9. Opening the Editor adds no History rows, and old `Load` rows are not listed.
10. `ViewOnly` users can see versions but cannot download or revert (UI and HTTP).
11. With `PackageHistory:Enabled=false`, behavior matches today's.
12. All Core and Web tests pass.

---

## Open questions

1. **Job deletion:** should deleting a job also delete its versions and blobs (and the current blob, which is orphaned today)?
2. **Orphan sweeper:** add a periodic sweep for blobs in `jobs` with no version row and not referenced by any `Job.JobCodeFile`?
3. **Secret rotation:** add an Admin "Purge old versions" action for after a credential leak, or is lowering retention enough?
4. **Old `Load` rows:** hide them (this plan) or delete them from `CodeChangeSnapshots` with a one-off cleanup?
5. **Retention default:** is 20 right for the largest jobs' package sizes?
6. **Installation-wide settings:** should `PackageHistory:*` move to a shared settings store so the template and Web can't disagree (D18)?
