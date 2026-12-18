using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class JobServicePointerTests
{
    [Fact]
    public async Task UpdateJobAsync_StaleContext_PreservesNewPackagePointerAndSavesDetails()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"job-pointer-{Guid.NewGuid():N}")
            .Options;

        await using (var seed = new ApplicationDbContext(options))
        {
            seed.JobQueues.AddRange(
                new JobQueue { Id = 1, QueueName = "Old queue", CreatedDate = DateTime.UtcNow, CreatedBy = "test" },
                new JobQueue { Id = 2, QueueName = "New queue", CreatedDate = DateTime.UtcNow, CreatedBy = "test" });
            seed.JobGroups.AddRange(
                new JobGroup { Id = 10, JobGroupName = "Old group", IsActive = true, CreatedDate = DateTime.UtcNow, CreatedBy = "test" },
                new JobGroup { Id = 20, JobGroupName = "New group", IsActive = true, CreatedDate = DateTime.UtcNow, CreatedBy = "test" });
            seed.Jobs.Add(new Job
            {
                Id = 42,
                JobOrganizationId = 7,
                JobName = "Original name",
                JobEnvironment = "Development",
                JobEnabled = true,
                JobCodeFile = "old-package.nupkg",
                JobQueue = 1,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "test"
            });
            seed.JobJobGroups.Add(new JobJobGroup { Id = 100, JobId = 42, JobGroupId = 10 });
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var stale = new ApplicationDbContext(options);
        var staleJob = await stale.Jobs.SingleAsync(job => job.Id == 42, TestContext.Current.CancellationToken);

        await using (var current = new ApplicationDbContext(options))
        {
            var currentJob = await current.Jobs.SingleAsync(job => job.Id == 42, TestContext.Current.CancellationToken);
            currentJob.JobCodeFile = "new-package.nupkg";
            await current.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        staleJob.JobName = "Updated name";
        staleJob.JobEnvironment = "Production";
        staleJob.JobQueue = 2;

        var jobService = new JobService(stale, NullLogger<JobService>.Instance);
        await jobService.UpdateJobAsync(staleJob);

        var groupService = new JobGroupService(stale, NullLogger<JobGroupService>.Instance);
        await groupService.UpdateJobGroupAssignmentsAsync(42, [20]);

        await using var verification = new ApplicationDbContext(options);
        var savedJob = await verification.Jobs
            .Include(job => job.JobJobGroups)
            .SingleAsync(job => job.Id == 42, TestContext.Current.CancellationToken);

        Assert.Equal("Updated name", savedJob.JobName);
        Assert.Equal("Production", savedJob.JobEnvironment);
        Assert.Equal(2, savedJob.JobQueue);
        Assert.Equal("new-package.nupkg", savedJob.JobCodeFile);
        Assert.Equal(20, Assert.Single(savedJob.JobJobGroups).JobGroupId);
    }
}
