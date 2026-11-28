using Npgsql;

namespace Orchestrator.Poc;

public static class Schema
{
    public const string DefaultConnectionString =
        "Host=localhost;Port=55432;Username=postgres;Password=poc;Database=factory";

    public static NpgsqlDataSource CreateDataSource() =>
        NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("FACTORY_POC_DB") ?? DefaultConnectionString);

    public static async Task ResetAsync(NpgsqlDataSource db)
    {
        await using var cmd = db.CreateCommand(
            """
            DROP TABLE IF EXISTS step_executions, task_events, step_runs, tasks;

            CREATE TABLE tasks (
                id            bigserial PRIMARY KEY,
                project       text        NOT NULL,
                title         text        NOT NULL,
                source        text        NOT NULL,          -- manual | jira | github
                status        text        NOT NULL,          -- pending | active | waiting_human | done | stopped
                next_step     text,                          -- step to enqueue on admission
                waiting_kind  text,                          -- answers | plan_approval
                critic_round  int         NOT NULL DEFAULT 0,
                fix_count     int         NOT NULL DEFAULT 0,
                in_fix        boolean     NOT NULL DEFAULT false,
                stop_reason   text,
                scenario      jsonb       NOT NULL,
                expected      text        NOT NULL,          -- expected final status, for verification
                created_at    timestamptz NOT NULL DEFAULT clock_timestamp(),
                updated_at    timestamptz NOT NULL DEFAULT clock_timestamp()
            );

            CREATE TABLE step_runs (
                id           bigserial PRIMARY KEY,
                task_id      bigint      NOT NULL REFERENCES tasks(id),
                step         text        NOT NULL,
                status       text        NOT NULL,           -- queued | running | succeeded
                attempt      int         NOT NULL DEFAULT 0,
                lease_owner  text,
                lease_until  timestamptz,
                verdict      text,
                created_at   timestamptz NOT NULL DEFAULT clock_timestamp(),
                finished_at  timestamptz
            );
            CREATE INDEX step_runs_claim ON step_runs (status, id);

            -- Every physical execution of a step run, including the ones killed mid-way (finished_at stays null).
            CREATE TABLE step_executions (
                id           bigserial PRIMARY KEY,
                step_run_id  bigint      NOT NULL REFERENCES step_runs(id),
                worker       text        NOT NULL,
                attempt      int         NOT NULL,
                started_at   timestamptz NOT NULL DEFAULT clock_timestamp(),
                finished_at  timestamptz,
                outcome      text                            -- committed | lost_lease
            );

            CREATE TABLE task_events (
                id       bigserial PRIMARY KEY,
                task_id  bigint      NOT NULL REFERENCES tasks(id),
                at       timestamptz NOT NULL DEFAULT clock_timestamp(),
                kind     text        NOT NULL,
                step     text,
                detail   text,
                worker   text
            );
            """);
        await cmd.ExecuteNonQueryAsync();
    }
}
