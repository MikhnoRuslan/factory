using Factory.Data.Migrations;
using Factory.Testing;
using Npgsql;

namespace Factory.Data.Tests;

public sealed class MigrationTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly string[] Tables =
    [
        "acceptance_reports", "agent_logs", "eval_case_results", "eval_runs", "human_actions", "issue_labels", "memory_candidates", "memory_events", "memory_fact_versions",
        "memory_facts", "memory_harvests", "memory_receipts", "notifications", "plan_drafts", "profile_repo_changes", "project_checks", "project_file_versions", "project_files",
        "project_notification_recipients", "project_profiles", "project_variables", "projects", "rate_limit_snapshots", "schema_migrations", "step_executions", "step_runs", "task_events", "tasks", "token_usage",
    ];

    private NpgsqlDataSource _db = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _db = NpgsqlDataSource.Create(await postgres.CreateDatabaseAsync());

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public void Embedded_migrations_are_numbered_from_one_without_gaps()
    {
        var versions = MigrationRunner.LoadEmbedded().Select(m => m.Version);

        Assert.Equal(Enumerable.Range(1, versions.Count()), versions);
    }

    [Fact]
    public async Task Applies_every_migration_to_an_empty_database()
    {
        var applied = await new MigrationRunner(_db).MigrateAsync(Ct);

        Assert.Equal(MigrationRunner.LoadEmbedded().Select(m => m.Version), applied);
        Assert.Equal(Tables, await ListTablesAsync());
    }

    [Fact]
    public async Task Second_run_applies_nothing_and_changes_nothing()
    {
        await new MigrationRunner(_db).MigrateAsync(Ct);
        var tablesBefore = await ListTablesAsync();

        var applied = await new MigrationRunner(_db).MigrateAsync(Ct);

        Assert.Empty(applied);
        Assert.Equal(tablesBefore, await ListTablesAsync());
    }

    [Fact]
    public async Task Concurrent_runners_apply_each_migration_once()
    {
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => new MigrationRunner(_db).MigrateAsync(Ct)));

        Assert.Equal(MigrationRunner.LoadEmbedded().Count, runs.Sum(r => r.Count));
        Assert.Equal((long)MigrationRunner.LoadEmbedded().Count, await ScalarAsync<long>("SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public async Task Applies_only_pending_migrations()
    {
        var first = new Migration(1, "first", "CREATE TABLE a (id int)");
        await new MigrationRunner(_db, [first]).MigrateAsync(Ct);

        var applied = await new MigrationRunner(_db, [first, new Migration(2, "second", "CREATE TABLE b (id int)")]).MigrateAsync(Ct);

        Assert.Equal([2], applied);
    }

    [Fact]
    public async Task Rejects_a_migration_edited_after_it_was_applied()
    {
        await new MigrationRunner(_db, [new Migration(1, "first", "CREATE TABLE a (id int)")]).MigrateAsync(Ct);

        var edited = new MigrationRunner(_db, [new Migration(1, "first", "CREATE TABLE a (id bigint)")]);

        await Assert.ThrowsAsync<MigrationChecksumException>(() => edited.MigrateAsync(Ct));
    }

    [Fact]
    public async Task Failed_migration_leaves_no_trace()
    {
        var broken = new MigrationRunner(_db, [new Migration(1, "broken", "CREATE TABLE a (id int); SELECT * FROM missing")]);

        await Assert.ThrowsAsync<PostgresException>(() => broken.MigrateAsync(Ct));

        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM schema_migrations"));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM pg_tables WHERE tablename = 'a'"));
    }

    [Fact]
    public void Checksum_ignores_line_endings()
    {
        Assert.Equal(
            new Migration(1, "x", "SELECT 1;\r\nSELECT 2;\r\n").Checksum,
            new Migration(1, "x", "SELECT 1;\nSELECT 2;\n").Checksum);
    }

    private async Task<string[]> ListTablesAsync()
    {
        await using var command = _db.CreateCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public' ORDER BY tablename");
        await using var reader = await command.ExecuteReaderAsync(Ct);

        var tables = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            tables.Add(reader.GetString(0));
        }

        return [.. tables];
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = _db.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }
}
