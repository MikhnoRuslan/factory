using Factory.Data;
using Factory.Data.Migrations;
using Factory.Domain;
using Factory.Domain.Notifications;
using Factory.Domain.Readiness;
using Factory.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Factory.Notifications.Tests;

/// <summary>The outbox worker: one mail per waiting episode, retries with backoff, nothing for an episode that is over.</summary>
public sealed class NotificationSenderTests(PostgresFixture postgres) : IAsyncLifetime
{
    private NpgsqlDataSource _dataSource = null!;
    private NotificationRepository _notifications = null!;
    private readonly FakeMailSender _mail = new();
    private long _project;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _dataSource = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());
        await new MigrationRunner(_dataSource).MigrateAsync(Ct);
        _notifications = new NotificationRepository(_dataSource);
        _project = (await new ProjectRepository(_dataSource).AddAsync(
            new NewProject("orders-api", "#4f7cff", Scm.GitHub, "https://github.com/acme/orders-api", "main"), ProfileSource.Default, "{}",
            cancellationToken: Ct)).Id;
    }

    public async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private NotificationSender Sender(NotificationOptions? options = null) =>
        new(_notifications, _mail, OptionsOf.Create(options ?? FakeGraph.Options()), NullLogger<NotificationSender>.Instance);

    /// <summary>A manual task created by <paramref name="author"/> that waits for answers, with its queued mail.</summary>
    private async Task<long> WaitingTaskAsync(string author = "alice@acme.example")
    {
        var (task, _) = await new TaskRepository(_dataSource).AddAsync(
            new NewTask(_project, TaskSource.Manual, null, "Retry failed payments", "Add retries", author), Ct);
        await ExecuteAsync(
            $$$"""
            UPDATE tasks SET status = 'waiting_human', waiting_kind = 'answers',
                             waiting = '{"result":{"questions":[{"id":"q1","text":"REST or gRPC?"}]}}' WHERE id = {{{task.Id}}};
            WITH e AS (INSERT INTO task_events (task_id, kind, actor) VALUES ({{{task.Id}}}, 'waiting_human', 'orchestrator') RETURNING id)
            INSERT INTO notifications (task_id, event_id, waiting_kind) SELECT {{{task.Id}}}, id, 'answers' FROM e;
            """);
        return task.Id;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<NotificationRecord> OnlyAsync() => Assert.Single(await _notifications.RecentAsync(_project, 10, Ct));

    [Fact]
    public async Task Sends_once_to_the_project_list_and_the_author_of_a_manual_task()
    {
        await WaitingTaskAsync();
        await _notifications.SaveRecipientsAsync(_project, ["lead@acme.example", "Alice@acme.example"], "local", Ct);

        var first = await Sender().RunOnceAsync(Ct);
        var second = await Sender().RunOnceAsync(Ct);

        Assert.Equal(new NotificationPass(1, 0, 0, 0), first);
        Assert.Equal(new NotificationPass(0, 0, 0, 0), second);
        var mail = Assert.Single(_mail.Sent);
        Assert.Equal(["Alice@acme.example", "lead@acme.example"], mail.To);
        Assert.Contains("REST or gRPC?", mail.Html, StringComparison.Ordinal);
        var record = await OnlyAsync();
        Assert.Equal((NotificationStatus.Sent, 1, (IReadOnlyList<string>)["Alice@acme.example", "lead@acme.example"]), (record.Status, record.Attempts, record.Recipients));
    }

    [Fact]
    public async Task The_fallback_list_serves_a_project_without_recipients()
    {
        await WaitingTaskAsync(author: "local");
        var options = FakeGraph.Options();
        options.Recipients = ["team@acme.example"];

        await Sender(options).RunOnceAsync(Ct);

        Assert.Equal(["team@acme.example"], Assert.Single(_mail.Sent).To);
    }

    [Fact]
    public async Task A_failed_attempt_is_retried_later_and_fails_for_good_after_the_last_one()
    {
        await WaitingTaskAsync();
        _mail.Failure = new MailException("Graph is down");
        var options = FakeGraph.Options();
        options.MaxAttempts = 2;

        Assert.Equal(new NotificationPass(0, 1, 0, 0), await Sender(options).RunOnceAsync(Ct));
        var retrying = await OnlyAsync();
        Assert.Equal((NotificationStatus.Pending, 1, "Graph is down"), (retrying.Status, retrying.Attempts, retrying.LastError));
        // Not due yet: the pause is a minute.
        Assert.Equal(new NotificationPass(0, 0, 0, 0), await Sender(options).RunOnceAsync(Ct));

        await ExecuteAsync("UPDATE notifications SET next_attempt_at = now()");
        Assert.Equal(new NotificationPass(0, 0, 1, 0), await Sender(options).RunOnceAsync(Ct));
        var failed = await OnlyAsync();
        Assert.Equal((NotificationStatus.Failed, 2), (failed.Status, failed.Attempts));
        Assert.NotNull(failed.FinishedAt);
    }

    [Fact]
    public async Task An_episode_that_is_over_or_a_factory_without_graph_sends_nothing()
    {
        var task = await WaitingTaskAsync();
        await ExecuteAsync($"UPDATE tasks SET status = 'running', waiting_kind = NULL, waiting = NULL WHERE id = {task}");

        await Sender().RunOnceAsync(Ct);
        Assert.Equal((NotificationStatus.Skipped, NotificationSkip.NoLongerWaiting), ((await OnlyAsync()).Status, (await OnlyAsync()).Skip));

        await ExecuteAsync("DELETE FROM notifications");
        await WaitingTaskAsync();
        var off = await Sender(new NotificationOptions()).RunOnceAsync(Ct);

        Assert.Equal(1, off.Skipped);
        Assert.Equal(NotificationSkip.NotConfigured, (await OnlyAsync()).Skip);
        Assert.Empty(_mail.Sent);
    }

    [Fact]
    public async Task Nobody_to_write_to_is_a_skip_not_a_failure()
    {
        await WaitingTaskAsync(author: "local");

        Assert.Equal(new NotificationPass(0, 0, 0, 1), await Sender().RunOnceAsync(Ct));
        Assert.Equal(NotificationSkip.NoRecipients, (await OnlyAsync()).Skip);
    }

    [Fact]
    public async Task Recipients_are_validated_and_keep_who_added_them()
    {
        await _notifications.SaveRecipientsAsync(_project, ["a@acme.example", " b@acme.example "], "alice", Ct);
        var saved = await _notifications.SaveRecipientsAsync(_project, ["a@acme.example", "c@acme.example", "A@acme.example"], "bob", Ct);

        Assert.Equal([("a@acme.example", "alice"), ("c@acme.example", "bob")], saved.Select(r => (r.Address, r.UpdatedBy)));
        var refused = await Assert.ThrowsAsync<RecipientsRejectedException>(() =>
            _notifications.SaveRecipientsAsync(_project, ["Bob <bob@acme.example>"], "bob", Ct));
        Assert.Equal(("recipient_invalid", "Bob <bob@acme.example>"), (refused.Code, refused.Address));
    }

    [Fact]
    public async Task Readiness_says_whether_mail_can_go_out_and_to_whom()
    {
        var project = new Project(_project, "orders-api", "#4f7cff", Scm.GitHub, "https://github.com/acme/orders-api", "main", default, default);
        var context = new ReadinessContext(project, null!, "", "abc", "");

        var off = await new NotificationReadiness(_mail, _notifications, OptionsOf.Create(new NotificationOptions())).CheckAsync(context, Ct);
        var on = await new NotificationReadiness(_mail, _notifications, OptionsOf.Create(FakeGraph.Options())).CheckAsync(context, Ct);
        _mail.Access = new MailAccess(false);
        await _notifications.SaveRecipientsAsync(_project, ["lead@acme.example"], "local", Ct);
        var refused = await new NotificationReadiness(_mail, _notifications, OptionsOf.Create(FakeGraph.Options())).CheckAsync(context, Ct);

        Assert.Equal([(ReadinessStatus.Off, "mail_not_configured")], off.Select(i => (i.Status, i.Code)));
        Assert.Equal([(ReadinessStatus.Ok, "mail_can_send"), (ReadinessStatus.Warning, "recipients_none")], on.Select(i => (i.Status, i.Code)));
        Assert.Equal([(ReadinessStatus.Warning, "mail_send_not_in_token"), (ReadinessStatus.Ok, "recipients_project")], refused.Select(i => (i.Status, i.Code)));
    }
}
