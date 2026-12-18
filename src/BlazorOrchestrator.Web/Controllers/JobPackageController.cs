using BlazorDataOrchestrator.Core;
using BlazorDataOrchestrator.Core.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BlazorOrchestrator.Web.Controllers;

/// <summary>
/// API controller for handling job package downloads.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/job-package")]
public class JobPackageController : ControllerBase
{
    private readonly ILogger<JobPackageController> _logger;
    private readonly Func<int, Task<string?>> _getJobCodeFile;
    private readonly Func<int, Task<Stream?>> _downloadJobPackage;
    private readonly Func<int, Task<string>> _getJobName;
    private readonly Func<int, CancellationToken, Task<IReadOnlyList<JobPackageVersion>>> _getPackageVersions;
    private readonly Func<int, string, CancellationToken, Task<PackageVersionDownload?>> _downloadPackageVersion;

    public JobPackageController(
        JobManager jobManager,
        ILogger<JobPackageController> logger)
    {
        _logger = logger;
        _getJobCodeFile = jobManager.GetJobCodeFileAsync;
        _downloadJobPackage = jobManager.DownloadJobPackageAsync;
        _getJobName = async jobId =>
        {
            var job = await jobManager.GetJobAsync(jobId);
            return job?.JobName ?? $"Job{jobId}";
        };
        _getPackageVersions = jobManager.GetPackageVersionsAsync;
        _downloadPackageVersion = jobManager.DownloadPackageVersionAsync;
    }

    internal JobPackageController(
        ILogger<JobPackageController> logger,
        Func<int, Task<string?>> getJobCodeFile,
        Func<int, Task<Stream?>> downloadJobPackage,
        Func<int, Task<string>> getJobName,
        Func<int, CancellationToken, Task<IReadOnlyList<JobPackageVersion>>> getPackageVersions,
        Func<int, string, CancellationToken, Task<PackageVersionDownload?>> downloadPackageVersion)
    {
        _logger = logger;
        _getJobCodeFile = getJobCodeFile;
        _downloadJobPackage = downloadJobPackage;
        _getJobName = getJobName;
        _getPackageVersions = getPackageVersions;
        _downloadPackageVersion = downloadPackageVersion;
    }

    /// <summary>
    /// Downloads the code package for a specific job.
    /// GET /api/job-package/{jobId}/download
    /// </summary>
    /// <param name="jobId">The job ID</param>
    /// <returns>The .nupkg file as a download</returns>
    [HttpGet("{jobId:int}/download")]
    public async Task<IActionResult> DownloadPackage(int jobId)
    {
        try
        {
            _logger.LogInformation("Download requested for job package: {JobId}", jobId);

            // Get the job code file name for the Content-Disposition header
            var fileName = await _getJobCodeFile(jobId);
            if (string.IsNullOrEmpty(fileName))
            {
                _logger.LogWarning("No code package found for job: {JobId}", jobId);
                return NotFound(new { error = "No code package found for this job" });
            }

            // Download the package stream
            var packageStream = await _downloadJobPackage(jobId);
            if (packageStream == null)
            {
                _logger.LogWarning("Failed to download package for job: {JobId}", jobId);
                return NotFound(new { error = "Package not found in storage" });
            }

            // Build a friendly download filename: JobName_yyyyMMdd_HHmmss.nupkg
            var jobName = await _getJobName(jobId);
            var downloadFileName = BuildDownloadFileName(jobName, DateTime.UtcNow, ".nupkg");

            _logger.LogInformation("Successfully retrieved package for job: {JobId}, FileName: {FileName}", jobId, downloadFileName);
            
            return File(packageStream, "application/octet-stream", downloadFileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading package for job: {JobId}", jobId);
            return StatusCode(500, new { error = "An error occurred while downloading the package" });
        }
    }

    /// <summary>
    /// Downloads a specific historical package version for a job.
    /// </summary>
    /// <param name="jobId">The job ID.</param>
    /// <param name="versionId">The package version ID.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The historical .nupkg file as a download.</returns>
    [HttpGet("{jobId:int}/versions/{versionId}/download")]
    public async Task<IActionResult> DownloadPackageVersion(
        int jobId,
        string versionId,
        CancellationToken cancellationToken)
    {
        if (!JobPackageVersionStore.IsValidVersionId(versionId))
        {
            return BadRequest(new { error = "Invalid version id" });
        }

        PackageVersionDownload? download = null;
        var responseOwnsStream = false;

        try
        {
            _logger.LogInformation(
                "Download requested for package version {VersionId} of job {JobId}",
                versionId,
                jobId);

            download = await _downloadPackageVersion(jobId, versionId, cancellationToken);
            if (download is null)
            {
                var versions = await _getPackageVersions(jobId, cancellationToken);
                var versionExists = versions.Any(version =>
                    string.Equals(version.VersionId, versionId, StringComparison.Ordinal));

                if (!versionExists)
                {
                    _logger.LogWarning(
                        "Package version {VersionId} was not found for job {JobId}",
                        versionId,
                        jobId);
                    return NotFound(new { error = "Version not found" });
                }

                _logger.LogWarning(
                    "Package for version {VersionId} of job {JobId} is no longer in storage",
                    versionId,
                    jobId);
                return NotFound(new { error = "Package for this version is no longer in storage" });
            }

            var jobName = await _getJobName(jobId);
            var extension = Path.GetExtension(download.Version.BlobName);
            var downloadFileName = BuildDownloadFileName(
                jobName,
                download.Version.CreatedUtc,
                extension);

            var result = File(download.Content, "application/octet-stream", downloadFileName);
            responseOwnsStream = true;
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error downloading package version {VersionId} for job {JobId}",
                versionId,
                jobId);
            return StatusCode(500, new { error = "An error occurred while downloading the package" });
        }
        finally
        {
            if (download is not null && !responseOwnsStream)
            {
                await download.Content.DisposeAsync();
            }
        }
    }

    internal static string BuildDownloadFileName(
        string jobName,
        DateTime createdUtc,
        string extension)
    {
        var safeJobName = SanitizeFileNamePart(jobName);
        var safeExtension = SanitizeFileNamePart(extension);
        return $"{safeJobName}_{createdUtc:yyyyMMdd_HHmmss}{safeExtension}";
    }

    private static string SanitizeFileNamePart(string value)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        return string.Concat(value.Select(character =>
            invalidChars.Contains(character)
            || char.IsControl(character)
            || character is '/' or '\\' or '"' or ':'
                ? '_'
                : character));
    }
}
