namespace BlazorDataOrchestrator.Core.Services;

internal sealed class PackageWriteCoordinator
{
    private readonly Func<string, Stream, CancellationToken, Task> _uploadBlob;
    private readonly Func<int, string, CancellationToken, Task> _savePointer;
    private readonly Func<int, CancellationToken, Task<string?>> _readPointerFresh;
    private readonly Func<string, CancellationToken, Task<DateTimeOffset?>> _getBlobLastModified;
    private readonly Func<string, CancellationToken, Task> _deleteBlob;
    private readonly IJobPackageVersionStore? _store;
    private readonly Func<string, string, Task> _log;

    internal PackageWriteCoordinator(
        Func<string, Stream, CancellationToken, Task> uploadBlob,
        Func<int, string, CancellationToken, Task> savePointer,
        Func<int, CancellationToken, Task<string?>> readPointerFresh,
        Func<string, CancellationToken, Task<DateTimeOffset?>> getBlobLastModified,
        Func<string, CancellationToken, Task> deleteBlob,
        JobPackageVersionStore? store,
        Func<string, string, Task> log)
        : this(
            uploadBlob,
            savePointer,
            readPointerFresh,
            getBlobLastModified,
            deleteBlob,
            (IJobPackageVersionStore?)store,
            log)
    {
    }

    private PackageWriteCoordinator(
        Func<string, Stream, CancellationToken, Task> uploadBlob,
        Func<int, string, CancellationToken, Task> savePointer,
        Func<int, CancellationToken, Task<string?>> readPointerFresh,
        Func<string, CancellationToken, Task<DateTimeOffset?>> getBlobLastModified,
        Func<string, CancellationToken, Task> deleteBlob,
        IJobPackageVersionStore? store,
        Func<string, string, Task> log)
    {
        _uploadBlob = uploadBlob ?? throw new ArgumentNullException(nameof(uploadBlob));
        _savePointer = savePointer ?? throw new ArgumentNullException(nameof(savePointer));
        _readPointerFresh = readPointerFresh ?? throw new ArgumentNullException(nameof(readPointerFresh));
        _getBlobLastModified = getBlobLastModified ?? throw new ArgumentNullException(nameof(getBlobLastModified));
        _deleteBlob = deleteBlob ?? throw new ArgumentNullException(nameof(deleteBlob));
        _store = store;
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    internal static PackageWriteCoordinator CreateForTesting(
        Func<string, Stream, CancellationToken, Task> uploadBlob,
        Func<int, string, CancellationToken, Task> savePointer,
        Func<int, CancellationToken, Task<string?>> readPointerFresh,
        Func<string, CancellationToken, Task<DateTimeOffset?>> getBlobLastModified,
        Func<string, CancellationToken, Task> deleteBlob,
        IJobPackageVersionStore? store,
        Func<string, string, Task> log) =>
        new(
            uploadBlob,
            savePointer,
            readPointerFresh,
            getBlobLastModified,
            deleteBlob,
            store,
            log);

    internal async Task<string> WriteAsync(
        int jobId,
        string? previousBlob,
        string newBlob,
        Stream stamped,
        string originalFileName,
        long? sizeBytes,
        PackageVersionContext context,
        bool keepHistory,
        int maxVersions,
        CancellationToken ct = default)
    {
        await _uploadBlob(newBlob, stamped, ct);
        await LogBestEffortAsync("Info", $"Uploaded package blob {newBlob}");

        try
        {
            await _savePointer(jobId, newBlob, ct);
        }
        catch (Exception saveException)
        {
            string? freshPointer;
            try
            {
                freshPointer = await _readPointerFresh(jobId, ct);
            }
            catch (Exception readException)
            {
                await LogBestEffortAsync(
                    "Warning",
                    $"Could not confirm package pointer after save failure; possible orphan {newBlob}: {readException.Message}");
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveException).Throw();
                throw;
            }

            if (!string.Equals(freshPointer, newBlob, StringComparison.Ordinal))
            {
                try
                {
                    await _deleteBlob(newBlob, ct);
                    await LogBestEffortAsync("Warning", $"Deleted uncommitted package blob {newBlob}");
                }
                catch (Exception deleteException)
                {
                    await LogBestEffortAsync(
                        "Warning",
                        $"Failed to delete uncommitted package blob {newBlob}: {deleteException.Message}; possible orphan {newBlob}");
                }
            }

            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveException).Throw();
            throw;
        }

        await LogBestEffortAsync("Info", $"Saved package pointer for {newBlob}");

