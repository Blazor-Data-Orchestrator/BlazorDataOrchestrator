using System.Security.Claims;
using Azure;
using Azure.Data.Tables;
using BlazorDataOrchestrator.Core.Services;
using BlazorOrchestrator.Testing;
using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class CodeChangeLogServiceTests
{
    [Fact]
    public void MapEntityToChangeLog_MissingHasSnapshot_DefaultsToTrue()
    {
        var entity = new TableEntity("42", "20261215181530123_abc")
        {
            ["ChangeType"] = "FileEdit",
            ["FileName"] = "main.cs"
        };

        var result = CodeChangeLogService.MapEntityToChangeLog(entity, 42);

        Assert.True(result.HasSnapshot);
        Assert.Equal("FileEdit", result.ChangeType);
    }

    [Fact]
    public void MapEntityToChangeLog_HasSnapshotFalse_IsPreserved()
    {
        var entity = new TableEntity("42", "row")
        {
            ["HasSnapshot"] = false,
            ["ChangeType"] = CodeChangeLogService.ChangeTypeUpload
        };

        var result = CodeChangeLogService.MapEntityToChangeLog(entity, 42);

        Assert.False(result.HasSnapshot);
        Assert.Equal(CodeChangeLogService.ChangeTypeUpload, result.ChangeType);
    }

    [Fact]
    public void CreatePackageEventEntity_WritesMetadataWithoutContent()
    {
        var entity = CodeChangeLogService.CreatePackageEventEntity(
            42,
            "row",
            CodeChangeLogService.ChangeTypeUpload,
            "job.nupkg",
            "Uploaded job.nupkg.",
            "user-1",
            "Test User");

        Assert.Equal("42", entity.PartitionKey);
        Assert.Equal("row", entity.RowKey);
        Assert.Equal("Upload", entity.GetString("ChangeType"));
        Assert.Equal("job.nupkg", entity.GetString("FileName"));
        Assert.Equal("Uploaded job.nupkg.", entity.GetString("Summary"));
        Assert.Equal("user-1", entity.GetString("UserId"));
        Assert.Equal("Test User", entity.GetString("UserName"));
        Assert.Equal("", entity.GetString("Language"));
        Assert.Equal(false, entity.GetBoolean("HasSnapshot"));
        Assert.Equal(0, entity.GetInt32("LinesAdded"));
        Assert.Equal(0, entity.GetInt32("LinesRemoved"));
        Assert.False(entity.ContainsKey("Content"));
        Assert.False(entity.ContainsKey("ContentHash"));
    }

    [Fact]
    public void MapPackageVersion_MapsMetadataAndMarksOnlyMatchingBlobCurrent()
    {
        var version = CreateVersion(
            "current-blob.nupkg",
            PackageVersionSources.EditorSave,
            Utc(3));

        var current = CodeChangeLogService.MapPackageVersion(version, "current-blob.nupkg");
        var historical = CodeChangeLogService.MapPackageVersion(version, "other-blob.nupkg");

        Assert.False(current.HasSnapshot);
        Assert.True(current.IsPackageVersion);
        Assert.True(current.IsCurrentPackage);
        Assert.False(historical.IsCurrentPackage);
        Assert.Equal(version.VersionId, current.PackageVersionId);
        Assert.Equal(version.OriginalFileName, current.FileName);
        Assert.Equal(version.Source, current.ChangeType);
        Assert.Equal(version.SizeBytes, current.PackageSizeBytes);
        Assert.Equal(version.Note, current.Summary);
        Assert.Equal(version.CreatedUtc, current.CreatedDate);
    }

    [Fact]
    public void MergeHistory_InterleavesVersionsAndSnapshotsBeforeSkipAndTake()
    {
        var snapshots = new[]
        {
            new JobCodeChangeLog { JobId = 42, FileName = "newer.cs", CreatedDate = Utc(4) },
            new JobCodeChangeLog { JobId = 42, FileName = "oldest.cs", CreatedDate = Utc(1) }
        };
        var versions = new[]
        {
            CreateVersion("v3.nupkg", PackageVersionSources.Upload, Utc(3)),
            CreateVersion("v2.nupkg", PackageVersionSources.Revert, Utc(2))
        };

        var result = CodeChangeLogService.MergeHistory(
            snapshots,
            versions,
            "v3.nupkg",
            take: 2,
            skip: 1);

        Assert.Collection(
            result,
            change => Assert.Equal("v3.nupkg", change.FileName),
            change => Assert.Equal("v2.nupkg", change.FileName));
        Assert.True(result[0].IsCurrentPackage);
    }

    [Fact]
    public void FindNewestHash_AscendingRowsSelectsLastHash()
    {
        var rows = new[]
        {
            ("20261218090000000_first", (string?)"oldest"),
            ("20261218090100000_second", (string?)"newest")
        };

        var result = CodeChangeLogService.FindNewestHash(rows);

        Assert.Equal("newest", result);
    }

    [Fact]
    public void FindNewestHash_EmptyRows_ReturnsNull()
    {
        var result = CodeChangeLogService.FindNewestHash([]);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetHistory_FiltersLegacyLoadRowsFromListAndCount()
    {
        var entities = new[]
        {
            new TableEntity("42", "20261218090000000_load")
            {
                ["ChangeType"] = "Load",
                ["FileName"] = "main.cs"
            },
            new TableEntity("42", "20261218090100000_edit")
            {
                ["ChangeType"] = "FileEdit",
                ["FileName"] = "main.cs"
            }
        };
        var service = CreateService(
            enabled: true,
            authenticated: true,
            new RecordingLogger<CodeChangeLogService>(),
            (_, _) => Task.FromResult<IReadOnlyList<TableEntity>>(entities));

        var history = await service.GetChangeHistoryAsync(42);
        var count = await service.GetChangeCountAsync(42);

        var change = Assert.Single(history);
        Assert.Equal("FileEdit", change.ChangeType);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task GetHistory_WhenSnapshotTableIsMissing_StillReturnsAndCountsVersions()
    {
        var service = CreateService(
            enabled: true,
            authenticated: true,
            new RecordingLogger<CodeChangeLogService>(),
            (_, _) => throw new RequestFailedException(404, "Table not found"));
        var version = CreateVersion(
            "current.nupkg",
            PackageVersionSources.Upload,
            Utc(1));

        var history = await service.GetChangeHistoryAsync(
            42,
            packageVersions: [version],
            currentPackageBlob: version.BlobName);
        var count = await service.GetChangeCountAsync(42, packageVersionCount: 1);

        var change = Assert.Single(history);
        Assert.True(change.IsPackageVersion);
        Assert.True(change.IsCurrentPackage);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task LogPackageEventAsync_WhenDisabled_SkipsTableWrite()
    {
        var logger = new RecordingLogger<CodeChangeLogService>();
        var service = CreateService(enabled: false, authenticated: true, logger);

        await service.LogPackageEventAsync(
            42, CodeChangeLogService.ChangeTypeUpload, "job.nupkg", "summary",
            TestContext.Current.CancellationToken);

        Assert.Equal(0, logger.ErrorCount);
    }

    [Fact]
    public async Task LogPackageEventAsync_WithoutAuthenticatedUser_SkipsTableWrite()
    {
        var logger = new RecordingLogger<CodeChangeLogService>();
        var service = CreateService(enabled: true, authenticated: false, logger);

        await service.LogPackageEventAsync(
            42, CodeChangeLogService.ChangeTypeUpload, "job.nupkg", "summary",
            TestContext.Current.CancellationToken);

        Assert.Equal(0, logger.ErrorCount);
    }

    [Fact]
    public async Task LogPackageEventAsync_TableFailure_IsBestEffort()
    {
        var logger = new RecordingLogger<CodeChangeLogService>();
        var service = CreateService(enabled: true, authenticated: true, logger);

        var exception = await Record.ExceptionAsync(() =>
            service.LogPackageEventAsync(
                42, CodeChangeLogService.ChangeTypeUpload, "job.nupkg", "summary",
                TestContext.Current.CancellationToken));

        Assert.Null(exception);
        Assert.True(logger.ErrorCount > 0);
    }

    [Fact]
    [Trait("Category", "Contract")]
    public void UploadDialog_UsesExpectedUploadHistoryAndResetContract()
    {
        var dialog = File.ReadAllText(RepoPaths.Src(
            "BlazorOrchestrator.Web", "Components", "Pages", "Dialogs", "JobDetailsDialog.razor"));

        Assert.Contains("Disabled=\"@IsPackageMutationBusy\"", dialog);
        Assert.Contains("private bool isRevertingPackage;", dialog);
        Assert.Contains("private bool IsPackageMutationBusy", dialog);
        Assert.Contains("hasLoadedEditorThisSession", dialog);
        Assert.Contains("DialogService.Confirm(", dialog);
        Assert.Contains("ResetLoadedPackageState();", dialog);
        Assert.Contains("PackageVersionSources.Upload", dialog);
        Assert.Contains("PackageVersionSources.EditorSave", dialog);
        Assert.Contains("PackageVersionSources.EditorRun", dialog);
        Assert.Contains("PackageVersionSources.Revert", dialog);
        Assert.Contains("RevertPackageVersion", dialog);
        Assert.Contains("DownloadPackageVersion", dialog);
        Assert.Contains("RefreshHistoryAsync", dialog);
        Assert.DoesNotContain("CodeChangeLogService.ChangeTypeUpload", dialog);
        Assert.DoesNotContain("Code loaded from package", dialog);
        Assert.Contains("change.HasSnapshot && !string.IsNullOrEmpty(change.SnapshotRowKey)", dialog);
        Assert.Contains("\"Upload\" => BadgeStyle.Success", dialog);
        Assert.Contains("\"CommunityImport\" => BadgeStyle.Info", dialog);
    }

    private static CodeChangeLogService CreateService(
        bool enabled,
        bool authenticated,
        ILogger<CodeChangeLogService> logger,
        Func<int, bool, Task<IReadOnlyList<TableEntity>>>? snapshotQuery = null)
    {
        const string connectionString =
            "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;" +
            "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;" +
            "TableEndpoint=http://127.0.0.1:1/devstoreaccount1";
        var options = new TableClientOptions
        {
            Retry = { MaxRetries = 0, NetworkTimeout = TimeSpan.FromSeconds(1) }
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CodeChangeLogging:Enabled"] = enabled.ToString()
            })
            .Build();

        var tables = new TableServiceClient(connectionString, options);
        var auth = new FixedAuthenticationStateProvider(authenticated);
        return snapshotQuery is null
            ? new CodeChangeLogService(tables, auth, logger, configuration)
            : new CodeChangeLogService(tables, auth, logger, configuration, snapshotQuery);
    }

    private static JobPackageVersion CreateVersion(
        string blobName,
        string source,
        DateTime createdUtc) =>
        new(
            42,
            $"2520000000000000000_{Guid.NewGuid():N}",
            blobName,
            blobName,
            source,
            2048,
            "user-1",
            "Test User",
            $"Note for {blobName}",
            null,
            createdUtc);

    private static DateTime Utc(int minute) =>
        new(2026, 12, 18, 10, minute, 0, DateTimeKind.Utc);

    private sealed class FixedAuthenticationStateProvider(bool authenticated)
        : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            ClaimsIdentity identity = authenticated
                ? new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "user-1"),
                        new Claim(ClaimTypes.Name, "Test User")
                    ],
                    "Test")
                : new ClaimsIdentity();

            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public int ErrorCount { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                ErrorCount++;
        }
    }
}
