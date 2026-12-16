using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Azure;
using Azure.Data.Tables;
using BlazorDataOrchestrator.Core;
using Xunit;

namespace BlazorDataOrchestrator.Core.Tests;

public class JobLogQueryTests
{
    [Fact(DisplayName = "T3: the partition range matches only the requested job")]
    public void BuildJobPartitionRangeFilter_MatchesJobPrefixOnly()
    {
        var filter = JobManager.BuildJobPartitionRangeFilter(7);

        Assert.Equal("PartitionKey ge '7-' and PartitionKey lt '7.'", filter);
        AssertInsideRange("7-0");
        AssertInsideRange("7-734");
        AssertOutsideRange("73-1");
        AssertOutsideRange("70-1");
        AssertOutsideRange("8-1");
        AssertOutsideRange("6-9");

        void AssertInsideRange(string partitionKey) =>
            Assert.True(
                string.CompareOrdinal(partitionKey, "7-") >= 0 &&
                string.CompareOrdinal(partitionKey, "7.") < 0);

        void AssertOutsideRange(string partitionKey) =>
            Assert.False(
                string.CompareOrdinal(partitionKey, "7-") >= 0 &&
                string.CompareOrdinal(partitionKey, "7.") < 0);
    }

    [Fact(DisplayName = "T3: the collector retains the newest shuffled timestamps")]
    public void NewestLogCollector_ShuffledEntries_ReturnsBoundedNewestFirst()
    {
        var collector = new NewestLogCollector(3);
        int[] minutes = [5, 1, 9, 3, 8, 2, 10, 4, 7, 6];

        foreach (var minute in minutes)
        {
            collector.Add(CreateEntry(1, minute, minute == 8 ? "same-a" : minute.ToString()));
        }

        collector.Add(CreateEntry(1, 8, "same-b"));

        var entries = collector.ToNewestFirstList();

        Assert.Equal(3, entries.Count);
        Assert.Equal(
            [new DateTime(2026, 1, 1, 0, 10, 0, DateTimeKind.Utc),
             new DateTime(2026, 1, 1, 0, 9, 0, DateTimeKind.Utc),
             new DateTime(2026, 1, 1, 0, 8, 0, DateTimeKind.Utc)],
            entries.Select(entry => entry.Timestamp));
    }

    [Fact(DisplayName = "T3: zero-capacity collection remains empty and equal timestamps are accepted")]
    public void NewestLogCollector_ZeroCapacityAndEqualTimestamps()
    {
        var emptyCollector = new NewestLogCollector(0);
        emptyCollector.Add(CreateEntry(1, 1, "one"));
        Assert.Empty(emptyCollector.ToNewestFirstList());

        var collector = new NewestLogCollector(2);
        collector.Add(CreateEntry(1, 1, "one"));
        collector.Add(CreateEntry(1, 1, "two"));
        collector.Add(CreateEntry(1, 1, "three"));

        Assert.Equal(2, collector.ToNewestFirstList().Count);
    }

    [Fact(DisplayName = "T3: all-job logs use a range filter and enumerate all rows before bounding")]
    public async Task GetAllLogsForJobAsync_RangeFilter_FullyEnumeratesAndBounds()
    {
        string? observedFilter = null;
        int? observedMaxPerPage = -1;
        var scanned = 0;
        var manager = new JobManager((filter, maxPerPage, token) =>
        {
            observedFilter = filter;
            observedMaxPerPage = maxPerPage;
            return EnumerateEntriesAsync(
                [3, 1, 5, 2, 4],
                token,
                onEntry: () => scanned++);
        });

        var entries = await manager.GetAllLogsForJobAsync(
            7,
            2,
            TestContext.Current.CancellationToken);

        Assert.Equal("PartitionKey ge '7-' and PartitionKey lt '7.'", observedFilter);
        Assert.Null(observedMaxPerPage);
        Assert.Equal(5, scanned);
        Assert.Equal([5, 4], entries.Select(entry => entry.Timestamp.Minute));
    }

    [Fact(DisplayName = "T3: legacy all-job logs retain partial rows when storage fails")]
    public async Task GetAllLogsForJobAsync_StorageFailure_ReturnsCollectedRows()
    {
        var manager = new JobManager((_, _, token) => YieldThenFailAsync(token));

        var entries = await manager.GetAllLogsForJobAsync(
            7,
            5,
            TestContext.Current.CancellationToken);

        var entry = Assert.Single(entries);
        Assert.Equal(42, entry.JobInstanceId);
    }

    [Fact(DisplayName = "T3: latest instance uses one partition, a 1000-row page, and full enumeration")]
    public async Task GetLatestLogForJobInstanceAsync_UsesSinglePartitionAndFindsNewest()
    {
        string? observedFilter = null;
        int? observedMaxPerPage = null;
        var scanned = 0;
        var manager = new JobManager((filter, maxPerPage, token) =>
        {
            observedFilter = filter;
            observedMaxPerPage = maxPerPage;
            return EnumerateEntriesAsync(
                [2, 5, 3, 4, 1],
                token,
                onEntry: () => scanned++);
        });

        var entry = await manager.GetLatestLogForJobInstanceAsync(
            7,
            42,
            TestContext.Current.CancellationToken);

        Assert.Equal("PartitionKey eq '7-42'", observedFilter);
        Assert.Equal(1000, observedMaxPerPage);
        Assert.Equal(5, scanned);
        Assert.NotNull(entry);
        Assert.Equal(5, entry.Timestamp.Minute);
    }

