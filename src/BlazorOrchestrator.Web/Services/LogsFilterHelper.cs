namespace BlazorOrchestrator.Web.Services;

internal sealed record LogFilterOption(int Value, string Text);

internal static class LogsFilterHelper
{
    internal static IReadOnlyList<int> ResolveJobIds(
        int? jobId,
        int? groupId,
        IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob)
    {
        if (jobId.HasValue)
        {
            if (!groupId.HasValue || IsJobInGroup(jobId.Value, groupId.Value, groupIdsByJob))
                return [jobId.Value];

            return [];
        }

        if (!groupId.HasValue)
            return [];

        return groupIdsByJob
            .Where(entry => entry.Value.Contains(groupId.Value))
            .Select(entry => entry.Key)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    internal static IReadOnlyList<LogFilterOption> JobOptionsForGroup(
        int? groupId,
        IReadOnlyDictionary<int, string> jobNames,
        IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob)
    {
        return jobNames
            .Where(entry => !groupId.HasValue || IsJobInGroup(entry.Key, groupId.Value, groupIdsByJob))
            .Select(entry => new LogFilterOption(entry.Key, entry.Value))
            .OrderBy(option => option.Text, StringComparer.OrdinalIgnoreCase)
            .ThenBy(option => option.Value)
            .ToList();
    }

    internal static int? KeepJobIfInGroup(
        int? jobId,
        int? groupId,
        IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob)
    {
        if (!jobId.HasValue || !groupId.HasValue || IsJobInGroup(jobId.Value, groupId.Value, groupIdsByJob))
            return jobId;

        return null;
    }

    internal static string FormatGroupNames(IEnumerable<string>? names)
    {
        if (names is null)
            return "—";

        var normalizedNames = names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToList();

        return normalizedNames.Count == 0
            ? "—"
            : string.Join(", ", normalizedNames);
    }

    private static bool IsJobInGroup(
        int jobId,
        int groupId,
        IReadOnlyDictionary<int, IReadOnlyList<int>> groupIdsByJob)
    {
        return groupIdsByJob.TryGetValue(jobId, out var groupIds)
            && groupIds.Contains(groupId);
    }
}
