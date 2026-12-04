using Factory.Data;
using Factory.Domain;
using Factory.Domain.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Notifications;

/// <summary>What one pass of the sender did.</summary>
public sealed record NotificationPass(int Sent, int Retrying, int Failed, int Skipped);

/// <summary>
/// Empties the notification outbox (T-014): a mail whose waiting episode is over is skipped, the others go to the
/// project's recipients (or the factory's fallback list) and the author of a manual task. A failed attempt is tried
/// again after a pause that doubles from a minute up to an hour, <see cref="NotificationOptions.MaxAttempts"/> times.
/// </summary>
public sealed partial class NotificationSender(
    NotificationRepository notifications, IMailSender mail, IOptions<NotificationOptions> options, ILogger<NotificationSender> logger)
{
    /// <summary>How many mails one pass sends at most.</summary>
    private const int Batch = 20;

    /// <summary>A claimed mail is tried again after this when the worker dies before it marks it.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    public static TimeSpan Backoff(int failedAttempts, TimeSpan? retryAfter = null)
    {
        var delay = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Max(0, failedAttempts - 1))));
        return retryAfter is { } asked && asked > delay ? asked : delay;
    }

    public async Task<NotificationPass> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            // E-mail is off: these episodes get no mail, now or after the settings appear.
            return new NotificationPass(0, 0, 0, await notifications.SkipPendingAsync(NotificationSkip.NotConfigured, cancellationToken));
        }

        int sent = 0, retrying = 0, failed = 0, skipped = 0;
        for (var i = 0; i < Batch; i++)
        {
            // One at a time: the lease covers only the mail being sent, and the episode check is fresh when it goes.
            if (await notifications.ClaimAsync(1, Lease, cancellationToken) is not [var notification])
            {
                break;
            }

            if (!notification.StillWaiting)
            {
                await notifications.MarkSkippedAsync(notification.Id, NotificationSkip.NoLongerWaiting, cancellationToken);
                skipped++;
                continue;
            }

            var project = (await notifications.RecipientsAsync(notification.ProjectId, cancellationToken)).Select(r => r.Address).ToList();
            var author = settings.NotifyTaskAuthor && notification.Source == TaskSource.Manual ? notification.Author : null;
            var to = NotificationRecipients.For(project, NotificationRecipients.Normalize(settings.Recipients).Addresses, author);
            if (to.Count == 0)
            {
                await notifications.MarkSkippedAsync(notification.Id, NotificationSkip.NoRecipients, cancellationToken);
                LogNoRecipients(notification.TaskId, notification.ProjectName);
                skipped++;
                continue;
            }

            var message = NotificationMail.Compose(notification, to, settings.TaskUrl(notification.TaskId), settings.Language);
            try
            {
                await mail.SendAsync(message, cancellationToken);
                await notifications.MarkSentAsync(notification.Id, to, cancellationToken);
                LogSent(notification.TaskId, to.Count);
                sent++;
            }
            catch (MailException e)
            {
                var attempts = notification.Attempts + 1;
                var retryIn = !e.Permanent && attempts < settings.MaxAttempts ? Backoff(attempts, e.RetryAfter) : (TimeSpan?)null;
                await notifications.MarkAttemptFailedAsync(notification.Id, to, e.Message, retryIn, cancellationToken);
                if (retryIn is { } delay)
                {
                    LogRetrying(e, notification.TaskId, attempts, delay);
                    retrying++;
                }
                else
                {
                    LogFailed(e, notification.TaskId, attempts);
                    failed++;
                }
            }
        }

        return new NotificationPass(sent, retrying, failed, skipped);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail about waiting task {TaskId} sent to {Count} recipients")]
    private partial void LogSent(long taskId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No mail about waiting task {TaskId}: project {Project} names no recipients and Factory:Notifications:Recipients is empty")]
    private partial void LogNoRecipients(long taskId, string project);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail about waiting task {TaskId} failed (attempt {Attempt}); next try in {Delay}")]
    private partial void LogRetrying(Exception exception, long taskId, int attempt, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail about waiting task {TaskId} failed for good after {Attempts} attempts")]
    private partial void LogFailed(Exception exception, long taskId, int attempts);
}

/// <summary>Runs <see cref="NotificationSender"/> every <see cref="NotificationOptions.Interval"/>.</summary>
public sealed partial class NotificationWorker(NotificationSender sender, IOptions<NotificationOptions> options, ILogger<NotificationWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            LogDisabled();
            return;
        }

        if (settings.IsConfigured)
        {
            var from = settings.Graph.Sender!.Trim();
            LogStarted(from, settings.Interval);
            if (settings.TaskUrl(0) is null)
            {
                LogNoLink();
            }
        }
        else
        {
            LogNotConfigured();
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await sender.RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // A database outage must not end the worker: the next pass retries.
                LogPassFailed(e);
            }

            await Task.Delay(settings.Interval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Notifications by e-mail from {Sender}: the outbox is checked every {Interval}")]
    private partial void LogStarted(string sender, TimeSpan interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notifications by e-mail are off: Factory:Notifications:Graph is not set")]
    private partial void LogNotConfigured();

    [LoggerMessage(Level = LogLevel.Information, Message = "The notification worker is disabled (Factory:Notifications:Enabled = false)")]
    private partial void LogDisabled();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Factory:Url is not set: mails name the task without a link to its screen")]
    private partial void LogNoLink();

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification pass failed; will retry")]
    private partial void LogPassFailed(Exception exception);
}

public static class NotificationServiceCollectionExtensions
{
    /// <summary>
    /// Mail when a task waits for a human: options from <see cref="NotificationOptions.Section"/> (<paramref name="configure"/>
    /// fills in what comes from elsewhere: the tenant of <c>Factory:Auth</c>, <c>Factory:Url</c>), the Graph sender, the
    /// worker and the readiness item. Needs Factory DB.
    /// </summary>
    public static IServiceCollection AddFactoryNotifications(this IServiceCollection services, Action<NotificationOptions>? configure = null)
    {
        var builder = services.AddOptions<NotificationOptions>().BindConfiguration(NotificationOptions.Section);
        if (configure is not null)
        {
            builder.PostConfigure(configure);
        }

        builder.ValidateOnStart();
        services.AddSingleton<IValidateOptions<NotificationOptions>, NotificationOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<NotificationRepository>();
        services.AddHttpClient(GraphMailSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
        services.TryAddSingleton<IMailSender, GraphMailSender>();
        services.AddSingleton<NotificationSender>();
        services.AddHostedService<NotificationWorker>();
        services.AddSingleton<Domain.Readiness.IReadinessCheck, NotificationReadiness>();
        return services;
    }
}
