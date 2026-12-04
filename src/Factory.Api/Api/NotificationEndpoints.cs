using System.Globalization;
using System.Security.Claims;
using Factory.Api.Startup;
using Factory.Data;
using Factory.Domain.Notifications;
using Factory.Notifications;
using Microsoft.Extensions.Options;

namespace Factory.Api.Api;

// Mail when a task of the project waits for a human (T-014), in the shapes of src/Factory.Web/src/api/types.ts.

public sealed record NotificationRecipientDto(string Address, long UpdatedAt, string UpdatedBy);

public sealed record NotificationDto(
    string Id, string TaskId, string TaskTitle, string Kind, string Status, string? Reason, int Attempts,
    IReadOnlyList<string> Recipients, string? Error, long CreatedAt, long? FinishedAt);

/// <summary>
/// What the settings card shows: whether the factory sends mail at all (<c>Enabled</c>: Graph is configured) and from
/// which mailbox, the project's own recipients, the factory's fallback list, and the latest mails with their outcome.
/// </summary>
public sealed record ProjectNotificationsDto(
    bool Enabled, string? Sender, IReadOnlyList<NotificationRecipientDto> Recipients, IReadOnlyList<string> Fallback, bool NotifyTaskAuthor,
    IReadOnlyList<NotificationDto> Recent);

public sealed record SaveRecipientsInput(IReadOnlyList<string> Recipients);

public static class NotificationEndpoints
{
    /// <summary>How many of the latest mails the card lists.</summary>
    public const int RecentCount = 10;

    public static void MapNotificationEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/notifications", GetAsync);
        api.MapPut("/projects/{id}/notifications", SaveAsync);
    }

    private static async Task<ProjectNotificationsDto> GetAsync(
        string id, ProjectRepository projects, NotificationRepository notifications, IOptions<NotificationOptions> options,
        CancellationToken cancellationToken)
    {
        var projectId = await RequireProjectAsync(id, projects, cancellationToken);
        return await ViewAsync(projectId, await notifications.RecipientsAsync(projectId, cancellationToken), notifications, options.Value, cancellationToken);
    }

    private static async Task<ProjectNotificationsDto> SaveAsync(
        string id, SaveRecipientsInput input, ProjectRepository projects, NotificationRepository notifications,
        IOptions<NotificationOptions> options, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var projectId = await RequireProjectAsync(id, projects, cancellationToken);
        // A missing list would remove everybody: it is refused, not read as empty.
        if (input?.Recipients is null || input.Recipients.Any(r => r is null))
        {
            throw ApiException.Invalid("recipients_invalid");
        }

        try
        {
            var saved = await notifications.SaveRecipientsAsync(projectId, input.Recipients, Access.ActorOf(user), cancellationToken);
            return await ViewAsync(projectId, saved, notifications, options.Value, cancellationToken);
        }
        catch (RecipientsRejectedException e)
        {
            throw e.Address is null
                ? ApiException.Invalid(e.Code)
                : ApiException.Invalid(e.Code, new Dictionary<string, object> { ["address"] = e.Address });
        }
    }

    private static async Task<ProjectNotificationsDto> ViewAsync(
        long projectId, IReadOnlyList<StoredRecipient> recipients, NotificationRepository notifications, NotificationOptions options,
        CancellationToken cancellationToken)
    {
        var recent = await notifications.RecentAsync(projectId, RecentCount, cancellationToken);
        return new ProjectNotificationsDto(
            options.Enabled && options.IsConfigured,
            options.IsConfigured ? options.Graph.Sender!.Trim() : null,
            [.. recipients.Select(r => new NotificationRecipientDto(r.Address, r.UpdatedAt.ToUnixTimeMilliseconds(), r.UpdatedBy))],
            NotificationRecipients.Normalize(options.Recipients).Addresses,
            options.NotifyTaskAuthor,
            [.. recent.Select(n => new NotificationDto(
                n.Id.ToString(CultureInfo.InvariantCulture),
                n.TaskId.ToString(CultureInfo.InvariantCulture),
                n.TaskTitle,
                DbValues.WaitingKind.ToDb(n.Kind),
                DbValues.NotificationStatus.ToDb(n.Status),
                n.Skip is { } skip ? DbValues.NotificationSkip.ToDb(skip) : null,
                n.Attempts,
                n.Recipients,
                n.LastError,
                n.CreatedAt.ToUnixTimeMilliseconds(),
                n.FinishedAt?.ToUnixTimeMilliseconds()))]);
    }

    private static async Task<long> RequireProjectAsync(string id, ProjectRepository projects, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        return await projects.GetAsync(projectId, cancellationToken) is { EvalRunId: null }
            ? projectId
            : throw ApiException.NotFound("project_unknown", id);
    }
}
