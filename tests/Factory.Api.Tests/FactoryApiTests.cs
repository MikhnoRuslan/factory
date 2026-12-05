using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Testing;
using Factory.Workspace;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Factory.Api.Tests;

/// <summary>The Factory API against a real Factory DB (T-021): the shapes and codes of the UI's contract.</summary>
public sealed class FactoryApiTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private string _root = null!;
    private string _origin = null!;
    private FactoryAppFactory _app = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(Path.GetTempPath(), "factory-api-" + Guid.NewGuid().ToString("N")[..8]);
        _origin = await CreateOriginAsync(Path.Combine(_root, "orders-api.git"));
        _app = new FactoryAppFactory(await postgres.CreateDatabaseAsync(), migrate: true, liveEvents: true, dataDirectory: Path.Combine(_root, "data"));
        _client = _app.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Repository_is_inspected_then_connected_with_the_default_profile()
    {
        var info = await PostJsonAsync("/api/projects/inspect", new { repoUrl = _origin });

        Assert.Equal(("orders-api", "main", false, true), (info.GetProperty("name").GetString(), info.GetProperty("defaultBranch").GetString(),
            info.GetProperty("hasFactoryProfile").GetBoolean(), info.GetProperty("hasAgentsMd").GetBoolean()));
        Assert.Equal(["develop", "main"], info.GetProperty("branches").EnumerateArray().Select(b => b.GetString()).Order());

        var project = await CreateProjectAsync(maxParallel: 3);
        Assert.Equal(("orders-api", "auto_merge", 3), (project.GetProperty("name").GetString(), project.GetProperty("mergePolicy").GetString(),
            project.GetProperty("maxParallel").GetInt32()));
        var listed = await GetJsonAsync("/api/projects");
        Assert.Equal(project.GetProperty("id").GetString(), Assert.Single(listed.EnumerateArray().ToList()).GetProperty("id").GetString());

        // A path on this machine is a local working copy: no pull requests, its tasks end with a branch pushed into it.
        Assert.Equal("local", info.GetProperty("scm").GetString());
        var profile = await GetJsonAsync($"/api/projects/{project.GetProperty("id").GetString()}/profile");
        Assert.False(profile.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "publish").GetProperty("enabled").GetBoolean());

        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/projects/inspect", new { repoUrl = _origin }, Ct), HttpStatusCode.Conflict, "repo_already_connected");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/projects/inspect", new { repoUrl = "ftp://example.com/x" }, Ct), HttpStatusCode.BadRequest, "repo_url_invalid");
    }

    [Fact]
    public async Task Project_memory_is_served_in_the_ui_shapes_with_its_codes()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var lint = await _client.PostAsync($"/api/projects/{projectId}/memory/lint", null, Ct);
        Assert.Equal(HttpStatusCode.OK, lint.StatusCode);
        Assert.Equal("""{"checked":0,"flagged":0}""", await lint.Content.ReadAsStringAsync(Ct));
        await AssertProblemAsync(await _client.PostAsync("/api/projects/999/memory/lint", null, Ct), HttpStatusCode.NotFound, "project_unknown");

        string[] scope = ["src/**", " "];
        var fact = await PostJsonAsync($"/api/projects/{projectId}/memory", new
        {
            type = "command",
            area = " Build ",
            text = "Build with `dotnet build`.",
            scope,
            evidence = new[] { new { kind = "doc", @ref = "README.md" } },
        });
        var id = fact.GetProperty("id").GetString()!;
        Assert.StartsWith("M-", id, StringComparison.Ordinal);
        Assert.Equal(("Build", "active", "manual", projectId), (fact.GetProperty("area").GetString(), fact.GetProperty("status").GetString(),
            fact.GetProperty("source").GetProperty("kind").GetString(), fact.GetProperty("projectId").GetString()));
        Assert.Equal(["human", "doc"], fact.GetProperty("evidence").EnumerateArray().Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal(["src/**"], fact.GetProperty("scope").EnumerateArray().Select(e => e.GetString()));
        Assert.False(fact.TryGetProperty("conflict", out _));

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/memory/{id}/review", new { action = "accept" }, Ct), HttpStatusCode.Conflict, "fact_invalid_state");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/memory/M-999/review", new { action = "retire" }, Ct), HttpStatusCode.NotFound, "fact_unknown");
        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/projects/{projectId}/memory", new { type = "command", area = "", text = "x", scope = Array.Empty<string>() }, Ct),
            HttpStatusCode.BadRequest, "fact_invalid");

        var export = await _client.GetStringAsync(new Uri($"/api/projects/{projectId}/memory/export", UriKind.Relative), Ct);
        Assert.Contains("- **command** Build with `dotnet build`. _(src/**)_", export, StringComparison.Ordinal);

        var review = await _client.PostAsJsonAsync($"/api/memory/{id}/review", new { action = "retire" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, review.StatusCode);
        var listed = Assert.Single((await GetJsonAsync($"/api/projects/{projectId}/memory")).EnumerateArray().ToList());
        Assert.Equal("retired", listed.GetProperty("status").GetString());
        var events = await GetJsonAsync($"/api/projects/{projectId}/memory/events");
        Assert.Equal(["retired", "exported", "added", "lint"], events.EnumerateArray().Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal(id, events[0].GetProperty("factId").GetString());

        var taskId = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        var taskMemory = await GetJsonAsync($"/api/tasks/{taskId}/memory");
        Assert.Equal(0, taskMemory.GetProperty("given").GetArrayLength() + taskMemory.GetProperty("learned").GetArrayLength() + taskMemory.GetProperty("dropped").GetArrayLength());
    }

    [Theory]
    [InlineData("Orders", "main", 2, "project_name_invalid")]
    [InlineData("settings", "main", 2, "project_name_reserved")]
    [InlineData("orders", "release", 2, "branch_missing")]
    [InlineData("orders", "main", 9, "parallel_range")]
    public async Task Connecting_a_repository_checks_the_form(string name, string branch, int maxParallel, string code)
    {
        var response = await _client.PostAsJsonAsync("/api/projects", new
        {
            repoUrl = _origin,
            name,
            color = "#5e6ad2",
            defaultBranch = branch,
            profileSource = "default",
            mergePolicy = "pr_only",
            maxParallel,
        }, Ct);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public async Task Project_is_deleted_from_the_factory_once_its_tasks_ended()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        await PostJsonAsync($"/api/projects/{projectId}/memory", new
        {
            type = "command",
            area = "Build",
            text = "Build with `dotnet build`.",
            scope = Array.Empty<string>(),
            evidence = new[] { new { kind = "doc", @ref = "README.md" } },
        });
        var taskId = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        await CompleteNextAsync(StepVerdict.Questions, """{"summary":"Retries","questions":[{"id":"q1","text":"Which queue?"}],"learnings":[],"memory_cited":[]}""");

        var refused = await _client.DeleteAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative), Ct);
        await AssertProblemAsync(refused, HttpStatusCode.Conflict, "project_has_active_tasks");

        // The orchestrator is off here: the task ends as a cancel would end it.
        await using (var cancel = Service<NpgsqlDataSource>().CreateCommand(
            "UPDATE tasks SET status = 'cancelled', outcome = 'cancelled', waiting_kind = NULL, waiting = NULL, finished_at = now() WHERE project_id = @p"))
        {
            cancel.Parameters.AddWithValue("p", long.Parse(projectId, CultureInfo.InvariantCulture));
            await cancel.ExecuteNonQueryAsync(Ct);
        }

        // The readiness check asked for at connection may be running: the delete waits for it to end.
        HttpResponseMessage deleted;
        var until = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            deleted = await _client.DeleteAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative), Ct);
            if (deleted.StatusCode != HttpStatusCode.Conflict || DateTime.UtcNow > until)
            {
                break;
            }

            await Task.Delay(250, Ct);
        }

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty((await GetJsonAsync("/api/projects")).EnumerateArray());
        await AssertProblemAsync(await _client.GetAsync(new Uri($"/api/tasks/{taskId}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "task_unknown");
        await AssertProblemAsync(await _client.DeleteAsync(new Uri($"/api/projects/{projectId}", UriKind.Relative), Ct), HttpStatusCode.NotFound, "project_unknown");
        Assert.False(Directory.Exists(Service<WorkspaceManager>().RepositoryPath(long.Parse(projectId, CultureInfo.InvariantCulture))));

        // The repository is free again: connecting it makes a new project.
        Assert.NotEqual(projectId, (await CreateProjectAsync()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Manual_task_waits_for_answers_and_the_answers_move_it_on()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var created = await PostJsonAsync("/api/tasks", new { projectId, title = " Add retries ", description = "Retry webhooks." });
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal(("Add retries", "manual", "running"), (created.GetProperty("title").GetString(), created.GetProperty("source").GetString(),
            created.GetProperty("status").GetString()));

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/answers", new { answers = new { q1 = "billing" } }, Ct),
            HttpStatusCode.Conflict, "invalid_state");

        await CompleteNextAsync(StepVerdict.Questions, """{"summary":"Retries for webhooks","questions":[{"id":"q1","text":"Which queue?"}],"learnings":[],"memory_cited":[]}""");
        var waiting = await GetJsonAsync($"/api/tasks/{id}");
        Assert.Equal("waiting_human", waiting.GetProperty("status").GetString());
        Assert.Equal("answers", waiting.GetProperty("waiting").GetProperty("kind").GetString());
        Assert.Equal("Which queue?", waiting.GetProperty("waiting").GetProperty("questions")[0].GetProperty("text").GetString());
        Assert.Equal(("refinement", "done"), (waiting.GetProperty("steps")[0].GetProperty("kind").GetString(), waiting.GetProperty("steps")[0].GetProperty("state").GetString()));

        var answered = await _client.PostAsJsonAsync($"/api/tasks/{id}/answers", new { answers = new { q1 = "billing" } }, Ct);

        Assert.Equal(HttpStatusCode.NoContent, answered.StatusCode);
        var resumed = await GetJsonAsync($"/api/tasks/{id}");
        Assert.False(resumed.TryGetProperty("waiting", out _));
        Assert.Equal("planning", resumed.GetProperty("steps").EnumerateArray().Last().GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Plan_to_approve_shows_the_merged_plan_and_both_drafts()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var id = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        await CompleteNextAsync(StepVerdict.NoQuestions, """{"summary":"s","questions":[],"learnings":[],"memory_cited":[]}""");
        await CompleteNextAsync(StepVerdict.Done, """
            {"summary":"Merged","steps":["a"],"files":["Retry.cs"],"risks":[],"split":null,"rationale":"Mostly plan 1",
             "sources":[{"part":"a","from":"first","why":"simpler"}],"learnings":[],"memory_cited":[],
             "drafts":[{"author":"first","model":"fable-5.2","plan":{"summary":"A"}},{"author":"second","model":"gpt-6.2-astra","plan":null,"error":"timed out"}]}
            """);

        var task = await GetJsonAsync($"/api/tasks/{id}");

        var plan = task.GetProperty("waiting").GetProperty("plan");
        Assert.Equal(("Merged", "Mostly plan 1"), (plan.GetProperty("summary").GetString(), plan.GetProperty("rationale").GetString()));
        Assert.Equal(["fable-5.2", "gpt-6.2-astra"], plan.GetProperty("drafts").EnumerateArray().Select(d => d.GetProperty("model").GetString()));
        Assert.False(plan.TryGetProperty("learnings", out _));
        var approval = task.GetProperty("steps").EnumerateArray().Last();
        Assert.Equal(("plan_approval", "waiting"), (approval.GetProperty("kind").GetString(), approval.GetProperty("state").GetString()));

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/plan/changes", new { comment = " " }, Ct), HttpStatusCode.BadRequest, "comment_required");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsync(new Uri($"/api/tasks/{id}/plan/approve", UriKind.Relative), null, Ct)).StatusCode);
        var approved = await GetJsonAsync($"/api/tasks/{id}");
        Assert.Contains(approved.GetProperty("steps").EnumerateArray(), s => s.GetProperty("kind").GetString() == "plan_approval" && s.GetProperty("state").GetString() == "done");
        Assert.Equal("implement", approved.GetProperty("steps").EnumerateArray().Last().GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Stale_page_cannot_approve_a_newer_plan_and_answers_must_be_complete()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var id = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        await CompleteNextAsync(StepVerdict.Questions, """{"summary":"s","questions":[{"id":"q1","text":"A?"},{"id":"q2","text":"B?"}],"learnings":[],"memory_cited":[]}""");

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/answers", new { answers = new { q1 = "yes" } }, Ct), HttpStatusCode.BadRequest, "answers_required");
        var asked = (await GetJsonAsync($"/api/tasks/{id}")).GetProperty("waiting").GetProperty("stepId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync($"/api/tasks/{id}/answers", new { answers = new { q1 = "yes", q2 = "no" }, stepId = asked }, Ct)).StatusCode);
        await CompleteNextAsync(StepVerdict.Done, """{"summary":"Plan","steps":[],"files":[],"risks":[],"split":null,"learnings":[],"memory_cited":[]}""");
        var plan = (await GetJsonAsync($"/api/tasks/{id}")).GetProperty("waiting").GetProperty("stepId").GetString()!;

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/plan/approve", new { stepId = asked }, Ct), HttpStatusCode.Conflict, "invalid_state");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync($"/api/tasks/{id}/plan/approve", new { stepId = plan }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Changes_from_another_origin_are_refused()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var id = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tasks/{id}/cancel");
        request.Headers.Add("Origin", "http://evil.example");

        await AssertProblemAsync(await _client.SendAsync(request, Ct), HttpStatusCode.Forbidden, "origin_forbidden");
        Assert.Equal("running", (await GetJsonAsync($"/api/tasks/{id}")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Unknown_task_and_project_are_codes()
    {
        await AssertProblemAsync(await _client.GetAsync(new Uri("/api/tasks/999", UriKind.Relative), Ct), HttpStatusCode.NotFound, "task_unknown");
        await AssertProblemAsync(await _client.GetAsync(new Uri("/api/tasks/abc", UriKind.Relative), Ct), HttpStatusCode.NotFound, "task_unknown");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/tasks", new { projectId = "42", title = "x", description = "" }, Ct), HttpStatusCode.NotFound, "project_unknown");
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/tasks", new { projectId, title = "", description = "" }, Ct), HttpStatusCode.BadRequest, "title_required");
    }

    [Fact]
    public async Task Manual_task_names_a_new_branch_that_is_valid_not_the_default_and_not_in_use()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var created = await PostJsonAsync("/api/tasks", new { projectId, title = "Export", description = "", branch = " feature/export " });
        Assert.Equal("feature/export", created.GetProperty("branch").GetString());

        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/tasks", new { projectId, title = "x", description = "", branch = "feature/export" }, Ct),
            HttpStatusCode.Conflict, "branch_taken");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/tasks", new { projectId, title = "x", description = "", branch = "main" }, Ct),
            HttpStatusCode.BadRequest, "branch_is_default");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/tasks", new { projectId, title = "x", description = "", branch = "a..b" }, Ct),
            HttpStatusCode.BadRequest, "branch_name_invalid");
    }

    [Fact]
    public async Task Profile_is_edited_in_the_settings_shape_and_saved_through_the_loader()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var profile = await GetJsonAsync($"/api/projects/{projectId}/profile");
        var planning = profile.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "planning");
        Assert.Equal(("fable-5.2", "gpt-6.2-astra"), (planning.GetProperty("model").GetString(), planning.GetProperty("secondPlan").GetProperty("model").GetString()));
        Assert.Contains(planning.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "plan-synthesis");

        var tooMany = Edit(profile, json => json.Replace("\"maxRounds\":3", "\"maxRounds\":9", StringComparison.Ordinal));
        var rejected = await _client.PutAsync(new Uri($"/api/projects/{projectId}/profile", UriKind.Relative), tooMany, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var error = Assert.Single((await rejected.Content.ReadFromJsonAsync<JsonElement>(Ct)).EnumerateArray().ToList());
        Assert.Equal(("thresholds.maxRounds", "range"), (error.GetProperty("path").GetString(), error.GetProperty("code").GetString()));

        var fundamental = Edit(profile, json => json.Replace("\"kind\":\"implement\",\"name\":\"Implement\",\"fundamental\":true,\"enabled\":true",
            "\"kind\":\"implement\",\"name\":\"Implement\",\"fundamental\":true,\"enabled\":false", StringComparison.Ordinal));
        var off = await _client.PutAsync(new Uri($"/api/projects/{projectId}/profile", UriKind.Relative), fundamental, Ct);
        Assert.Equal("steps[3].enabled", (await off.Content.ReadFromJsonAsync<JsonElement>(Ct))[0].GetProperty("path").GetString());

        var edited = Edit(profile, json => json
            .Replace("\"kind\":\"critic\",\"name\":\"Critic\",\"fundamental\":false,\"enabled\":true", "\"kind\":\"critic\",\"name\":\"Critic\",\"fundamental\":false,\"enabled\":false", StringComparison.Ordinal)
            .Replace("\"secondPlan\":{\"enabled\":true", "\"secondPlan\":{\"enabled\":false", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsync(new Uri($"/api/projects/{projectId}/profile", UriKind.Relative), edited, Ct)).StatusCode);

        var saved = await GetJsonAsync($"/api/projects/{projectId}/profile");
        Assert.Equal(2, saved.GetProperty("version").GetInt32());
        await AssertProblemAsync(await _client.PutAsync(new Uri($"/api/projects/{projectId}/profile", UriKind.Relative), edited, Ct), HttpStatusCode.Conflict, "profile_outdated");
        Assert.False(saved.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "critic").GetProperty("enabled").GetBoolean());
        var yaml = await _client.GetStringAsync(new Uri($"/api/projects/{projectId}/profile/yaml", UriKind.Relative), Ct);
        Assert.Contains("second_plan: {enabled: false", yaml, StringComparison.Ordinal);
        Assert.StartsWith("# Exported from Dark Factory\nversion: 5", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_limits_and_the_openapi_description_are_served()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var id = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        var claim = (await Service<StepBroker>().ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
        await Service<AgentRunRepository>().AddLogsAsync(claim.TaskId, claim.StepRunId, claim.ExecutionId,
            [new AgentLogLine(DateTimeOffset.UtcNow, AgentLogKind.Tool, "Read: spec.md")], Ct);

        var logs = await GetJsonAsync($"/api/tasks/{id}/logs");
        var limits = await GetJsonAsync("/api/limits");
        var openApi = await _client.GetStringAsync(new Uri("/api/openapi.json", UriKind.Relative), Ct);

        var line = Assert.Single(logs.EnumerateArray().ToList());
        Assert.Equal(("tool", "Read: spec.md", claim.StepRunId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (line.GetProperty("kind").GetString(), line.GetProperty("text").GetString(), line.GetProperty("stepId").GetString()));
        Assert.Equal("allowed", limits.GetProperty("claude").GetProperty("status").GetString());
        Assert.Equal(0, limits.GetProperty("codex").GetProperty("tokensToday").GetInt64());
        Assert.Equal((false, "allowed"), (limits.GetProperty("codex").TryGetProperty("fiveHour", out _), limits.GetProperty("codex").GetProperty("status").GetString()));
        Assert.Contains("\"/api/tasks/{id}/plan/approve\"", openApi, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.GetAsync(new Uri($"/api/tasks/{id}/acceptance", UriKind.Relative), Ct)).StatusCode);
    }

    [Fact]
    public async Task Live_hub_sends_task_updates_and_log_lines()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var received = new List<JsonElement>();
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_client.BaseAddress!, "/api/live"), options => options.HttpMessageHandlerFactory = _ => _app.Server.CreateHandler())
            .Build();
        hub.On<JsonElement>("event", e =>
        {
            lock (received)
            {
                received.Add(e);
            }

            (e.GetProperty("type").GetString() switch { "task_updated" => updated, "log_line" => logged, _ => null })?.TrySetResult();
        });
        await hub.StartAsync(Ct);

        await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" });
        await updated.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var claim = (await Service<StepBroker>().ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
        await Service<AgentRunRepository>().AddLogsAsync(claim.TaskId, claim.StepRunId, claim.ExecutionId,
            [new AgentLogLine(DateTimeOffset.UtcNow, AgentLogKind.Message, "Reading the spec")], Ct);
        await logged.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        lock (received)
        {
            var line = received.First(e => e.GetProperty("type").GetString() == "log_line");
            Assert.Equal("Reading the spec", line.GetProperty("line").GetProperty("text").GetString());
            Assert.False(line.TryGetProperty("projectId", out _));
        }
    }

    [Fact]
    public async Task Eval_run_starts_once_at_a_time_and_is_announced_live()
    {
        var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_client.BaseAddress!, "/api/live"), options => options.HttpMessageHandlerFactory = _ => _app.Server.CreateHandler())
            .Build();
        hub.On<JsonElement>("event", e =>
        {
            if (e.GetProperty("type").GetString() == "eval_updated")
            {
                announced.TrySetResult(e.GetProperty("runId").GetString()!);
            }
        });
        await hub.StartAsync(Ct);
        Assert.Empty((await GetJsonAsync("/api/evals")).EnumerateArray());

        var started = await _client.PostAsync(new Uri("/api/evals", UriKind.Relative), null, Ct);
        var again = await _client.PostAsync(new Uri("/api/evals", UriKind.Relative), null, Ct);

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var run = await started.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("v1", "running", 28, 0), (run.GetProperty("datasetVersion").GetString(), run.GetProperty("status").GetString(),
            run.GetProperty("total").GetInt32(), run.GetProperty("cases").GetArrayLength()));
        Assert.StartsWith("Implement ", run.GetProperty("config").GetString(), StringComparison.Ordinal);
        Assert.False(run.TryGetProperty("current", out _));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("eval_running", (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(run.GetProperty("id").GetString(), await announced.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.Single((await GetJsonAsync("/api/evals")).EnumerateArray());

        var cancel = new Uri($"/api/evals/{run.GetProperty("id").GetString()}/cancel", UriKind.Relative);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsync(cancel, null, Ct)).StatusCode);
        var twice = await _client.PostAsync(cancel, null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Equal("eval_not_running", (await twice.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal("cancelled", (await GetJsonAsync("/api/evals"))[0].GetProperty("status").GetString());
        var story = await GetJsonAsync($"/api/evals/{run.GetProperty("id").GetString()}/cases/bugfix-001");
        Assert.Equal(("bugfix-001", "pr", 0), (story.GetProperty("caseId").GetString(), story.GetProperty("expected").GetString(), story.GetProperty("steps").GetArrayLength()));
        var unknown = await _client.GetAsync(new Uri($"/api/evals/{run.GetProperty("id").GetString()}/cases/nope", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("eval_case_unknown", (await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync(new Uri("/api/evals/999/cancel", UriKind.Relative), null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsync(new Uri("/api/evals", UriKind.Relative), null, Ct)).StatusCode);
    }

    [Fact]
    public async Task An_eval_run_takes_a_suite_and_tags_and_the_dataset_tells_each_cases_suite()
    {
        var dataset = await GetJsonAsync("/api/evals/dataset");
        Assert.Equal(("v1", 3, 28), (dataset.GetProperty("version").GetString(), dataset.GetProperty("passK").GetInt32(), dataset.GetProperty("cases").GetArrayLength()));
        Assert.Contains("critic", dataset.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var bugfix = dataset.GetProperty("cases")[0];
        Assert.Equal(("bugfix-001", "capability", 0), (bugfix.GetProperty("caseId").GetString(), bugfix.GetProperty("suite").GetString(), bugfix.GetProperty("history").GetArrayLength()));
        Assert.Contains("critic", bugfix.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));

        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/evals", new { tags = new List<string> { "flaky" } }, Ct), HttpStatusCode.BadRequest, "eval_tag_unknown");
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/evals", new { suite = "smoke" }, Ct), HttpStatusCode.BadRequest, "eval_suite_unknown");
        // No case has a history yet: every case is capability, the regression suite is empty.
        await AssertProblemAsync(await _client.PostAsJsonAsync("/api/evals", new { suite = "regression" }, Ct), HttpStatusCode.Conflict, "eval_no_cases");

        var started = await _client.PostAsJsonAsync("/api/evals", new { suite = "capability", tags = new List<string> { "refinement" }, passK = true }, Ct);

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var run = await started.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("capability", 3), (run.GetProperty("suite").GetString(), run.GetProperty("passK").GetInt32()));
        Assert.Equal(["refinement"], run.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var plan = run.GetProperty("plan").EnumerateArray().ToList();
        Assert.Equal(["contradictory-001", "contradictory-002", "security-003", "unclear-001", "unclear-002", "unclear-003"], plan.Select(p => p.GetProperty("caseId").GetString()));
        Assert.All(plan, p => Assert.Equal(("capability", 1), (p.GetProperty("suite").GetString(), p.GetProperty("trials").GetInt32())));
        Assert.All(plan, p => Assert.Contains("refinement", p.GetProperty("tags").EnumerateArray().Select(t => t.GetString())));
    }

    [Fact]
    public async Task Stop_shows_each_round_with_its_diff_and_the_human_takes_one()
    {
        var projectId = (await CreateProjectAsync()).GetProperty("id").GetString()!;
        var id = (await PostJsonAsync("/api/tasks", new { projectId, title = "Add retries", description = "" })).GetProperty("id").GetString()!;
        await CompleteNextAsync(StepVerdict.NoQuestions, """{"summary":"s","questions":[],"learnings":[],"memory_cited":[]}""");
        await CompleteNextAsync(StepVerdict.Done, """{"summary":"Plan","steps":[],"files":[],"risks":[],"split":null,"learnings":[],"memory_cited":[]}""");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsync(new Uri($"/api/tasks/{id}/plan/approve", UriKind.Relative), null, Ct)).StatusCode);

        var git = Service<WorkspaceManager>();
        var workspace = await git.EnsureAsync(new WorkspaceRequest(long.Parse(projectId, CultureInfo.InvariantCulture), long.Parse(id, CultureInfo.InvariantCulture), _origin, "main"), Ct);
        await Service<TaskRepository>().SetWorkspaceAsync(workspace.TaskId, workspace.Branch, workspace.BaseCommit, Ct);

        // The critic rejects every round, then the judge cannot choose: the Orchestrator stops for a human (ADR-0008).
        var broker = Service<StepBroker>();
        while (await broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct) is { } claim)
        {
            var (verdict, result) = claim.Step.Kind switch
            {
                StepKind.Implement => (StepVerdict.Done, await CommitRoundAsync(workspace, claim.Round!.Value)),
                StepKind.WriteTests => (StepVerdict.Done, """{"summary":"no tests","learnings":[],"memory_cited":[]}"""),
                StepKind.Critic => (StepVerdict.Reject, $$"""
                    {"verdict":"reject","summary":"r","remarks":[{"severity":"high","text":"Round {{claim.Round}} retries forever","file":"Retry.cs","line":1}],
                     "learnings":[],"memory_cited":[]}
                    """),
                StepKind.Judge => (StepVerdict.Undecided, """{"verdict":"undecided","rationale":"Both leak","preferred_round":2,"learnings":[],"memory_cited":[]}"""),
                _ => throw new InvalidOperationException($"Unexpected step {claim.Step}."),
            };
            Assert.True(await broker.CompleteAsync(claim, "w1", verdict, result, Ct));
        }

        var stopped = await GetJsonAsync($"/api/tasks/{id}");
        var waiting = stopped.GetProperty("waiting");
        Assert.Equal(("waiting_human", "stop", "judge_undecided"),
            (stopped.GetProperty("status").GetString(), waiting.GetProperty("kind").GetString(), stopped.GetProperty("stopCode").GetString()));
        var decision = waiting.GetProperty("decision");
        var rounds = decision.GetProperty("rounds").EnumerateArray().ToList();
        Assert.Equal([1, 2, 3], rounds.Select(r => r.GetProperty("round").GetInt32()));
        Assert.Contains("+retries = 2", rounds[1].GetProperty("diff").GetString(), StringComparison.Ordinal);
        Assert.Equal((1, 0), (rounds[1].GetProperty("added").GetInt32(), rounds[1].GetProperty("removed").GetInt32()));
        var remark = rounds[1].GetProperty("critic").GetProperty("remarks")[0];
        Assert.Equal(("reject", "Round 2 retries forever"), (rounds[1].GetProperty("critic").GetProperty("verdict").GetString(), remark.GetProperty("text").GetString()));
        var judge = decision.GetProperty("judge");
        Assert.Equal(("undecided", "Both leak", 2), (judge.GetProperty("verdict").GetString(), judge.GetProperty("rationale").GetString(), judge.GetProperty("preferredRound").GetInt32()));

        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/stop", new { action = "restart", hint = " " }, Ct), HttpStatusCode.BadRequest, "hint_required");
        await AssertProblemAsync(await _client.PostAsJsonAsync($"/api/tasks/{id}/stop", new { action = "take_round", round = 7 }, Ct), HttpStatusCode.Conflict, "round_unknown");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync($"/api/tasks/{id}/stop",
            new { action = "take_round", round = 2, reason = "  Two retries\n are enough here " }, Ct)).StatusCode);

        var taken = await GetJsonAsync($"/api/tasks/{id}");
        Assert.False(taken.TryGetProperty("waiting", out _));
        Assert.Equal("acceptance", taken.GetProperty("steps").EnumerateArray().Last().GetProperty("kind").GetString());
        var human = taken.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("executor").GetString() == "human" && s.GetProperty("kind").GetString() == "judge");
        Assert.Equal("took round 2", human.GetProperty("verdict").GetString());
        var task = (await Service<TaskRepository>().GetAsync(long.Parse(id, CultureInfo.InvariantCulture), Ct))!;
        Assert.Equal((2, rounds[1].GetProperty("commit").GetString()), (task.ChosenRound, task.ResetTo));

        // The reason is kept on one line with the STOP it decided (T-038), and the decision counts in the reviewer's metrics.
        var decided = JsonNode.Parse((await Service<TaskRepository>().ListEventsAsync(task.Id, Ct)).Last(e => e.Kind == "resolve_stop").DetailJson!)!;
        Assert.Equal(("Two retries are enough here", "judge_undecided"), ((string?)decided["reason"], (string?)decided["stop"]));
        var metrics = await GetJsonAsync($"/api/review-metrics?projectId={projectId}&days=7");
        Assert.Equal((7, 1, 1), (metrics.GetProperty("days").GetInt32(), metrics.GetProperty("tasks").GetInt32(), metrics.GetProperty("roundStops").GetInt32()));
        Assert.Equal((1, 1), (metrics.GetProperty("highDecided").GetInt32(), metrics.GetProperty("highOverruled").GetInt32()));
    }

    [Fact]
    public async Task Project_variables_hide_secrets_and_keep_them_when_saved_without_a_value()
    {
        var id = (await CreateProjectAsync()).GetProperty("id").GetString();
        var path = $"/api/projects/{id}/variables";

        var saved = await _client.PutAsJsonAsync(path, new
        {
            variables = new object[]
            {
                new { name = "ConnectionStrings__Db", value = "Host=db;Password=hunter22", secret = true, forAgents = false },
                new { name = "Feature__Mode", value = "test", secret = false, forAgents = true },
            },
        }, Ct);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Ct));
        var listed = (await GetJsonAsync(path)).EnumerateArray().ToList();
        Assert.Equal(JsonValueKind.Null, listed[0].GetProperty("value").ValueKind);
        Assert.Equal("test", listed[1].GetProperty("value").GetString());

        // A rename without a value keeps the secret; making it visible without a value is refused.
        var renamed = await _client.PutAsJsonAsync(path, new
        {
            variables = new object[] { new { name = "ConnectionStrings__Main", value = (string?)null, secret = true, forAgents = false, previous = "ConnectionStrings__Db" } },
        }, Ct);
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync(Ct));
        var stored = Assert.Single(await Service<ProjectVariableRepository>().ValuesAsync(long.Parse(id!, CultureInfo.InvariantCulture), Ct));
        Assert.Equal(("ConnectionStrings__Main", "Host=db;Password=hunter22"), (stored.Name, stored.Value));

        var revealed = await _client.PutAsJsonAsync(path, new
        {
            variables = new object[] { new { name = "ConnectionStrings__Main", value = (string?)null, secret = false, forAgents = false } },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, revealed.StatusCode);
        Assert.Equal("variable_value_missing", (await revealed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());

        var reserved = await _client.PutAsJsonAsync(path, new { variables = new object[] { new { name = "PATH", value = "x", secret = false, forAgents = false } } }, Ct);
        Assert.Equal("variable_name_reserved", (await reserved.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Notification_recipients_are_saved_and_a_bad_address_is_a_code()
    {
        var id = (await CreateProjectAsync()).GetProperty("id").GetString();
        var path = $"/api/projects/{id}/notifications";

        var empty = await GetJsonAsync(path);
        Assert.False(empty.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, empty.GetProperty("recipients").GetArrayLength());

        var saved = await _client.PutAsJsonAsync(path, new { recipients = new List<string> { "lead@acme.example", " LEAD@acme.example ", "qa@acme.example" } }, Ct);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Ct));
        var listed = (await GetJsonAsync(path)).GetProperty("recipients").EnumerateArray().Select(r => r.GetProperty("address").GetString());
        Assert.Equal(["lead@acme.example", "qa@acme.example"], listed);

        var invalid = await _client.PutAsJsonAsync(path, new { recipients = new List<string> { "Lead <lead@acme.example>" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("recipient_invalid", problem.GetProperty("code").GetString());
        var missing = await _client.PutAsJsonAsync(path, new { }, Ct);
        Assert.Equal("recipients_invalid", (await missing.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    private async Task<string> CommitRoundAsync(TaskWorkspace workspace, int round)
    {
        var git = Service<WorkspaceManager>();
        await git.ResetAsync(workspace, workspace.BaseCommit, Ct);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "Retry.cs"), $"retries = {round}\n", Ct);
        var commit = await git.CommitAsync(workspace, $"Round {round}", Ct);
        return $$"""{"summary":"Round {{round}}","commit":"{{commit}}","learnings":[],"memory_cited":[]}""";
    }

    private async Task<JsonElement> CreateProjectAsync(int maxParallel = 2) => await PostJsonAsync("/api/projects", new
    {
        repoUrl = _origin,
        name = "orders-api",
        color = "#5e6ad2",
        defaultBranch = "main",
        profileSource = "default",
        mergePolicy = maxParallel == 3 ? "auto_merge" : "pr_only",
        maxParallel,
    });

    private async Task CompleteNextAsync(StepVerdict verdict, string result)
    {
        var broker = Service<StepBroker>();
        var claim = (await broker.ClaimAsync("w1", [Executor.Claude, Executor.Codex], Ct))!;
        Assert.True(await broker.CompleteAsync(claim, "w1", verdict, result, Ct));
    }

    private T Service<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    private async Task<JsonElement> GetJsonAsync(string path) =>
        await _client.GetFromJsonAsync<JsonElement>(new Uri(path, UriKind.Relative), Ct);

    private async Task<JsonElement> PostJsonAsync(string path, object body)
    {
        var response = await _client.PostAsJsonAsync(path, body, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static StringContent Edit(JsonElement profile, Func<string, string> change)
    {
        var json = profile.GetRawText();
        var changed = change(json);
        Assert.NotEqual(json, changed);
        return new StringContent(changed, System.Text.Encoding.UTF8, "application/json");
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
        Assert.Equal(code, JsonDocument.Parse(body).RootElement.GetProperty("code").GetString());
    }

    private static async Task<string> CreateOriginAsync(string origin)
    {
        var git = new GitRunner();
        var seed = origin + "-seed";
        Directory.CreateDirectory(seed);
        await git.RunAsync(Path.GetDirectoryName(origin)!, ["init", "--bare", "--quiet", "--initial-branch=main", origin], Ct);
        await git.RunAsync(seed, ["init", "--quiet", "--initial-branch=main"], Ct);
        await File.WriteAllTextAsync(Path.Combine(seed, "AGENTS.md"), "# Rules\n", Ct);
        await git.RunAsync(seed, ["add", "--all"], Ct);
        await git.RunAsync(seed, ["-c", "user.name=dev", "-c", "user.email=dev@example.com", "commit", "--quiet", "-m", "init"], Ct);
        await git.RunAsync(seed, ["push", "--quiet", origin, "main", "main:develop"], Ct);
        return origin;
    }
}
