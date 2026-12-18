using System.Globalization;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;

namespace BlazorDataOrchestrator.Core.Services;

public static class PackageVersionSources
{
    public const string Upload = "Upload";
    public const string EditorSave = "EditorSave";
    public const string EditorRun = "EditorRun";
    public const string CommunityImport = "CommunityImport";
    public const string DesignerUpload = "DesignerUpload";
    public const string Revert = "Revert";
    public const string Baseline = "Baseline";
}

public sealed record PackageVersionContext(
    string Source,
    string? UserId = null,
    string? UserName = null,
    string? Note = null,
    string? RevertedFromVersionId = null);

public sealed record JobPackageVersion(
    int JobId,
    string VersionId,
    string BlobName,
    string OriginalFileName,
    string Source,
    long? SizeBytes,
    string? UserId,
    string? UserName,
    string? Note,
    string? RevertedFromVersionId,
    DateTime CreatedUtc);

public sealed record PackageVersionDownload(JobPackageVersion Version, Stream Content);

internal interface IJobPackageVersionStore
{
    Task AddAsync(JobPackageVersion version, CancellationToken ct = default);
    Task<IReadOnlyList<JobPackageVersion>> ListAsync(int jobId, CancellationToken ct = default);
    Task<JobPackageVersion?> GetAsync(int jobId, string versionId, CancellationToken ct = default);
    Task<bool> ExistsForBlobAsync(int jobId, string blobName, CancellationToken ct = default);
    Task DeleteRowAsync(int jobId, string versionId, CancellationToken ct = default);
}

public sealed partial class JobPackageVersionStore : IJobPackageVersionStore
{
    public const string TableName = "JobPackageVersions";

    private readonly TableServiceClient _tables;

