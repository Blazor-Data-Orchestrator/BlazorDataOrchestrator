namespace BlazorOrchestrator.Web.Services;

public enum JobRunState
{
    Ready,
    Queued,
    Running,
    Error,
    Disabled
}

public sealed record JobRunSummary(
    int JobId,
    int LatestInstanceId,
    DateTime CreatedUtc,
    DateTime? UpdatedUtc,
    string? AgentId,
    bool HasError);

public sealed record JobRunSnapshot(
    int JobId,
    bool JobEnabled,
    DateTime? ScheduleLastRunUtc,
    JobRunSummary? Latest);

public static class JobRunStatusResolver
{
    public static JobRunState Resolve(bool jobEnabled, JobRunSummary? latest)
    {
        if (latest is null)
        {
            return jobEnabled ? JobRunState.Ready : JobRunState.Disabled;
        }

        if (latest.HasError)
        {
            return JobRunState.Error;
        }

        if (latest.UpdatedUtc is null)
        {
            return latest.AgentId is null ? JobRunState.Queued : JobRunState.Running;
        }

        return jobEnabled ? JobRunState.Ready : JobRunState.Disabled;
    }

    public static DateTime? ResolveLastRunUtc(JobRunSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        var latestCreatedUtc = snapshot.Latest?.CreatedUtc;
        if (latestCreatedUtc is null)
        {
            return snapshot.ScheduleLastRunUtc;
        }

        if (snapshot.ScheduleLastRunUtc is null)
        {
            return latestCreatedUtc;
        }

        return latestCreatedUtc > snapshot.ScheduleLastRunUtc
            ? latestCreatedUtc
            : snapshot.ScheduleLastRunUtc;
    }

    public static string ToDisplayText(JobRunState state) => state switch
    {
        JobRunState.Ready => "Ready",
        JobRunState.Queued => "Queued",
        JobRunState.Running => "Running",
        JobRunState.Error => "Error",
        JobRunState.Disabled => "Disabled",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };
}
