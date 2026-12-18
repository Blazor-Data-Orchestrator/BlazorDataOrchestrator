using BlazorDataOrchestrator.Core.Services;
using Xunit;

namespace BlazorDataOrchestrator.Core.Tests;

public class PackageWriteCoordinatorTests
{
    [Fact(DisplayName = "Upload failure leaves the pointer and blobs untouched")]
    public async Task WriteAsync_UploadFails_DoesNotSaveOrDelete()
    {
        var saves = 0;
        var deletes = new List<string>();
        var coordinator = CreateCoordinator(
            upload: (_, _, _) => throw new InvalidOperationException("upload failed"),
            save: (_, _, _) =>
            {
                saves++;
                return Task.CompletedTask;
            },
            delete: (blob, _) =>
            {
                deletes.Add(blob);
                return Task.CompletedTask;
            });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WriteAsync(coordinator));

        Assert.Equal("upload failed", exception.Message);
        Assert.Equal(0, saves);
        Assert.Empty(deletes);
    }

    [Fact(DisplayName = "Failed pointer save deletes the new blob when the old pointer is confirmed")]
    public async Task WriteAsync_SaveFailsAndFreshPointerIsOld_DeletesNewBlob()
    {
        var deletes = new List<string>();
        var coordinator = CreateCoordinator(
            save: (_, _, _) => throw new InvalidOperationException("save failed"),
            read: (_, _) => Task.FromResult<string?>("old.nupkg"),
            delete: (blob, _) =>
            {
                deletes.Add(blob);
                return Task.CompletedTask;
            });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WriteAsync(coordinator));

        Assert.Equal("save failed", exception.Message);
        Assert.Equal(["new.nupkg"], deletes);
    }

    [Fact(DisplayName = "Failed pointer acknowledgement keeps a newly committed blob")]
    public async Task WriteAsync_SaveFailsAndFreshPointerIsNew_KeepsNewBlob()
    {
        var deletes = new List<string>();
        var logs = new List<string>();
        var coordinator = CreateCoordinator(
            save: (_, _, _) => throw new InvalidOperationException("acknowledgement lost"),
            read: (_, _) => Task.FromResult<string?>("new.nupkg"),
            delete: (blob, _) =>
            {
                deletes.Add(blob);
                return Task.CompletedTask;
            },
            log: (_, message) =>
            {
                logs.Add(message);
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(coordinator));

        Assert.Empty(deletes);
        Assert.DoesNotContain(logs, message =>
            message.Contains("possible orphan", StringComparison.OrdinalIgnoreCase));
    }

    [Fact(DisplayName = "Failed save and pointer read keeps the blob and logs a possible orphan")]
    public async Task WriteAsync_SaveAndFreshPointerReadFail_KeepsAndLogsPossibleOrphan()
    {
        var deletes = new List<string>();
        var logs = new List<string>();
        var coordinator = CreateCoordinator(
            save: (_, _, _) => throw new InvalidOperationException("save failed"),
            read: (_, _) => throw new InvalidOperationException("read failed"),
            delete: (blob, _) =>
            {
                deletes.Add(blob);
                return Task.CompletedTask;
            },
            log: (_, message) =>
            {
                logs.Add(message);
                return Task.CompletedTask;
            });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WriteAsync(coordinator));

        Assert.Equal("save failed", exception.Message);
        Assert.Empty(deletes);
        Assert.Contains(logs, message =>
            message.Contains("possible orphan new.nupkg", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Version-store failure never fails a completed package write")]
    public async Task WriteAsync_StoreAddFails_ReturnsNewBlobAndLogsWarning()
    {
        var store = new InMemoryStore
        {
            AddException = new InvalidOperationException("table unavailable")
        };
        var logs = new List<(string Level, string Message)>();
        var coordinator = CreateCoordinator(
            store: store,
            read: (_, _) => Task.FromResult<string?>("new.nupkg"),
            log: (level, message) =>
            {
                logs.Add((level, message));
                return Task.CompletedTask;
            });

        var result = await WriteAsync(coordinator, previousBlob: null);

        Assert.Equal("new.nupkg", result);
        Assert.Contains(logs, entry =>
            entry.Level == "Warning" &&
            entry.Message.Contains("Failed to record Upload package version", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Retention one preserves the winning writer's current package")]
    public async Task WriteAsync_ConcurrentWritersWithRetentionOne_KeepsCurrentBlob()
    {
        var pointer = "old.nupkg";
        var firstSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new InMemoryStore();
        var deleted = new List<string>();

        var coordinator = CreateCoordinator(
            store: store,
            save: async (_, blob, ct) =>
            {
                pointer = blob;
                if (blob == "a.nupkg")
                {
                    firstSaved.SetResult();
                    await secondFinished.Task.WaitAsync(ct);
                }
            },
            read: (_, _) => Task.FromResult<string?>(pointer),
            delete: (blob, _) =>
            {
                deleted.Add(blob);
                return Task.CompletedTask;
            });

        var first = coordinator.WriteAsync(
            42, null, "a.nupkg", new MemoryStream([1]), "a.nupkg", 1,
            new PackageVersionContext(PackageVersionSources.Upload), true, 1,
            TestContext.Current.CancellationToken);
        await firstSaved.Task;

        await coordinator.WriteAsync(
            42, "a.nupkg", "b.nupkg", new MemoryStream([2]), "b.nupkg", 1,
            new PackageVersionContext(PackageVersionSources.Upload), true, 1,
            TestContext.Current.CancellationToken);
        secondFinished.SetResult();
        await first;

        Assert.Equal("b.nupkg", pointer);
        Assert.DoesNotContain("b.nupkg", deleted);
        Assert.Contains("a.nupkg", deleted);
        Assert.Single(store.Rows);
        Assert.Equal("b.nupkg", store.Rows[0].BlobName);
    }

    [Fact(DisplayName = "Pruning skips a row whose blob becomes current after pruning starts")]
    public async Task PruneAsync_PointerChangesToCandidate_SkipsThatRow()
    {
        var current = "current.nupkg";
        var reads = 0;
        var store = new InMemoryStore
        {
            Rows =
            {
                Version("current.nupkg", 3),
                Version("became-current.nupkg", 2),
                Version("old.nupkg", 1)
            }
        };
        var deleted = new List<string>();
        var coordinator = CreateCoordinator(
            store: store,
            read: (_, _) =>
            {
                reads++;
                if (reads == 2)
                {
                    current = "became-current.nupkg";
                }

                return Task.FromResult<string?>(current);
            },
            delete: (blob, _) =>
            {
                deleted.Add(blob);
                return Task.CompletedTask;
            });

        var removed = await coordinator.PruneAsync(
            42,
            1,
            TestContext.Current.CancellationToken);

        Assert.Equal(1, removed);
        Assert.DoesNotContain("became-current.nupkg", deleted);
        Assert.Contains("old.nupkg", deleted);
        Assert.Contains(store.Rows, row => row.BlobName == "became-current.nupkg");
        Assert.DoesNotContain(store.Rows, row => row.BlobName == "old.nupkg");
    }

    [Fact(DisplayName = "Disabled history deletes the previous blob and writes no version")]
    public async Task WriteAsync_HistoryDisabled_DeletesPreviousWithoutBookkeeping()
    {
        var store = new InMemoryStore();
        var deleted = new List<string>();
        var coordinator = CreateCoordinator(
            store: store,
            read: (_, _) => Task.FromResult<string?>("new.nupkg"),
            delete: (blob, _) =>
            {
                deleted.Add(blob);
                return Task.CompletedTask;
            });

        var result = await WriteAsync(coordinator, keepHistory: false);

        Assert.Equal("new.nupkg", result);
        Assert.Equal(["old.nupkg"], deleted);
        Assert.Empty(store.Rows);
    }

    private static PackageWriteCoordinator CreateCoordinator(
        InMemoryStore? store = null,
        Func<string, Stream, CancellationToken, Task>? upload = null,
        Func<int, string, CancellationToken, Task>? save = null,
        Func<int, CancellationToken, Task<string?>>? read = null,
        Func<string, CancellationToken, Task<DateTimeOffset?>>? lastModified = null,
        Func<string, CancellationToken, Task>? delete = null,
        Func<string, string, Task>? log = null) =>
        PackageWriteCoordinator.CreateForTesting(
            upload ?? ((_, _, _) => Task.CompletedTask),
            save ?? ((_, _, _) => Task.CompletedTask),
            read ?? ((_, _) => Task.FromResult<string?>("new.nupkg")),
            lastModified ?? ((_, _) => Task.FromResult<DateTimeOffset?>(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))),
            delete ?? ((_, _) => Task.CompletedTask),
            (IJobPackageVersionStore?)store,
            log ?? ((_, _) => Task.CompletedTask));

    private static Task<string> WriteAsync(
        PackageWriteCoordinator coordinator,
        string? previousBlob = "old.nupkg",
        bool keepHistory = true) =>
        coordinator.WriteAsync(
            42,
            previousBlob,
            "new.nupkg",
            new MemoryStream([1, 2, 3]),
            "package.nupkg",
            3,
            new PackageVersionContext(PackageVersionSources.Upload),
            keepHistory,
            20);

    private static JobPackageVersion Version(string blob, int order) =>
        new(
            42,
            $"{(100 - order):D19}_{Guid.NewGuid():N}",
            blob,
            blob,
            PackageVersionSources.Upload,
            1,
            null,
            null,
            null,
            null,
            DateTime.UtcNow.AddMinutes(order));

    private sealed class InMemoryStore : IJobPackageVersionStore
    {
        public List<JobPackageVersion> Rows { get; } = [];
        public Exception? AddException { get; init; }

        public Task AddAsync(JobPackageVersion version, CancellationToken ct = default)
        {
            if (AddException is not null)
            {
                throw AddException;
            }

            Rows.Add(version);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<JobPackageVersion>> ListAsync(
            int jobId,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<JobPackageVersion>>(
                Rows.Where(row => row.JobId == jobId)
                    .OrderBy(row => row.VersionId, StringComparer.Ordinal)
                    .ToList());

        public Task<JobPackageVersion?> GetAsync(
            int jobId,
            string versionId,
            CancellationToken ct = default) =>
            Task.FromResult(Rows.FirstOrDefault(
                row => row.JobId == jobId && row.VersionId == versionId));

        public Task<bool> ExistsForBlobAsync(
            int jobId,
            string blobName,
            CancellationToken ct = default) =>
            Task.FromResult(Rows.Any(
                row => row.JobId == jobId && row.BlobName == blobName));

        public Task DeleteRowAsync(
            int jobId,
            string versionId,
            CancellationToken ct = default)
        {
            Rows.RemoveAll(row => row.JobId == jobId && row.VersionId == versionId);
            return Task.CompletedTask;
        }
    }
}
