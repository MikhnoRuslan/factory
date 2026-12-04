using Factory.Data;

namespace Factory.Api.Api;

/// <summary>
/// How the reviewer did over the last days (T-038): tasks the critic reviewed, STOPs over rounds and returns to
/// Planning, the high remarks humans decided on in those STOPs and how many they overruled, critic rounds per task.
/// </summary>
public static class ReviewEndpoints
{
    private const int MaxDays = 365;

    public static void MapReviewEndpoints(this IEndpointRouteBuilder api) => api.MapGet("/review-metrics", GetAsync);

    private static async Task<ReviewMetricsDto> GetAsync(ApiReadRepository reads, string? projectId, int? days, CancellationToken cancellationToken)
    {
        var project = projectId is null ? (long?)null : TaskViews.ParseId(projectId, "project_unknown");
        var window = Math.Clamp(days ?? 14, 1, MaxDays);
        var stats = await reads.ReviewStatsAsync(project, DateTimeOffset.UtcNow.AddDays(-window), cancellationToken);
        return new ReviewMetricsDto(
            window, stats.Tasks, stats.RoundStops, stats.Replanned, stats.HighDecided, stats.HighOverruled, stats.RoundsPerTask, stats.RoundsToAccept);
    }
}
