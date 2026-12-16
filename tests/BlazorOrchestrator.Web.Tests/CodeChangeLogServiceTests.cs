using System.Security.Claims;
using Azure.Data.Tables;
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

        Assert.Contains("Disabled=\"@IsUploading\"", dialog);
        Assert.Contains("hasLoadedEditorThisSession", dialog);
        Assert.Contains("DialogService.Confirm(", dialog);
        Assert.Contains("ResetLoadedPackageState();", dialog);
        Assert.Contains("CodeChangeLogService.ChangeTypeUpload", dialog);
        Assert.Contains("change.HasSnapshot && !string.IsNullOrEmpty(change.SnapshotRowKey)", dialog);
        Assert.Contains("\"Upload\" => BadgeStyle.Success", dialog);
        Assert.Contains("\"CommunityImport\" => BadgeStyle.Info", dialog);
    }

    private static CodeChangeLogService CreateService(
        bool enabled,
        bool authenticated,
        ILogger<CodeChangeLogService> logger)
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

        return new CodeChangeLogService(
            new TableServiceClient(connectionString, options),
            new FixedAuthenticationStateProvider(authenticated),
            logger,
            configuration);
    }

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