    [Fact(DisplayName = "T3: latest instance propagates storage failure")]
    public async Task GetLatestLogForJobInstanceAsync_StorageFailure_Throws()
    {
        var manager = new JobManager((_, _, token) => FailAsync(token));

        await Assert.ThrowsAsync<RequestFailedException>(
            () => manager.GetLatestLogForJobInstanceAsync(
                7,
                42,
                TestContext.Current.CancellationToken));
    }

    [Fact(DisplayName = "T3: multi-job queries isolate failures and share the newest-result bound")]
    public async Task GetLogsForJobsAsync_FailureIsolation_ReturnsOtherJobRows()
    {
        var sinceUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var observations = new ConcurrentBag<(string? Filter, int? MaxPerPage)>();
        var manager = new JobManager((filter, maxPerPage, token) =>
        {
            observations.Add((filter, maxPerPage));
            return filter!.Contains("'9-'", StringComparison.Ordinal)
                ? FailAsync(token)
                : EnumerateEntriesAsync([1, 4, 2, 3], token);
        });

        var result = await manager.GetLogsForJobsAsync(
            [7, 9],
            sinceUtc,
            2,
            TestContext.Current.CancellationToken);

        Assert.Equal([4, 3], result.Entries.Select(entry => entry.Timestamp.Minute));
        Assert.Equal([9], result.FailedJobIds);
        Assert.Equal(2, observations.Count);
        Assert.All(observations, observation =>
        {
            Assert.Null(observation.MaxPerPage);
            Assert.Contains(
                " and Timestamp ge datetime'2026-01-01T00:00:00.0000000Z'",
                observation.Filter);
        });
    }

    [Fact(DisplayName = "T3: multi-job queries run with no more than four jobs in parallel")]
    public async Task GetLogsForJobsAsync_LimitsParallelismToFour()
    {
        var active = 0;
        var maximumActive = 0;
        var manager = new JobManager((_, _, token) =>
            ProbeParallelQueryAsync(token, () =>
            {
                var current = Interlocked.Increment(ref active);
                UpdateMaximum(ref maximumActive, current);
            }, () => Interlocked.Decrement(ref active)));

        await manager.GetLogsForJobsAsync(
            Enumerable.Range(1, 8).ToArray(),
            DateTime.UtcNow.AddMinutes(-1),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.InRange(maximumActive, 2, 4);
        Assert.Equal(0, active);
    }

    [Fact(DisplayName = "T3: the legacy latest-job method still returns the newest entry")]
    public async Task GetLatestLogForJobAsync_UsesCompatibleLegacyBehavior()
    {
        var manager = new JobManager((filter, maxPerPage, token) =>
            EnumerateEntriesAsync([1, 3, 2], token));

        var entry = await manager.GetLatestLogForJobAsync(7);

        Assert.NotNull(entry);
        Assert.Equal(3, entry.Timestamp.Minute);
    }

    [Fact(DisplayName = "T3: multi-job and latest-instance cancellation is propagated")]
    public async Task NewLogQueries_Cancellation_Throws()
    {
        var manager = new JobManager((_, _, token) => WaitUntilCanceledAsync(token));
        using var latestCancellation = new CancellationTokenSource();
        using var jobsCancellation = new CancellationTokenSource();
        latestCancellation.Cancel();
        jobsCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.GetLatestLogForJobInstanceAsync(7, 42, latestCancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.GetLogsForJobsAsync([7], DateTime.UtcNow, cancellationToken: jobsCancellation.Token));
    }

    private static JobLogEntry CreateEntry(int jobId, int minute, string rowKey) =>
        new()
        {
            PartitionKey = $"{jobId}-42",
            RowKey = rowKey,
            Timestamp = new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc),
            JobId = jobId,
            JobInstanceId = 42
        };

    private static TableEntity CreateEntity(int jobId, int minute, string rowKey) =>
        new($"{jobId}-42", rowKey)
        {
            ["Action"] = "Action",
            ["Details"] = rowKey,
            ["Level"] = "Info",
            ["Timestamp"] = new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc),
            ["JobId"] = jobId,
            ["JobInstanceId"] = 42
        };

    private static async IAsyncEnumerable<TableEntity> EnumerateEntriesAsync(
        IEnumerable<int> minutes,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action? onEntry = null)
    {
        foreach (var minute in minutes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onEntry?.Invoke();
            yield return CreateEntity(7, minute, minute.ToString());
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<TableEntity> YieldThenFailAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return CreateEntity(7, 1, "first");
        await Task.Yield();
        throw new RequestFailedException(503, "Storage unavailable.");
    }

    private static async IAsyncEnumerable<TableEntity> FailAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        throw new RequestFailedException(503, "Storage unavailable.");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<TableEntity> WaitUntilCanceledAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    private static async IAsyncEnumerable<TableEntity> ProbeParallelQueryAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action onStart,
        Action onFinish)
    {
        onStart();
        try
        {
            await Task.Delay(50, cancellationToken);
            yield return CreateEntity(7, 1, Guid.NewGuid().ToString());
        }
        finally
        {
            onFinish();
        }
    }

    private static void UpdateMaximum(ref int maximum, int candidate)
    {
        int current;
        do
        {
            current = Volatile.Read(ref maximum);
            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref maximum, candidate, current) != current);
    }
}
