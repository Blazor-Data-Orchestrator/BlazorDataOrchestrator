using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class JobRunStatusTests
{
    private static readonly DateTime CreatedUtc = new(2026, 1, 2, 8, 2, 0, DateTimeKind.Utc);

    public static TheoryData<bool, JobRunSummary?, JobRunState> ResolveCases => new()
    {
        { true, null, JobRunState.Ready },
        { false, null, JobRunState.Disabled },
        { true, Summary(hasError: true), JobRunState.Error },
        { true, Summary(), JobRunState.Queued },
        { true, Summary(agentId: "agent-1"), JobRunState.Running },
        { true, Summary(updatedUtc: CreatedUtc.AddMinutes(3)), JobRunState.Ready },
        { false, Summary(updatedUtc: CreatedUtc.AddMinutes(3)), JobRunState.Disabled },
        { true, Summary(updatedUtc: null, agentId: "retry-agent", hasError: true), JobRunState.Error },
        { true, Summary(agentId: "-1"), JobRunState.Running }
    };

    [Theory(DisplayName = "Resolve follows newest-instance status priority")]
    [MemberData(nameof(ResolveCases))]
    public void Resolve_FollowsRules(bool jobEnabled, JobRunSummary? latest, JobRunState expected)
    {
        Assert.Equal(expected, JobRunStatusResolver.Resolve(jobEnabled, latest));
    }

    [Fact(DisplayName = "HasError resolves to Error without an updated timestamp")]
    public void Resolve_HasErrorWithoutUpdatedDate_ReturnsError()
    {
        Assert.Equal(
            JobRunState.Error,
            JobRunStatusResolver.Resolve(true, Summary(hasError: true)));
    }

    [Theory(DisplayName = "ToDisplayText uses dashboard status labels")]
    [InlineData(JobRunState.Ready, "Ready")]
    [InlineData(JobRunState.Queued, "Queued")]
    [InlineData(JobRunState.Running, "Running")]
    [InlineData(JobRunState.Error, "Error")]
    [InlineData(JobRunState.Disabled, "Disabled")]
    public void ToDisplayText_UsesExpectedLabel(JobRunState state, string expected)
    {
        Assert.Equal(expected, JobRunStatusResolver.ToDisplayText(state));
    }

    public static TheoryData<JobRunSnapshot?, DateTime?> LastRunCases
    {
        get
        {
            var scheduleTime = CreatedUtc.AddHours(-2);
            return new TheoryData<JobRunSnapshot?, DateTime?>
            {
                { new JobRunSnapshot(1, true, null, Summary()), CreatedUtc },
                { new JobRunSnapshot(1, true, scheduleTime, null), scheduleTime },
                { new JobRunSnapshot(1, true, scheduleTime, Summary()), CreatedUtc },
                { new JobRunSnapshot(1, true, CreatedUtc.AddHours(1), Summary()), CreatedUtc.AddHours(1) },
                { new JobRunSnapshot(1, true, null, null), null },
                { null, null }
            };
        }
    }

    [Theory(DisplayName = "ResolveLastRunUtc returns the newest snapshot time")]
    [MemberData(nameof(LastRunCases))]
    public void ResolveLastRunUtc_ReturnsNewestTime(JobRunSnapshot? snapshot, DateTime? expected)
    {
        Assert.Equal(expected, JobRunStatusResolver.ResolveLastRunUtc(snapshot));
    }

    [Fact(DisplayName = "GetJobRunSnapshotsAsync selects newest instance by ID")]
    public async Task GetJobRunSnapshotsAsync_SelectsNewestInstanceById()
    {
        await using var db = CreateInMemoryDb($"job-run-id-{Guid.NewGuid():N}");
        SeedJobsWithRuns(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var snapshots = await CreateService(db).GetJobRunSnapshotsAsync();

        var snapshot = snapshots[1];
        Assert.Equal(2, snapshot.Latest?.LatestInstanceId);
        Assert.Equal(CreatedUtc.AddMinutes(-30), snapshot.Latest?.CreatedUtc);
        Assert.Equal(CreatedUtc, snapshot.ScheduleLastRunUtc);
        Assert.True(snapshots.ContainsKey(2));
        Assert.Null(snapshots[2].Latest);
    }

    [Fact(DisplayName = "GetJobRunSnapshotsAsync rereads fresh values after tracked loads")]
    public async Task GetJobRunSnapshotsAsync_TrackedEntitiesDoNotReturnStaleValues()
    {
        var databaseName = $"job-run-fresh-{Guid.NewGuid():N}";
        await using var contextA = CreateInMemoryDb(databaseName);
        SeedJobsWithRuns(contextA);
        await contextA.SaveChangesAsync(TestContext.Current.CancellationToken);
        contextA.ChangeTracker.Clear();

        var serviceA = CreateService(contextA);
        await serviceA.GetJobsWithLatestInstanceAsync();
        await serviceA.GetJobsAsync();
        var initial = await serviceA.GetJobRunSnapshotsAsync();
        Assert.True(initial[1].JobEnabled);
        Assert.Null(initial[1].Latest?.AgentId);
        Assert.Null(initial[1].Latest?.UpdatedUtc);
        Assert.Equal(CreatedUtc, initial[1].ScheduleLastRunUtc);

        var finishedUtc = CreatedUtc.AddHours(1);
        var scheduleRunUtc = CreatedUtc.AddHours(2);
        await using (var contextB = CreateInMemoryDb(databaseName))
        {
            var token = TestContext.Current.CancellationToken;
            var job = await contextB.Jobs.SingleAsync(job => job.Id == 1, token);
            var latest = await contextB.JobInstances.SingleAsync(instance => instance.Id == 2, token);
            var schedule = await contextB.JobSchedules.SingleAsync(item => item.Id == 10, token);

            job.JobEnabled = false;
            latest.AgentId = "agent-a";
            latest.UpdatedDate = finishedUtc;
            schedule.LastRun = scheduleRunUtc;
            await contextB.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var fresh = await serviceA.GetJobRunSnapshotsAsync();

        Assert.False(fresh[1].JobEnabled);
        Assert.Equal("agent-a", fresh[1].Latest?.AgentId);
        Assert.Equal(finishedUtc, fresh[1].Latest?.UpdatedUtc);
        Assert.Equal(scheduleRunUtc, fresh[1].ScheduleLastRunUtc);
    }

    [Fact(DisplayName = "Job run snapshot projections translate for SQL Server")]
    public void JobRunSnapshotQueries_TranslateForSqlServer()
    {
        using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer("Server=localhost;Database=JobRunStatusTranslation;Trusted_Connection=False;User Id=test;Password=test")
                .Options);
        var service = CreateService(db);

        AssertSqlTranslation(service.CreateJobRunSnapshotSeedQuery());
        AssertSqlTranslation(service.CreateLatestJobInstanceIdsQuery());
        AssertSqlTranslation(service.CreateLatestJobRunSummariesQuery([1, 2]));
    }

    private static JobService CreateService(ApplicationDbContext db) =>
        new(db, NullLogger<JobService>.Instance);

    private static ApplicationDbContext CreateInMemoryDb(string databaseName) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options);

    private static JobRunSummary Summary(
        DateTime? updatedUtc = null,
        string? agentId = null,
        bool hasError = false) =>
        new(1, 2, CreatedUtc, updatedUtc, agentId, hasError);

    private static void AssertSqlTranslation<T>(IQueryable<T> query)
    {
        var sql = query.ToQueryString();
        Assert.False(string.IsNullOrWhiteSpace(sql));
        Assert.Contains("SELECT", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static void SeedJobsWithRuns(ApplicationDbContext db)
    {
        db.Jobs.AddRange(
            new Job
            {
                Id = 1,
                JobName = "Run job",
                JobEnabled = true,
                JobEnvironment = "Production",
                JobCodeFile = "main.cs",
                CreatedDate = CreatedUtc.AddDays(-1),
                CreatedBy = "test"
            },
            new Job
            {
                Id = 2,
                JobName = "Never run",
                JobEnabled = true,
                JobEnvironment = "Production",
                JobCodeFile = "main.cs",
                CreatedDate = CreatedUtc.AddDays(-1),
                CreatedBy = "test"
            });
        db.JobSchedules.AddRange(
            new JobSchedule
            {
                Id = 10,
                JobId = 1,
                ScheduleName = "Daily",
                LastRun = CreatedUtc,
                CreatedDate = CreatedUtc.AddDays(-1),
                CreatedBy = "test"
            },
            new JobSchedule
            {
                Id = 11,
                JobId = 1,
                ScheduleName = "RunNow",
                LastRun = CreatedUtc.AddHours(-1),
                CreatedDate = CreatedUtc.AddDays(-1),
                CreatedBy = "test"
            });
        db.JobInstances.AddRange(
            new JobInstance
            {
                Id = 1,
                JobScheduleId = 10,
                CreatedDate = CreatedUtc.AddMinutes(10),
                CreatedBy = "test"
            },
            new JobInstance
            {
                Id = 2,
                JobScheduleId = 11,
                CreatedDate = CreatedUtc.AddMinutes(-30),
                CreatedBy = "test"
            });
    }
}
