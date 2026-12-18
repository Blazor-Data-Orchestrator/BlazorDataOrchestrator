using BlazorDataOrchestrator.Core.Services;
using Xunit;

namespace BlazorDataOrchestrator.Core.Tests;

public class JobPackageVersionStoreTests
{
    [Fact(DisplayName = "NewVersionId sorts newest first and has the required format")]
    public void NewVersionId_NewerTimestamp_SortsBeforeOlderAndMatchesFormat()
    {
        var older = JobPackageVersionStore.NewVersionId(
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newer = JobPackageVersionStore.NewVersionId(
            new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        Assert.True(string.CompareOrdinal(newer, older) < 0);
        Assert.True(JobPackageVersionStore.IsValidVersionId(newer));
        Assert.True(JobPackageVersionStore.IsValidVersionId(older));
    }

    [Fact(DisplayName = "IsValidVersionId accepts the required identifier format")]
    public void IsValidVersionId_ValidValue_ReturnsTrue()
    {
        Assert.True(JobPackageVersionStore.IsValidVersionId(
            "2517489160133000000_3f2a1234567890abcdef1234567890ab"));
    }

    [Theory(DisplayName = "IsValidVersionId rejects malformed identifiers")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("123456789012345678_1234567890abcdef1234567890abcdef")]
    [InlineData("1234567890123456789_ABCDEF1234567890ABCDEF1234567890")]
    [InlineData("1234567890123456789_1234567890abcdef1234567890abcdef\n")]
    [InlineData("../x")]
    [InlineData("'")]
    public void IsValidVersionId_InvalidValue_ReturnsFalse(string? versionId)
    {
        Assert.False(JobPackageVersionStore.IsValidVersionId(versionId));
    }

    [Fact(DisplayName = "SelectForPruning keeps the current fifth row and two newest rows")]
    public void SelectForPruning_CurrentFifth_MaxThree_PrunesThirdAndFourth()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, rows[4].BlobName, 3);

        Assert.Equal([rows[2], rows[3]], pruned);
        Assert.Equal(3, rows.Count - pruned.Count);
    }

    [Fact(DisplayName = "SelectForPruning keeps the current first row and two other newest rows")]
    public void SelectForPruning_CurrentFirst_MaxThree_PrunesFourthAndFifth()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, rows[0].BlobName, 3);

        Assert.Equal([rows[3], rows[4]], pruned);
    }

    [Fact(DisplayName = "SelectForPruning keeps the three newest rows when current is absent")]
    public void SelectForPruning_CurrentAbsent_KeepsThreeNewest()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, "not-present", 3);

        Assert.Equal([rows[3], rows[4]], pruned);
    }

    [Fact(DisplayName = "SelectForPruning with max one keeps only the current row")]
    public void SelectForPruning_MaxOne_KeepsOnlyCurrent()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, rows[4].BlobName, 1);

        Assert.Equal(rows.Take(4), pruned);
    }

    [Fact(DisplayName = "SelectForPruning with max zero keeps all rows")]
    public void SelectForPruning_MaxZero_PrunesNothing()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, rows[4].BlobName, 0);

        Assert.Empty(pruned);
    }

    [Fact(DisplayName = "SelectForPruning with max at least the count keeps all rows")]
    public void SelectForPruning_MaxAtLeastCount_PrunesNothing()
    {
        var rows = CreateRows(5);

        var pruned = JobPackageVersionStore.SelectForPruning(rows, rows[4].BlobName, 6);

        Assert.Empty(pruned);
    }

    [Fact(DisplayName = "ShouldDeleteBlob preserves a blob referenced by a kept row")]
    public void ShouldDeleteBlob_KeptRowUsesSameBlob_ReturnsFalse()
    {
        var pruned = CreateRow(5, "shared.nupkg");
        var kept = CreateRows(1);
        var withSharedBlob = kept[0] with { BlobName = "shared.nupkg" };

        Assert.False(JobPackageVersionStore.ShouldDeleteBlob(
            pruned,
            [withSharedBlob],
            null));
    }

    [Fact(DisplayName = "ShouldDeleteBlob preserves the current blob")]
    public void ShouldDeleteBlob_BlobIsCurrent_ReturnsFalse()
    {
        var pruned = CreateRow(5, "current.nupkg");

        Assert.False(JobPackageVersionStore.ShouldDeleteBlob(
            pruned,
            [],
            "current.nupkg"));
    }

    [Fact(DisplayName = "ShouldDeleteBlob deletes an unreferenced blob")]
    public void ShouldDeleteBlob_BlobIsUnreferenced_ReturnsTrue()
    {
        var pruned = CreateRow(5, "old.nupkg");

        Assert.True(JobPackageVersionStore.ShouldDeleteBlob(
            pruned,
            CreateRows(2),
            "current.nupkg"));
    }

    private static IReadOnlyList<JobPackageVersion> CreateRows(int count) =>
        Enumerable.Range(1, count)
            .Select(index => CreateRow(index, $"blob-{index}.nupkg"))
            .ToList();

    private static JobPackageVersion CreateRow(int index, string blobName) =>
        new(
            42,
            $"{index:D19}_{Guid.Empty:N}",
            blobName,
            $"package-{index}.nupkg",
            PackageVersionSources.Upload,
            index,
            null,
            null,
            null,
            null,
            new DateTime(2026, 1, index, 0, 0, 0, DateTimeKind.Utc));
}