    public JobPackageVersionStore(TableServiceClient tables, BlobContainerClient packages)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(packages);
        _tables = tables;
    }

    public static string NewVersionId(DateTime createdUtc)
    {
        long inverseTicks = DateTime.MaxValue.Ticks - createdUtc.Ticks;
        return FormattableString.Invariant($"{inverseTicks:D19}_{Guid.NewGuid():N}");
    }

    public static bool IsValidVersionId(string? versionId) =>
        versionId is { Length: 52 } && VersionIdRegex().IsMatch(versionId);

    public static IReadOnlyList<JobPackageVersion> SelectForPruning(
        IReadOnlyList<JobPackageVersion> newestFirst,
        string? currentBlobName,
        int maxVersions)
    {
        ArgumentNullException.ThrowIfNull(newestFirst);

        if (maxVersions <= 0 || newestFirst.Count <= maxVersions)
        {
            return [];
        }

        var kept = new bool[newestFirst.Count];
        var keptCount = 0;
        var currentIndex = -1;

        for (var index = 0; index < newestFirst.Count; index++)
        {
            if (string.Equals(newestFirst[index].BlobName, currentBlobName, StringComparison.Ordinal))
            {
                currentIndex = index;
                kept[index] = true;
                keptCount = 1;
                break;
            }
        }

        for (var index = 0; index < newestFirst.Count && keptCount < maxVersions; index++)
        {
            if (index == currentIndex || kept[index])
            {
                continue;
            }

            kept[index] = true;
            keptCount++;
        }

        var pruned = new List<JobPackageVersion>(newestFirst.Count - keptCount);
        for (var index = 0; index < newestFirst.Count; index++)
        {
            if (!kept[index])
            {
                pruned.Add(newestFirst[index]);
            }
        }

        return pruned;
    }

    public static bool ShouldDeleteBlob(
        JobPackageVersion pruned,
        IEnumerable<JobPackageVersion> kept,
        string? currentBlobName)
    {
        ArgumentNullException.ThrowIfNull(pruned);
        ArgumentNullException.ThrowIfNull(kept);

        return !string.Equals(pruned.BlobName, currentBlobName, StringComparison.Ordinal)
            && !kept.Any(version =>
                string.Equals(version.BlobName, pruned.BlobName, StringComparison.Ordinal));
    }

    public async Task AddAsync(JobPackageVersion version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(version);

        var table = _tables.GetTableClient(TableName);
        await table.CreateIfNotExistsAsync(ct);

        var entity = new TableEntity(
            version.JobId.ToString(CultureInfo.InvariantCulture),
            version.VersionId)
        {
            ["BlobName"] = version.BlobName,
            ["OriginalFileName"] = version.OriginalFileName,
            ["Source"] = version.Source,
            ["CreatedUtc"] = new DateTimeOffset(DateTime.SpecifyKind(version.CreatedUtc, DateTimeKind.Utc))
        };

        AddIfNotNull(entity, "SizeBytes", version.SizeBytes);
        AddIfNotNull(entity, "UserId", version.UserId);
        AddIfNotNull(entity, "UserName", version.UserName);
        AddIfNotNull(entity, "Note", Truncate(version.Note, 1000));
        AddIfNotNull(entity, "RevertedFromVersionId", version.RevertedFromVersionId);

        await table.AddEntityAsync(entity, ct);
    }

    public async Task<IReadOnlyList<JobPackageVersion>> ListAsync(
        int jobId,
        CancellationToken ct = default)
    {
        var table = _tables.GetTableClient(TableName);
        var versions = new List<JobPackageVersion>();
        var filter = $"PartitionKey eq '{jobId.ToString(CultureInfo.InvariantCulture)}'";

        try
        {
            await foreach (var entity in table.QueryAsync<TableEntity>(
                filter: filter,
                cancellationToken: ct))
            {
                versions.Add(Map(version: entity, jobId));
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return [];
        }

        return versions
            .OrderBy(version => version.VersionId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<JobPackageVersion?> GetAsync(
        int jobId,
        string versionId,
        CancellationToken ct = default)
    {
        if (!IsValidVersionId(versionId))
        {
            return null;
        }

        var table = _tables.GetTableClient(TableName);

        try
        {
            var response = await table.GetEntityIfExistsAsync<TableEntity>(
                jobId.ToString(CultureInfo.InvariantCulture),
                versionId,
                cancellationToken: ct);

            return response.HasValue && response.Value is not null
                ? Map(response.Value, jobId)
                : null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> ExistsForBlobAsync(
        int jobId,
        string blobName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(blobName))
        {
            return false;
        }

        var versions = await ListAsync(jobId, ct);
        return versions.Any(version =>
            string.Equals(version.BlobName, blobName, StringComparison.Ordinal));
    }

    public async Task DeleteRowAsync(
        int jobId,
        string versionId,
        CancellationToken ct = default)
    {
        if (!IsValidVersionId(versionId))
        {
            return;
        }

        var table = _tables.GetTableClient(TableName);
        try
        {
            await table.DeleteEntityAsync(
                jobId.ToString(CultureInfo.InvariantCulture),
                versionId,
                ETag.All,
                ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
        }
    }

    private static JobPackageVersion Map(TableEntity version, int jobId)
    {
        var createdUtc = version.GetDateTimeOffset("CreatedUtc")?.UtcDateTime
            ?? version.Timestamp?.UtcDateTime
            ?? DateTime.MinValue;

        return new JobPackageVersion(
            jobId,
            version.RowKey,
            version.GetString("BlobName") ?? string.Empty,
            version.GetString("OriginalFileName") ?? string.Empty,
            version.GetString("Source") ?? string.Empty,
            version.GetInt64("SizeBytes"),
            version.GetString("UserId"),
            version.GetString("UserName"),
            version.GetString("Note"),
            version.GetString("RevertedFromVersionId"),
            createdUtc);
    }

    private static void AddIfNotNull(TableEntity entity, string propertyName, object? value)
    {
        if (value is not null)
        {
            entity[propertyName] = value;
        }
    }

    private static string? Truncate(string? value, int maximumLength) =>
        value is null || value.Length <= maximumLength ? value : value[..maximumLength];

    [GeneratedRegex(
        @"^[0-9]{19}_[0-9a-f]{32}$",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex VersionIdRegex();
}