        if (!keepHistory || _store is null)
        {
            if (!string.IsNullOrEmpty(previousBlob) &&
                !string.Equals(previousBlob, newBlob, StringComparison.Ordinal))
            {
                try
                {
                    await _deleteBlob(previousBlob, ct);
                    await LogBestEffortAsync("Info", $"Deleted previous package blob {previousBlob}");
                }
                catch (Exception ex)
                {
                    await LogBestEffortAsync(
                        "Warning",
                        $"Failed to delete previous package blob {previousBlob}: {ex.Message}");
                }
            }

            return newBlob;
        }

        await AddBaselineBestEffortAsync(jobId, previousBlob, newBlob, ct);
        await AddVersionBestEffortAsync(
            jobId,
            new JobPackageVersion(
                jobId,
                JobPackageVersionStore.NewVersionId(DateTime.UtcNow),
                newBlob,
                originalFileName,
                context.Source,
                sizeBytes,
                context.UserId,
                context.UserName,
                context.Note,
                context.RevertedFromVersionId,
                DateTime.UtcNow),
            ct);

        await PruneAsync(jobId, maxVersions, ct);
        return newBlob;
    }

    internal async Task<int> PruneAsync(
        int jobId,
        int maxVersions,
        CancellationToken ct = default)
    {
        if (_store is null || maxVersions <= 0)
        {
            return 0;
        }

        string? current;
        try
        {
            current = await _readPointerFresh(jobId, ct);
        }
        catch (Exception ex)
        {
            await LogBestEffortAsync("Warning", $"Skipped package pruning for Job {jobId}: {ex.Message}");
            return 0;
        }

        IReadOnlyList<JobPackageVersion> rows;
        try
        {
            rows = await _store.ListAsync(jobId, ct);
        }
        catch (Exception ex)
        {
            await LogBestEffortAsync("Warning", $"Failed to list package versions for Job {jobId}: {ex.Message}");
            return 0;
        }

        var pruned = JobPackageVersionStore.SelectForPruning(rows, current, maxVersions);
        if (pruned.Count == 0)
        {
            return 0;
        }

        var kept = rows.Except(pruned).ToList();
        var deletedRows = 0;
        foreach (var version in pruned)
        {
            try
            {
                var freshCurrent = await _readPointerFresh(jobId, ct);
                if (string.Equals(freshCurrent, version.BlobName, StringComparison.Ordinal))
                {
                    await LogBestEffortAsync(
                        "Info",
                        $"Skipped pruning current package version {version.VersionId}");
                    continue;
                }

                if (JobPackageVersionStore.ShouldDeleteBlob(version, kept, freshCurrent))
                {
                    await _deleteBlob(version.BlobName, ct);
                }

                await _store.DeleteRowAsync(jobId, version.VersionId, ct);
                deletedRows++;
            }
            catch (Exception ex)
            {
                await LogBestEffortAsync(
                    "Warning",
                    $"Failed to prune package version {version.VersionId}; it will be retried: {ex.Message}");
            }
        }

        if (deletedRows > 0)
        {
            await LogBestEffortAsync(
                "Info",
                $"Pruned {deletedRows} package version(s) for Job {jobId}");
        }

        return deletedRows;
    }

    private async Task AddBaselineBestEffortAsync(
        int jobId,
        string? previousBlob,
        string newBlob,
        CancellationToken ct)
    {
        if (_store is null ||
            string.IsNullOrEmpty(previousBlob) ||
            string.Equals(previousBlob, newBlob, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            var lastModified = await _getBlobLastModified(previousBlob, ct);
            if (lastModified is null || await _store.ExistsForBlobAsync(jobId, previousBlob, ct))
            {
                return;
            }

            var createdUtc = lastModified.Value.UtcDateTime;
            await AddVersionBestEffortAsync(
                jobId,
                new JobPackageVersion(
                    jobId,
                    JobPackageVersionStore.NewVersionId(createdUtc),
                    previousBlob,
                    previousBlob,
                    PackageVersionSources.Baseline,
                    null,
                    null,
                    null,
                    null,
                    null,
                    createdUtc),
                ct);
        }
        catch (Exception ex)
        {
            await LogBestEffortAsync(
                "Warning",
                $"Failed to record baseline package version for {previousBlob}: {ex.Message}");
        }
    }

    private async Task AddVersionBestEffortAsync(
        int jobId,
        JobPackageVersion version,
        CancellationToken ct)
    {
        if (_store is null)
        {
            return;
        }

        try
        {
            await _store.AddAsync(version, ct);
            await LogBestEffortAsync(
                "Info",
                $"Recorded {version.Source} package version {version.VersionId} for Job {jobId}");
        }
        catch (Exception ex)
        {
            await LogBestEffortAsync(
                "Warning",
                $"Failed to record {version.Source} package version for Job {jobId}: {ex.Message}");
        }
    }

    private async Task LogBestEffortAsync(string level, string message)
    {
        try
        {
            await _log(level, message);
        }
        catch
        {
        }
    }
}
