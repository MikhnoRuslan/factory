using System.Text.Json.Nodes;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using static Factory.Domain.Tests.Profiles.ProfileTestData;

namespace Factory.Domain.Tests.Profiles;

/// <summary>The <c>factory.yaml</c> format: the Miro example, defaults, the typed view (ADR-0009).</summary>
public sealed class ProfileFormatTests
{
    [Fact]
    public void Miro_example_passes_validation()
    {
        var result = Load(MiroExample);

        Assert.Empty(result.Errors);
        Assert.NotNull(result.Document);
    }

    [Fact]
    public void Miro_example_fields_from_the_proofs_of_concept_are_read()
    {
        var profile = Load(MiroExample).Profile!;

        Assert.Equal("docker-compose.test.yml", profile.Environment!.Services!.File);
        Assert.Equal("Host=localhost;Port={db:5432};Username=postgres;Password=test", profile.Environment.Services.Env["TEST_PG"]);
        Assert.Equal("FullyQualifiedName~Leather", profile.Acceptance.Tests.Integration.FixFilter);
        Assert.Equal(50, profile.Acceptance.Tests.Mutation.MinScore);
        Assert.Equal(TimeSpan.FromMinutes(45), profile.Steps.Implement.TimeoutSpan);
        Assert.Equal(Effort.Xhigh, profile.Steps.Planning.Effort);
        // Format 1 had alt_plan; it is read as the second plan (T-034).
        Assert.Equal("gpt-6.2-astra", profile.Steps.Planning.SecondPlan!.Model);
        Assert.True(profile.Steps.Planning.HasSecondPlan);
        Assert.Equal([TaskSourceKind.Manual, TaskSourceKind.Jira, TaskSourceKind.GitHub], profile.Tasks.Sources);
        Assert.Equal(Scm.GitHub, profile.Scm!.Provider);
        Assert.Equal([Severity.High, Severity.Critical], profile.Acceptance.Security.SecurityReview.BlockOn);
        Assert.Equal(["planning", "implement"], Assert.Single(profile.Skills).Steps);
        // Format 3 named Jira's trigger label under tasks.jira; it serves GitHub Issues too now.
        Assert.Equal(("factory", "agent-question"), (IssueLabelNames.Of(profile.Tasks.Labels).Trigger, IssueLabelNames.Of(profile.Tasks.Labels).Question));
        Assert.Equal("ABC", profile.Tasks.Jira!.ProjectKey);
    }

    [Fact]
    public void Labels_move_to_tasks_labels_from_format_3_with_jira_first()
    {
        var migrated = Load("""
            version: 3
            tasks:
              sources: [jira, github]
              jira: { project_key: ORD, trigger_label: ai, done_label: ai-done, review_status: QA }
              github: { trigger_label: factory }
            """);

        Assert.Empty(migrated.Errors);
        var labels = IssueLabelNames.Of(migrated.Profile!.Tasks.Labels);
        Assert.Equal(("ai", "agent-question", "ai-done"), (labels.Trigger, labels.Question, labels.Done));
        Assert.Equal("QA", JiraIntake.ReviewStatusOf(migrated.Profile.Tasks.Jira));
        Assert.Null(migrated.Document!["tasks"]!["github"]);
        Assert.Null(migrated.Document["tasks"]!["jira"]!["trigger_label"]);

        var github = Load("version: 3\ntasks:\n  sources: [github]\n  github: { trigger_label: factory }").Profile!;
        Assert.Equal("factory", IssueLabelNames.Of(github.Tasks.Labels).Trigger);
        Assert.Equal("agent", IssueLabelNames.Of(Load("version: 3\ntasks:\n  sources: [github]").Profile!.Tasks.Labels).Trigger);
        Assert.False(Load("version: 4\ntasks:\n  github: { trigger_label: factory }").IsValid);
    }

    [Theory]
    [InlineData("github: { trigger_label: agent-done }")]
    [InlineData("github: { trigger_label: \"ready for ai\" }")]
    [InlineData("jira: { trigger_label: \" \", question_label: agent-done }")]
    public void Format_3_label_the_new_rules_refuse_falls_back_to_its_default(string tasks)
    {
        var migrated = Load($"version: 3\ntasks:\n  sources: [jira, github]\n  {tasks}");

        Assert.Empty(migrated.Errors);
        Assert.Equal(IssueLabelNames.Of(null), IssueLabelNames.Of(migrated.Profile!.Tasks.Labels));
    }

    [Fact]
    public void Planning_defaults_to_two_plans_and_a_synthesis_on_fable()
    {
        var planning = Load("version: 2").Profile!.Steps.Planning;

        Assert.Equal(("fable-5.2", Effort.High, TimeSpan.FromMinutes(60)), (planning.Model, planning.Effort, planning.TimeoutSpan));
        Assert.Equal(("gpt-6.2-astra", Effort.High), (planning.SecondPlan!.Model, planning.SecondPlan.Effort));
        Assert.Equal("fable-5.2", planning.Synthesis!.Model);
        Assert.False(Load("version: 2\nsteps:\n  planning:\n    second_plan: { enabled: false }").Profile!.Steps.Planning.HasSecondPlan);
    }

