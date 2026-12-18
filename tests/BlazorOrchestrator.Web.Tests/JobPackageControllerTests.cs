using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using BlazorDataOrchestrator.Core.Services;
using BlazorOrchestrator.Web.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BlazorOrchestrator.Web.Tests;

public class JobPackageControllerTests
{
    private const string ValidVersionId =
        "2517489160133000000_3f2a0000000000000000000000000000";

    [Fact]
    public async Task DownloadPackageVersion_InvalidId_ReturnsBadRequestWithoutLookup()
    {
        var lookups = 0;
        var controller = CreateController(
            downloadVersion: (_, _, _) =>
            {
                lookups++;
                return Task.FromResult<PackageVersionDownload?>(null);
            });

        var result = await controller.DownloadPackageVersion(
            42,
            "invalid",
            TestContext.Current.CancellationToken);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        AssertError(badRequest.Value, "Invalid version id");
        Assert.Equal(0, lookups);
    }

    [Fact]
    public async Task DownloadPackageVersion_MissingJobScopedRow_ReturnsVersionNotFound()
    {
        var controller = CreateController(
            getVersions: (jobId, _) =>
                Task.FromResult<IReadOnlyList<JobPackageVersion>>(
                    jobId == 42 ? [] : [CreateVersion(jobId: 7)]));

        var result = await controller.DownloadPackageVersion(
            42,
            ValidVersionId,
            TestContext.Current.CancellationToken);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        AssertError(notFound.Value, "Version not found");
    }

    [Fact]
    public async Task DownloadPackageVersion_MissingBlob_ReturnsStorageNotFound()
    {
        var controller = CreateController(
            getVersions: (_, _) =>
                Task.FromResult<IReadOnlyList<JobPackageVersion>>([CreateVersion()]));

        var result = await controller.DownloadPackageVersion(
            42,
            ValidVersionId,
            TestContext.Current.CancellationToken);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        AssertError(
            notFound.Value,
            "Package for this version is no longer in storage");
    }

    [Fact]
    public async Task DownloadPackageVersion_Success_UsesSafeHistoricalFilename()
    {
        var stream = new MemoryStream([1, 2, 3]);
        var version = CreateVersion() with
        {
            BlobName = "42/internal-server-name.zip",
            CreatedUtc = new DateTime(2026, 12, 17, 9, 30, 45, DateTimeKind.Utc)
        };
        var controller = CreateController(
            getJobName: _ => Task.FromResult("Ops/Shift:\"Night\"\r\n"),
            downloadVersion: (_, _, _) =>
                Task.FromResult<PackageVersionDownload?>(new(version, stream)));

        var result = await controller.DownloadPackageVersion(
            42,
            ValidVersionId,
            TestContext.Current.CancellationToken);

        var file = Assert.IsType<FileStreamResult>(result);
        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.Equal("Ops_Shift__Night____20261217_093045.zip", file.FileDownloadName);
        Assert.Same(stream, file.FileStream);
        await stream.DisposeAsync();
    }

    [Fact]
    public async Task DownloadPackageVersion_UnexpectedFailure_ReturnsGenericServerError()
    {
        var controller = CreateController(
            downloadVersion: (_, _, _) =>
                throw new InvalidOperationException("storage credentials and details"));

        var result = await controller.DownloadPackageVersion(
            42,
            ValidVersionId,
            TestContext.Current.CancellationToken);

        var serverError = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, serverError.StatusCode);
        AssertError(
            serverError.Value,
            "An error occurred while downloading the package");
    }

    [Fact]
    public async Task DownloadPackageVersion_AuthorizeMetadata_DeniesViewOnly()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorization()
            .BuildServiceProvider();
        var policyProvider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var method = typeof(JobPackageController).GetMethod(
            nameof(JobPackageController.DownloadPackageVersion))!;
        var authorizeData = typeof(JobPackageController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(method.GetCustomAttributes<AuthorizeAttribute>(inherit: true))
            .Cast<IAuthorizeData>();
        var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData);
        var route = Assert.Single(method.GetCustomAttributes<HttpGetAttribute>());
        var viewer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "ViewOnly")],
            "Test"));

        Assert.NotNull(policy);
        Assert.Equal(
            "{jobId:int}/versions/{versionId}/download",
            route.Template);
        Assert.False(
            (await authorization.AuthorizeAsync(
                viewer,
                resource: null,
                policy: policy)).Succeeded);
    }

    private static JobPackageController CreateController(
        Func<int, CancellationToken, Task<IReadOnlyList<JobPackageVersion>>>? getVersions = null,
        Func<int, string, CancellationToken, Task<PackageVersionDownload?>>? downloadVersion = null,
        Func<int, Task<string>>? getJobName = null) =>
        new(
            NullLogger<JobPackageController>.Instance,
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<Stream?>(null),
            getJobName ?? (_ => Task.FromResult("Job 42")),
            getVersions ?? ((_, _) =>
                Task.FromResult<IReadOnlyList<JobPackageVersion>>([])),
            downloadVersion ?? ((_, _, _) =>
                Task.FromResult<PackageVersionDownload?>(null)));

    private static JobPackageVersion CreateVersion(int jobId = 42) => new(
        jobId,
        ValidVersionId,
        $"{jobId}_server-name.nupkg",
        "client-name.nupkg",
        PackageVersionSources.Upload,
        3,
        null,
        null,
        null,
        null,
        DateTime.UtcNow);

    private static void AssertError(object? value, string expected)
    {
        var json = JsonSerializer.SerializeToElement(value);
        Assert.Equal(expected, json.GetProperty("error").GetString());
    }
}
