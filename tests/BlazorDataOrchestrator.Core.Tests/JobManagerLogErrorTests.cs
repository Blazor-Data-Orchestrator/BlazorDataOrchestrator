using BlazorDataOrchestrator.Core.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BlazorDataOrchestrator.Core.Tests;

public class JobManagerLogErrorTests
{
    [Fact(DisplayName = "T1: LogError persists the failed state without adding JobData")]
    public async Task LogError_ExistingInstance_PersistsFailureWithoutAddingJobData()
    {
        string databaseName = $"log-error-{Guid.NewGuid():N}";
        var originalLastRunTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        int instanceId;
        int lastRunDatumId;

        await using (var context = CreateContext(databaseName))
        {
            var instance = SeedJob(context, "Last Job Run Time", originalLastRunTime);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
            instanceId = instance.Id;
            lastRunDatumId = instance.JobSchedule.Job.JobData.Single().Id;
        }

        await using (var context = CreateContext(databaseName))
        {
            await JobManager.LogError(context, instanceId, "boom", "trace");
        }

        await using var verificationContext = CreateContext(databaseName);
        var storedInstance = await verificationContext.JobInstances
            .Include(i => i.JobSchedule)
            .SingleAsync(i => i.Id == instanceId, TestContext.Current.CancellationToken);
        var storedData = await verificationContext.JobData
            .Where(d => d.JobId == storedInstance.JobSchedule.JobId)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.True(storedInstance.HasError);
        Assert.Equal("JobExecutor", storedInstance.UpdatedBy);
        Assert.NotNull(storedInstance.UpdatedDate);
        Assert.DoesNotContain(
            storedData,
            datum => datum.JobFieldDescription.StartsWith("Error_", StringComparison.Ordinal));

        var lastRunDatum = Assert.Single(storedData);
        Assert.Equal(lastRunDatumId, lastRunDatum.Id);
        Assert.Equal("Last Job Run Time", lastRunDatum.JobFieldDescription);
        Assert.Equal(originalLastRunTime, lastRunDatum.JobDateValue);
        Assert.Equal("unchanged", lastRunDatum.JobStringValue);
        Assert.Null(lastRunDatum.UpdatedDate);
        Assert.Null(lastRunDatum.UpdatedBy);
    }

    [Fact(DisplayName = "T1: LogError ignores an unknown instance")]
    public async Task LogError_UnknownInstance_DoesNotAddJobData()
    {
        string databaseName = $"log-error-{Guid.NewGuid():N}";

        await using (var context = CreateContext(databaseName))
        {
            SeedJob(context, "Last Job Run Time", DateTime.UtcNow);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var context = CreateContext(databaseName))
        {
            await JobManager.LogError(context, 999, "boom", "trace");
        }

        await using var verificationContext = CreateContext(databaseName);
        Assert.Single(await verificationContext.JobData.ToListAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(
            verificationContext.JobInstances,
            instance => instance.HasError);
    }

    [Fact(DisplayName = "T1: LogError permits a null database context")]
    public async Task LogError_NullDatabaseContext_DoesNotThrow()
    {
        await JobManager.LogError(null, 42, "boom", "trace");
    }

    private static ApplicationDbContext CreateContext(string databaseName) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options);

    private static JobInstance SeedJob(
        ApplicationDbContext context,
        string existingFieldDescription,
        DateTime existingDateValue)
    {
        var organization = new JobOrganization
        {
            OrganizationName = "Test",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "Test"
        };
        var job = new Job
        {
            JobName = "Test Job",
            JobEnvironment = "Test",
            JobCodeFile = "test.nupkg",
            JobOrganization = organization,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "Test"
        };
        job.JobData.Add(new JobDatum
        {
            JobFieldDescription = existingFieldDescription,
            JobStringValue = "unchanged",
            JobDateValue = existingDateValue,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "Test"
        });
        var schedule = new JobSchedule
        {
            ScheduleName = "Test Schedule",
            Job = job,
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "Test"
        };
        var instance = new JobInstance
        {
            JobSchedule = schedule,
            AgentId = "1",
            CreatedDate = DateTime.UtcNow,
            CreatedBy = "Test"
        };

        context.JobInstances.Add(instance);
        return instance;
    }
}