    [Fact]
    public void Alt_plan_is_migrated_from_format_1_and_unknown_in_format_2()
    {
        var migrated = Load("version: 1\nsteps:\n  planning:\n    alt_plan: { enabled: false, model: gpt-6.2-sol }");

        Assert.Equal(ProfileFormat.LatestVersion, (int)migrated.Document!["version"]!);
        Assert.Equal(("gpt-6.2-sol", false), (migrated.Profile!.Steps.Planning.SecondPlan!.Model, migrated.Profile.Steps.Planning.SecondPlan.Enabled));
        Assert.Null(migrated.Document["steps"]!["planning"]!["alt_plan"]);
        Assert.False(Load("version: 2\nsteps:\n  planning:\n    alt_plan: { model: gpt-6.2-sol }").IsValid);
    }

    [Fact]
    public void Missing_fields_take_the_factory_defaults()
    {
        var profile = LoadWith("tasks: { max_parallel: 4 }").Profile!;

        Assert.Equal(4, profile.Tasks.MaxParallel);
        Assert.Equal([TaskSourceKind.Manual], profile.Tasks.Sources);
        Assert.Equal("opus-5.5", profile.Steps.Implement.Model);
        Assert.Equal(50, profile.Acceptance.Tests.Mutation.MinScore);
        Assert.Equal(80, profile.Acceptance.Tests.Coverage.MinNewLines);
        Assert.False(profile.Acceptance.Tests.Property.Enabled);
        Assert.Equal(MergePolicy.PrOnly, profile.Release.Merge);
        Assert.Equal((3000, MemoryLint.Daily), (profile.Memory.BudgetTokens, profile.Memory.Lint));
    }

    [Fact]
    public void Objects_merge_with_the_defaults_and_lists_replace_them()
    {
        var profile = LoadWith("""
            acceptance:
              tests:
                mutation: { min_score: 70 }
              security:
                security_review: { block_on: [critical] }
            """).Profile!;

        Assert.True(profile.Acceptance.Tests.Mutation.Enabled);
        Assert.Equal(70, profile.Acceptance.Tests.Mutation.MinScore);
        Assert.Equal([Severity.Critical], profile.Acceptance.Security.SecurityReview.BlockOn);
        Assert.Equal("gpt-6.2-sol", profile.Acceptance.Security.SecurityReview.Model);
    }

    [Fact]
    public void Defaults_are_a_valid_profile()
    {
        var result = ProfileLoader.Defaults();

        Assert.Empty(result.Errors);
        Assert.Equal(ProfileFormat.LatestVersion, result.Profile!.Version);
    }

    [Fact]
    public void Custom_step_without_a_stage_takes_the_stage_of_its_anchor()
    {
        var result = Load(MiroExample);

        var steps = result.Document!["custom_steps"]!.AsArray();
        Assert.Equal("production", (string?)steps[0]!["stage"]);
        Assert.True((bool)steps[0]!["enabled"]!);
        Assert.All(result.Profile!.CustomSteps, s => Assert.Equal(Stage.Production, s.Stage));
    }

    [Fact]
    public void Document_keys_follow_the_schema_order()
    {
        var document = LoadWith("memory: { lint: daily }\nsteps: { judge: { enabled: false } }").Document!;

        Assert.Equal(
            ["version", "tasks", "steps", "acceptance", "release", "custom_steps", "skills", "hooks", "memory"],
            document.Select(p => p.Key));
    }

    [Fact]
    public void Profile_shapes_the_route()
    {
        var options = Load(MiroExample).Profile!.ToPipelineOptions();

        Assert.True(options.Critic);
        Assert.Equal(3, options.MaxRounds);
        Assert.Equal(3, options.MaxFixes);
        Assert.Equal(
            [
                new CustomStepDefinition("api-contract-check", "api-contract-check", CustomStepKind.Agent, Stage.Production, StepKind.Implement),
                new CustomStepDefinition("db-migration-check", "db-migration-check", CustomStepKind.Command, Stage.Production, StepKind.WriteTests),
            ],
            options.CustomSteps);
        Assert.Equal([new StepHook(StepRef.Implement, HookTiming.Post, "hooks/regen-api-client.sh")], options.Hooks);
    }

    [Fact]
    public void Hook_on_a_custom_step_refers_to_it_by_name()
    {
        var options = LoadWith("""
            custom_steps:
              - { name: smoke, after: acceptance, kind: command, run: ./smoke.sh, enabled: false }
            hooks:
              - { step: smoke, when: pre, run: ./warmup.sh }
            steps:
              publish: { enabled: false }
            """).Profile!.ToPipelineOptions();

        Assert.False(options.Publish);
        Assert.False(Assert.Single(options.CustomSteps).Enabled);
        Assert.Equal(StepRef.Custom("smoke"), Assert.Single(options.Hooks).Step);
    }

    [Fact]
    public void Profile_saved_in_the_ui_as_json_goes_through_the_same_checks()
    {
        var saved = ProfileLoader.FromJson("""{"version":1,"steps":{"implement":{"enabled":false}}}""");

        var error = Single(saved);
        Assert.Equal(("steps.implement.enabled", ProfileErrorCodes.FundamentalStep), (error.Path, error.Code));
        Assert.Null(error.Line);
    }

    [Fact]
    public void Stored_document_loads_back_unchanged()
    {
        var document = Load(MiroExample).Document!;

        var reloaded = ProfileLoader.FromJson(document.ToJsonString());

        Assert.True(JsonNode.DeepEquals(document, reloaded.Document));
    }

    [Fact]
    public void Schema_text_is_published_for_editors()
    {
        var schema = JsonNode.Parse(ProfileSchema.Text)!;

        Assert.Equal("https://json-schema.org/draft/2020-12/schema", (string?)schema["$schema"]);
        Assert.False((bool)schema["additionalProperties"]!);
    }
}
