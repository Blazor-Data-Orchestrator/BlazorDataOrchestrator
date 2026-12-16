using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using Azure.Data.Tables;
using BlazorOrchestrator.Web.Data.Data;
using BlazorOrchestrator.Web.Services;
using BlazorOrchestrator.Web.Services.Community;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class CommunityImportServiceTests
{
    [Fact]
    public async Task ImportAsync_Success_LogsOneCommunityImportEventAndDisablesJob()
    {
        await using var db = CreateDb();
        var packageBytes = CreatePackage();
        var (communityClient, clientState) = CreateCommunityClient("Acme.Job", "2.4.1", packageBytes);
        var jobService = new JobService(db, NullLogger<JobService>.Instance);
        var codeChangeLog = new RecordingCodeChangeLogService();
        var packageUploadCount = 0;
        var uploadFileName = "";
        var blobName = "42_stored-package.nupkg";

        var service = CreateService(
            communityClient,
            jobService,
            codeChangeLog,
            packageBytes,
            (jobId, stream, fileName) =>
            {
                packageUploadCount++;
                uploadFileName = fileName;
                return Task.FromResult(blobName);
            });

        var result = await service.ImportAsync(
            CreateRequest("Acme.Job", "2.4.1"),
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(1, packageUploadCount);
        Assert.Equal("Acme.Job.2.4.1.nupkg", uploadFileName);

        var job = Assert.Single(db.Jobs);
        Assert.Equal(job.Id, result.JobId);
        Assert.Equal(blobName, job.JobCodeFile);
        Assert.False(job.JobEnabled);
        Assert.False(job.JobQueued);

        var packageEvent = Assert.Single(codeChangeLog.Events);
        Assert.Equal(job.Id, packageEvent.JobId);
        Assert.Equal(CodeChangeLogService.ChangeTypeCommunityImport, packageEvent.ChangeType);
        Assert.Equal("Acme.Job.2.4.1.nupkg", packageEvent.FileName);
        Assert.Contains("Acme.Job", packageEvent.Summary);
        Assert.Contains("v2.4.1", packageEvent.Summary);
        Assert.Contains(blobName, packageEvent.Summary);
        Assert.Equal(1, clientState.SuccessfulInstallRecords);
    }

    [Fact]
    public async Task ImportAsync_PackagePersistenceFails_DoesNotWriteHistoryAndRollsBackJob()
    {
        await using var db = CreateDb();
        var packageBytes = CreatePackage();
        var (communityClient, clientState) = CreateCommunityClient("Acme.Job", "2.4.1", packageBytes);
        var jobService = new JobService(db, NullLogger<JobService>.Instance);
        var codeChangeLog = new RecordingCodeChangeLogService();
        var service = CreateService(
            communityClient,
            jobService,
            codeChangeLog,
            packageBytes,
            (_, _, _) => throw new IOException("Storage unavailable."));

        var result = await service.ImportAsync(
            CreateRequest("Acme.Job", "2.4.1"),
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Empty(codeChangeLog.Events);
        Assert.Empty(db.Jobs);
        Assert.Equal(1, clientState.FailedInstallRecords);
    }

    [Fact]
    public async Task ImportAsync_HistoryLoggingFails_StillCreatesDisabledJob()
    {
        await using var db = CreateDb();
        var packageBytes = CreatePackage();
        var (communityClient, _) = CreateCommunityClient("Acme.Job", "2.4.1", packageBytes);
        var jobService = new JobService(db, NullLogger<JobService>.Instance);
        var codeChangeLog = new RecordingCodeChangeLogService(throwOnLog: true);
        var service = CreateService(
            communityClient,
            jobService,
            codeChangeLog,
            packageBytes,
            (_, _, _) => Task.FromResult("stored.nupkg"));

        var result = await service.ImportAsync(
            CreateRequest("Acme.Job", "2.4.1"),
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Single(codeChangeLog.Events);
        var job = Assert.Single(db.Jobs);
        Assert.False(job.JobEnabled);
        Assert.False(job.JobQueued);
    }

    private static CommunityImportService CreateService(
        ICommunityClient communityClient,
        JobService jobService,
        RecordingCodeChangeLogService codeChangeLog,
        byte[] packageBytes,
        Func<int, Stream, string, Task<string>> uploadPackageAsync) =>
        new(
            communityClient,
            new FixedCommunitySettingsService(),
            jobService,
            uploadPackageAsync,
            codeChangeLog,
            new FixedHttpClientFactory(packageBytes),
            NullLogger<CommunityImportService>.Instance);

    private static CommunityImportRequest CreateRequest(string identifier, string version) => new()
    {
        PackageIdentifier = identifier,
        Version = version,
        JobName = "Imported Job",
        OrganizationId = 17
    };

    private static (ICommunityClient Client, RecordingCommunityClientProxy State) CreateCommunityClient(
        string identifier,
        string version,
        byte[] packageBytes)
    {
        var client = DispatchProxy.Create<ICommunityClient, RecordingCommunityClientProxy>();
        var state = (RecordingCommunityClientProxy)(object)client;
        state.Ticket = new CommunityDownloadTicket
        {
            PackageIdentifier = identifier,
            Version = version,
            DownloadUrl = "https://community.example/package.nupkg",
            FileSizeBytes = packageBytes.Length
        };
        return (client, state);
    }

    private static ApplicationDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"community-import-{Guid.NewGuid():N}")
            .Options);

    private static byte[] CreatePackage()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("Acme.Job.nuspec");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("<package><metadata><id>Acme.Job</id><version>2.4.1</version></metadata></package>");
        }

        return stream.ToArray();
    }

    private sealed class FixedCommunitySettingsService : ICommunitySettingsService
    {
        public Task<CommunityOptions> GetOptionsAsync(CancellationToken ct = default) =>
            Task.FromResult(new CommunityOptions { AllowImport = true });

        public Task SaveOptionsAsync(CommunityOptions options, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Invalidate()
        {
        }
    }

    private sealed class FixedHttpClientFactory(byte[] packageBytes) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new PackageResponseHandler(packageBytes));
    }

    private sealed class PackageResponseHandler(byte[] packageBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(packageBytes)
            });
    }

    private class RecordingCommunityClientProxy : DispatchProxy
    {
        public CommunityDownloadTicket? Ticket { get; set; }
        public int SuccessfulInstallRecords { get; private set; }
        public int FailedInstallRecords { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(ICommunityClient.GetDownloadTicketAsync):
                    return Task.FromResult(Ticket);
                case nameof(ICommunityClient.RecordInstallAsync):
                    if (args?[2] is true)
                    {
                        SuccessfulInstallRecords++;
                    }
                    else
                    {
                        FailedInstallRecords++;
                    }
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException($"Unexpected community client call: {targetMethod?.Name}");
            }
        }
    }

    private sealed class RecordingCodeChangeLogService(bool throwOnLog = false) : CodeChangeLogService(
        new TableServiceClient("UseDevelopmentStorage=true"),
        new UnauthenticatedStateProvider(),
        NullLogger<CodeChangeLogService>.Instance,
        new ConfigurationBuilder().Build())
    {
        public List<PackageEvent> Events { get; } = [];

        public override Task LogPackageEventAsync(
            int jobId,
            string changeType,
            string fileName,
            string summary,
            CancellationToken cancellationToken = default)
        {
            Events.Add(new PackageEvent(jobId, changeType, fileName, summary));
            return throwOnLog
                ? Task.FromException(new InvalidOperationException("History write failed."))
                : Task.CompletedTask;
        }
    }

    private sealed class UnauthenticatedStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed record PackageEvent(int JobId, string ChangeType, string FileName, string Summary);
}
