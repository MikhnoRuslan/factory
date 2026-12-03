using System.Collections.Concurrent;
using System.Text.Json;
using Factory.Data;
using Microsoft.AspNetCore.SignalR;
using Npgsql;

namespace Factory.Api.Api;

/// <summary>
/// Live updates for the UI (T-021, ADR-0015): one SignalR hub; every message is <c>event</c> with a
/// <see cref="LiveEventDto"/>, the UI's <c>LiveEvent</c>. Clients only listen.
/// </summary>
public sealed class LiveHub : Hub
{
    public const string Path = "/api/live";
    public const string Method = "event";
}

/// <summary>Sends live events to every connected client.</summary>
public sealed class LiveEvents(IHubContext<LiveHub> hub)
{
    public Task SendAsync(LiveEventDto live, CancellationToken cancellationToken = default) =>
        hub.Clients.All.SendAsync(LiveHub.Method, live, cancellationToken);

    public Task ProfileUpdatedAsync(long projectId, CancellationToken cancellationToken = default) =>
        SendAsync(new LiveEventDto("profile_updated", ProjectId: TaskViews.Id(projectId)), cancellationToken);
}

/// <summary>
/// Turns Factory DB notifications into live events: task transitions (<c>task_events</c>), agent log lines
/// (<c>agent_logs</c>), limit readings (<c>rate_limits</c>), project memory changes (<c>memory</c>), eval runs (<c>evals</c>) and readiness checks (<c>project_checks</c>). Notifications come on commit, so the UI never sees a
/// state that was rolled back. After a lost connection, what was missed meanwhile is unknown: every unfinished task
/// gets a <c>task_updated</c> (the UI refetches it, log included) and the limits a <c>limits_updated</c>.
/// </summary>
public sealed partial class LiveEventsBridge(
    NpgsqlDataSource dataSource, ApiReadRepository reads, LiveEvents live, ILogger<LiveEventsBridge> logger) : BackgroundService
{
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LimitsRefresh = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reconnected = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
                var pending = new ConcurrentQueue<NpgsqlNotificationEventArgs>();
                connection.Notification += (_, e) => pending.Enqueue(e);
                await using (var listen = new NpgsqlCommand(
                    $"LISTEN {TaskRepository.EventsChannel}; LISTEN {AgentRunRepository.LogsChannel}; LISTEN rate_limits; LISTEN {MemoryRepository.Channel}; LISTEN {EvalRepository.Channel}; LISTEN {ProjectCheckRepository.Channel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                }

                if (reconnected)
                {
                    await ResyncAsync(stoppingToken);
                }

                while (!stoppingToken.IsCancellationRequested)
                {
                    // A pause ends when its window resets, which no notification says: the limits are re-read now and then.
                    if (!await connection.WaitAsync(LimitsRefresh, stoppingToken))
                    {
                        await live.SendAsync(new LiveEventDto("limits_updated"), stoppingToken);
                    }
                    while (pending.TryDequeue(out var notification))
                    {
                        await DispatchAsync(notification, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or IOException)
            {
                LostConnection(e);
                reconnected = true;
                await Task.Delay(Reconnect, stoppingToken);
            }
        }
    }

    private async Task DispatchAsync(NpgsqlNotificationEventArgs notification, CancellationToken cancellationToken)
    {
        switch (notification.Channel)
        {
            case TaskRepository.EventsChannel when TaskOf(notification.Payload) is { } taskId:
                await live.SendAsync(new LiveEventDto("task_updated", TaskViews.Id(taskId)), cancellationToken);
                break;

            case AgentRunRepository.LogsChannel
                when TaskOf(notification.Payload) is { } taskId && Field(notification.Payload, "first_id") is { } first && Field(notification.Payload, "last_id") is { } last:
                // Each batch by its own id range: batches of one task written at once can commit out of order.
                foreach (var line in await reads.LogBatchAsync(taskId, first, last, cancellationToken))
                {
                    await live.SendAsync(new LiveEventDto("log_line", TaskViews.Id(taskId), TaskEndpoints.ToDto(line)), cancellationToken);
                }

                break;

            case "rate_limits":
                await live.SendAsync(new LiveEventDto("limits_updated"), cancellationToken);
                break;

            case MemoryRepository.Channel when Field(notification.Payload, "project_id") is { } projectId:
                await live.SendAsync(new LiveEventDto("memory_updated", ProjectId: TaskViews.Id(projectId)), cancellationToken);
                break;

            case ProjectCheckRepository.Channel when Field(notification.Payload, "project_id") is { } checkedProject:
                await live.SendAsync(new LiveEventDto("project_checked", ProjectId: TaskViews.Id(checkedProject)), cancellationToken);
                break;

            case EvalRepository.Channel when Field(notification.Payload, "run_id") is { } runId:
                await live.SendAsync(new LiveEventDto("eval_updated", RunId: TaskViews.Id(runId)), cancellationToken);
                break;
        }
    }

    private static long? TaskOf(string payload) => Field(payload, "task_id");

    private async Task ResyncAsync(CancellationToken cancellationToken)
    {
        foreach (var taskId in await reads.ActiveTasksAsync(cancellationToken))
        {
            await live.SendAsync(new LiveEventDto("task_updated", TaskViews.Id(taskId)), cancellationToken);
        }

        await live.SendAsync(new LiveEventDto("limits_updated"), cancellationToken);
    }

    private static long? Field(string payload, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.TryGetProperty(name, out var id) && id.TryGetInt64(out var value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live updates lost the Factory DB connection; reconnecting")]
    private partial void LostConnection(Exception error);
}
