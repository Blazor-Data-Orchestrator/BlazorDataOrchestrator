using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class LogsFilterHelperTests
{
    private static readonly IReadOnlyDictionary<int, IReadOnlyList<int>> GroupIdsByJob =
        new Dictionary<int, IReadOnlyList<int>>
        {
            [5] = [2],
            [9] = [2, 3],
            [11] = []
        };

    [Fact(DisplayName = "ResolveJobIds uses only the selected job")]
    public void ResolveJobIds_JobWithoutGroup_ReturnsJob()
    {
        Assert.Equal([5], LogsFilterHelper.ResolveJobIds(5, null, GroupIdsByJob));
    }

    [Fact(DisplayName = "ResolveJobIds resolves valid and invalid jobs within a group")]
    public void ResolveJobIds_JobAndGroup_RequiresMembership()
    {
        Assert.Equal([9], LogsFilterHelper.ResolveJobIds(9, 3, GroupIdsByJob));
        Assert.Empty(LogsFilterHelper.ResolveJobIds(11, 2, GroupIdsByJob));
    }

    [Fact(DisplayName = "ResolveJobIds returns each job in a group once")]
    public void ResolveJobIds_Group_ReturnsDistinctJobs()
    {
        var memberships = new Dictionary<int, IReadOnlyList<int>>
        {
            [5] = [2, 2],
            [9] = [2, 3],
            [11] = []
        };

        Assert.Equal([5, 9], LogsFilterHelper.ResolveJobIds(null, 2, memberships));
    }

    [Fact(DisplayName = "ResolveJobIds returns no ids for an empty group or no selection")]
    public void ResolveJobIds_EmptyGroupOrSelection_ReturnsEmpty()
    {
        Assert.Empty(LogsFilterHelper.ResolveJobIds(null, 99, GroupIdsByJob));
        Assert.Empty(LogsFilterHelper.ResolveJobIds(null, null, GroupIdsByJob));
    }

    [Fact(DisplayName = "JobOptionsForGroup returns all jobs alphabetically without a group")]
    public void JobOptionsForGroup_NoGroup_ReturnsAllJobsSorted()
    {
        var jobNames = new Dictionary<int, string>
        {
            [5] = "Foster Report",
            [9] = "Archive",
            [11] = "Billing"
        };

        var options = LogsFilterHelper.JobOptionsForGroup(null, jobNames, GroupIdsByJob);

        Assert.Collection(
            options,
            option => Assert.Equal((9, "Archive"), (option.Value, option.Text)),
            option => Assert.Equal((11, "Billing"), (option.Value, option.Text)),
            option => Assert.Equal((5, "Foster Report"), (option.Value, option.Text)));
    }

    [Fact(DisplayName = "JobOptionsForGroup narrows jobs to the selected group")]
    public void JobOptionsForGroup_Group_ReturnsOnlyGroupJobs()
    {
        var jobNames = new Dictionary<int, string>
        {
            [5] = "Foster Report",
            [9] = "Archive",
            [11] = "Billing"
        };

        var options = LogsFilterHelper.JobOptionsForGroup(3, jobNames, GroupIdsByJob);

        Assert.Collection(
            options,
            option => Assert.Equal((9, "Archive"), (option.Value, option.Text)));
    }

    [Fact(DisplayName = "KeepJobIfInGroup retains valid selections and clears invalid selections")]
    public void KeepJobIfInGroup_Selection_UsesGroupMembership()
    {
        Assert.Null(LogsFilterHelper.KeepJobIfInGroup(11, 2, GroupIdsByJob));
        Assert.Equal(5, LogsFilterHelper.KeepJobIfInGroup(5, 2, GroupIdsByJob));
        Assert.Equal(11, LogsFilterHelper.KeepJobIfInGroup(11, null, GroupIdsByJob));
        Assert.Null(LogsFilterHelper.KeepJobIfInGroup(null, 2, GroupIdsByJob));
    }

    [Fact(DisplayName = "FormatGroupNames returns an em dash without group names")]
    public void FormatGroupNames_Empty_ReturnsEmDash()
    {
        Assert.Equal("—", LogsFilterHelper.FormatGroupNames(null));
        Assert.Equal("—", LogsFilterHelper.FormatGroupNames([]));
        Assert.Equal("—", LogsFilterHelper.FormatGroupNames(["", "  "]));
    }

    [Fact(DisplayName = "FormatGroupNames normalizes and comma-separates group names")]
    public void FormatGroupNames_MultipleNames_ReturnsCommaSeparatedList()
    {
        Assert.Equal(
            "Finance, HR",
            LogsFilterHelper.FormatGroupNames([" Finance ", "HR", ""]));
    }

    [Fact(DisplayName = "Job group memberships project IDs, names and active state")]
    public async Task GetJobGroupMembershipsAsync_ProjectsMemberships()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"memberships-{Guid.NewGuid():N}")
            .Options);
        db.JobGroups.AddRange(
            new JobGroup
            {
                Id = 10,
                JobGroupName = "Finance",
                IsActive = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "test"
            },
            new JobGroup
            {
                Id = 20,
                JobGroupName = "HR",
                IsActive = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "test"
            });
        db.JobJobGroups.AddRange(
            new JobJobGroup { Id = 1, JobId = 7, JobGroupId = 20 },
            new JobJobGroup { Id = 2, JobId = 7, JobGroupId = 10 });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var service = new JobGroupService(db, NullLogger<JobGroupService>.Instance);

        var memberships = await service.GetJobGroupMembershipsAsync();

        Assert.Collection(
            memberships,
            membership =>
            {
                Assert.Equal(7, membership.JobId);
                Assert.Equal(10, membership.JobGroupId);
                Assert.Equal("Finance", membership.JobGroupName);
                Assert.True(membership.IsActive);
            },
            membership =>
            {
                Assert.Equal(7, membership.JobId);
                Assert.Equal(20, membership.JobGroupId);
                Assert.Equal("HR", membership.JobGroupName);
                Assert.False(membership.IsActive);
            });
    }

    [Fact(DisplayName = "Job group filtering lists active and inactive groups")]
    public async Task GetJobGroupsAsync_ReturnsActiveAndInactiveGroups()
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"groups-{Guid.NewGuid():N}")
            .Options);
        db.JobGroups.AddRange(
            new JobGroup
            {
                Id = 10,
                JobGroupName = "Finance",
                IsActive = true,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "test"
            },
            new JobGroup
            {
                Id = 20,
                JobGroupName = "Legacy HR",
                IsActive = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "test"
            });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var service = new JobGroupService(db, NullLogger<JobGroupService>.Instance);

        var groups = await service.GetJobGroupsAsync();

        Assert.Collection(
            groups,
            group =>
            {
                Assert.Equal("Finance", group.JobGroupName);
                Assert.True(group.IsActive);
            },
            group =>
            {
                Assert.Equal("Legacy HR", group.JobGroupName);
                Assert.False(group.IsActive);
            });
    }

    [Fact(DisplayName = "All Logs orders Instance, Timestamp, Job and Job Group columns")]
    [Trait("Category", "Contract")]
    public void Logs_AllLogsGrid_OrdersGroupColumns()
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "BlazorOrchestrator.Web",
            "Components",
            "Pages",
            "Logs.razor"));
        var allLogsStart = source.IndexOf("@* ===== All Logs Tab ===== *@", StringComparison.Ordinal);
        var allLogsEnd = source.IndexOf("</RadzenTabsItem>", allLogsStart + 1, StringComparison.Ordinal);
        var allLogsMarkup = source[allLogsStart..allLogsEnd];

        var expectedColumns = new[] { "Instance", "Timestamp", "Job", "Job Group", "Level", "Action", "Message" };
        var positions = expectedColumns
            .Select(title => allLogsMarkup.IndexOf($"Title=\"{title}\"", StringComparison.Ordinal))
            .ToArray();

        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.OrderBy(position => position), positions);
        Assert.Contains("Property=\"JobGroupNames\"", allLogsMarkup, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "All Logs orders and configures searchable job and group filters")]
    [Trait("Category", "Contract")]
    public void Logs_AllLogsFilters_AreOrderedAndSearchable()
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "BlazorOrchestrator.Web",
            "Components",
            "Pages",
            "Logs.razor"));
        var allLogsStart = source.IndexOf("@* ===== All Logs Tab ===== *@", StringComparison.Ordinal);
        var allLogsEnd = source.IndexOf("</RadzenTabsItem>", allLogsStart + 1, StringComparison.Ordinal);
        var allLogsMarkup = source[allLogsStart..allLogsEnd];

        var filterPositions = new[]
        {
            allLogsMarkup.IndexOf("selectedLogLevel", StringComparison.Ordinal),
            allLogsMarkup.IndexOf("selectedLogGroupId", StringComparison.Ordinal),
            allLogsMarkup.IndexOf("selectedLogJobId", StringComparison.Ordinal),
            allLogsMarkup.IndexOf("logSearchText", StringComparison.Ordinal)
        };

        Assert.All(filterPositions, position => Assert.True(position >= 0));
        Assert.Equal(filterPositions.OrderBy(position => position), filterPositions);
        Assert.Equal(
            2,
            CountOccurrences(allLogsMarkup, "AllowFiltering=\"true\""));
        Assert.Equal(
            2,
            CountOccurrences(allLogsMarkup, "FilterCaseSensitivity=\"FilterCaseSensitivity.CaseInsensitive\""));
        Assert.Equal(
            2,
            CountOccurrences(allLogsMarkup, "FilterOperator=\"StringFilterOperator.Contains\""));
        Assert.Contains("JobGroupService.GetJobGroupsAsync()", source, StringComparison.Ordinal);
        Assert.Contains("(inactive)", source, StringComparison.Ordinal);
        Assert.Contains("GetLogsForJobsAsync", source, StringComparison.Ordinal);
        Assert.Contains("FilteredLogsCap", source, StringComparison.Ordinal);
        Assert.Contains("FilteredLogsWindow", source, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        return text.Split(value, StringSplitOptions.None).Length - 1;
    }

    private static string FindRepositoryFile(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BlazorDataOrchestrator.slnx")))
            directory = directory.Parent;

        return Path.Combine(directory?.FullName
            ?? throw new DirectoryNotFoundException("Repository root not found."), Path.Combine(pathParts));
    }
}
