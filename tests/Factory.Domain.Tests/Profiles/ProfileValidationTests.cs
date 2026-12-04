using Factory.Domain.Profiles;
using static Factory.Domain.Tests.Profiles.ProfileTestData;

namespace Factory.Domain.Tests.Profiles;

/// <summary>Invalid profiles give errors with a code, the path to the field and the line in factory.yaml.</summary>
public sealed class ProfileValidationTests
{
    [Fact]
    public void Unknown_key_is_an_error_at_its_path_and_line()
    {
        var error = Single(Load("""
            version: 1
            acceptance:
              tests:
                mutation: { enabled: true, min_scor: 60 }
            """));

        Assert.Equal(("acceptance.tests.mutation.min_scor", ProfileErrorCodes.UnknownKey, 4), (error.Path, error.Code, error.Line));
    }

    [Fact]
    public void Wrong_type_names_the_expected_type()
    {
        var error = Single(LoadWith("tasks:\n  max_parallel: two"));

        Assert.Equal(("tasks.max_parallel", ProfileErrorCodes.Type, 3), (error.Path, error.Code, error.Line));
        Assert.Equal("integer", error.Params!["expected"]);
    }

    [Fact]
    public void Value_outside_an_enum_lists_the_allowed_values()
    {
        var error = Single(LoadWith("steps:\n  judge: { effort: max }"));

        Assert.Equal(("steps.judge.effort", ProfileErrorCodes.Enum), (error.Path, error.Code));
        Assert.Equal("low, medium, high, xhigh", error.Params!["allowed"]);
    }

    [Fact]
    public void Missing_required_fields_are_reported_one_by_one()
    {
        var result = LoadWith("custom_steps:\n  - name: lint");

        Assert.Equal(
            [("custom_steps[0].after", ProfileErrorCodes.Required), ("custom_steps[0].kind", ProfileErrorCodes.Required)],
            result.Errors.Select(e => (e.Path, e.Code)).Order());
        Assert.All(result.Errors, e => Assert.Equal(3, e.Line));
    }

    [Fact]
    public void Version_is_required()
    {
        var error = Single(Load("tasks: { max_parallel: 2 }"));

        Assert.Equal(("version", ProfileErrorCodes.Required), (error.Path, error.Code));
    }

    [Fact]
    public void Empty_file_is_not_a_profile()
    {
        var error = Single(Load(""));

        Assert.Equal(ProfileErrorCodes.Type, error.Code);
    }

    [Theory]
    [InlineData("timeout: 45 minutes", "steps.implement.timeout", ProfileErrorCodes.Format)]
    [InlineData("model: \"\"", "steps.implement.model", ProfileErrorCodes.Format)]
    [InlineData("model: \"gpt&calc\"", "steps.implement.model", ProfileErrorCodes.Format)]
    public void Malformed_strings_are_errors(string field, string path, string code)
    {
        var error = Single(LoadWith($"steps:\n  implement: {{ {field} }}"));

        Assert.Equal((path, code), (error.Path, error.Code));
    }

    [Fact]
    public void Duplicate_list_items_are_errors()
    {
        var error = Single(LoadWith("tasks: { sources: [manual, manual] }"));

        Assert.Equal(("tasks.sources", ProfileErrorCodes.Duplicate), (error.Path, error.Code));
    }

    [Fact]
    public void Environment_variable_names_must_be_valid()
    {
        var error = Single(LoadWith("environment:\n  services:\n    env:\n      1PG: x"));

        Assert.Equal(("environment.services.env.1PG", ProfileErrorCodes.Format), (error.Path, error.Code));
    }

    [Fact]
    public void Duplicate_key_is_an_error_instead_of_the_last_one_winning()
    {
        var error = Single(Load("version: 1\nrelease:\n  merge: pr_only\n  merge: auto_merge"));

        Assert.Equal(("release.merge", ProfileErrorCodes.DuplicateKey, 4), (error.Path, error.Code, error.Line));
    }

    [Fact]
    public void Yaml_syntax_error_points_to_the_line()
    {
        var error = Single(Load("version: 1\nsteps:\n  judge: { enabled: true\nrelease: {}"));

        Assert.Equal(ProfileErrorCodes.YamlSyntax, error.Code);
        Assert.NotNull(error.Line);
        Assert.True(error.Params!.ContainsKey("message"));
    }

    [Fact]
    public void Quoted_values_stay_strings()
    {
        var error = Single(LoadWith("steps:\n  judge: { enabled: \"false\" }"));

        Assert.Equal(("steps.judge.enabled", ProfileErrorCodes.Type), (error.Path, error.Code));
    }

    [Fact]
    public void Several_errors_come_together()
    {
        var result = LoadWith("tasks: { max_paralel: 2 }\nrelease: { merge: yolo }");

        Assert.Equal(
            [("release.merge", ProfileErrorCodes.Enum), ("tasks.max_paralel", ProfileErrorCodes.UnknownKey)],
            result.Errors.Select(e => (e.Path, e.Code)).Order());
    }

    [Theory]
    [InlineData("refinement")]
    [InlineData("planning")]
    [InlineData("plan_approval")]
    [InlineData("implement")]
    [InlineData("acceptance")]
    public void Fundamental_steps_cannot_be_turned_off(string step)
    {
        var error = Single(LoadWith($"steps:\n  {step}: {{ enabled: false }}"));

        Assert.Equal(($"steps.{step}.enabled", ProfileErrorCodes.FundamentalStep, 3), (error.Path, error.Code, error.Line));
        Assert.Equal(step, error.Params!["step"]);
    }

    [Fact]
    public void Optional_steps_can_be_turned_off()
    {
        var result = LoadWith("steps:\n  write_tests: { enabled: false }\n  critic: { enabled: false }\n  judge: { enabled: false }\n  publish: { enabled: false }");

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Security_gates_are_mandatory_and_test_gates_are_not()
    {
        var result = LoadWith("""
            acceptance:
              tests:
                unit: { enabled: false }
              security:
                sast: { enabled: false }
            """);

        var error = Assert.Single(result.Errors);
        Assert.Equal(("acceptance.security.sast.enabled", ProfileErrorCodes.GateMandatory), (error.Path, error.Code));
    }

    [Theory]
    [InlineData("tasks: { max_parallel: 0 }", "tasks.max_parallel", 1, 5)]
    [InlineData("steps: { critic: { max_rounds: 6 } }", "steps.critic.max_rounds", 1, 5)]
    [InlineData("acceptance: { max_fixes: -1 }", "acceptance.max_fixes", 0, 5)]
    [InlineData("acceptance: { tests: { mutation: { min_score: 101 } } }", "acceptance.tests.mutation.min_score", 0, 100)]
    [InlineData("acceptance: { tests: { coverage: { min_new_lines: -5 } } }", "acceptance.tests.coverage.min_new_lines", 0, 100)]
    [InlineData("memory: { budget_tokens: 100 }", "memory.budget_tokens", 500, 16000)]
    public void Values_out_of_range_name_the_bounds(string yaml, string path, int min, int max)
    {
        var error = Single(LoadWith(yaml));

        Assert.Equal((path, ProfileErrorCodes.Range), (error.Path, error.Code));
        Assert.Equal((min, max), ((int)error.Params!["min"], (int)error.Params["max"]));
    }

    [Fact]
    public void Number_too_large_for_its_field_is_out_of_range()
    {
        var error = Single(LoadWith("tasks: { max_parallel: 99999999999 }"));

        Assert.Equal(("tasks.max_parallel", ProfileErrorCodes.Range), (error.Path, error.Code));
    }

    [Fact]
    public void Rules_without_effect_are_not_checked()
    {
        var result = LoadWith("""
            steps:
              critic: { enabled: false, max_rounds: 0 }
              publish: { enabled: false }
            acceptance:
              tests:
                mutation: { enabled: false, min_score: 500 }
            release:
              reviewers: ["not a login"]
            """);

        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Reviewer_must_be_a_login_while_the_pr_is_published()
    {
        var error = Single(LoadWith("release: { reviewers: [team-lead, \"@bad login\"] }"));

        Assert.Equal(("release.reviewers[1]", ProfileErrorCodes.ReviewerLogin), (error.Path, error.Code));
    }

    [Theory]
    [InlineData("tasks: { labels: { question: \"needs answer\" } }", "tasks.labels.question", ProfileErrorCodes.LabelInvalid)]
    [InlineData("tasks: { labels: { done: \"a,b\" } }", "tasks.labels.done", ProfileErrorCodes.LabelInvalid)]
    [InlineData("tasks: { labels: { failed: Agent } }", "tasks.labels.failed", ProfileErrorCodes.LabelDuplicate)]
    public void Issue_labels_are_single_words_and_distinct(string yaml, string path, string code)
    {
        var error = Single(LoadWith(yaml));

        Assert.Equal((path, code), (error.Path, error.Code));
    }

    [Fact]
    public void Stored_forbidden_paths_with_a_blank_or_repeated_line_still_load()
    {
        // The settings screen refuses these (T-039); a profile that already has them must stay readable to be fixed.
        var result = LoadWith("acceptance: { security: { policies: { forbidden_paths: [\"infra/**\", \" \", \"infra/**\"] } } }");

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void Custom_step_after_a_step_of_another_stage_is_rejected()
    {
        var error = Single(LoadWith("custom_steps:\n  - { name: notify, stage: release, after: implement, kind: command, run: ./notify.sh }"));

        Assert.Equal(("custom_steps[0].after", ProfileErrorCodes.AfterOutsideStage, 3), (error.Path, error.Code, error.Line));
    }

    [Theory]
    [InlineData("{ name: lint, after: verify, kind: command, run: x }", "custom_steps[0].after", ProfileErrorCodes.UnknownStep)]
    [InlineData("{ name: Lint, after: implement, kind: command, run: x }", "custom_steps[0].name", ProfileErrorCodes.NameFormat)]
    [InlineData("{ name: \"\", after: implement, kind: command, run: x }", "custom_steps[0].name", ProfileErrorCodes.NameRequired)]
    [InlineData("{ name: write-tests, after: implement, kind: command, run: x }", "custom_steps[0].name", ProfileErrorCodes.NameUnique)]
    [InlineData("{ name: review, after: implement, kind: agent }", "custom_steps[0].prompt", ProfileErrorCodes.PromptRequired)]
    [InlineData("{ name: lint, after: implement, kind: command, run: \" \" }", "custom_steps[0].run", ProfileErrorCodes.CommandRequired)]
    public void Custom_step_rules(string step, string path, string code)
    {
        var error = Single(LoadWith($"custom_steps:\n  - {step}"));

        Assert.Equal((path, code), (error.Path, error.Code));
    }

    [Fact]
    public void Custom_step_names_are_unique()
    {
        var error = Single(LoadWith("""
            custom_steps:
              - { name: lint, after: implement, kind: command, run: a }
              - { name: lint, after: judge, kind: command, run: b }
            """));

        Assert.Equal(("custom_steps[1].name", ProfileErrorCodes.NameUnique, 4), (error.Path, error.Code, error.Line));
    }

    [Fact]
    public void Hooks_and_skills_attach_to_known_worker_steps_only()
    {
        var result = LoadWith("""
            hooks:
              - { step: plan_approval, when: pre, run: ./a.sh }
              - { step: deploy, when: post, run: ./b.sh }
            skills:
              - { path: skills/x, steps: [implement, nope] }
            """);

        Assert.Equal(
            [
                ("hooks[0].step", ProfileErrorCodes.HumanGate),
                ("hooks[1].step", ProfileErrorCodes.UnknownStep),
                ("skills[0].steps[1]", ProfileErrorCodes.UnknownStep),
            ],
            result.Errors.Select(e => (e.Path, e.Code)));
    }

    [Theory]
    [InlineData("timeout: 2147483648m")]
    [InlineData("timeout: 25h")]
    [InlineData("timeout: \"45m\\n\"")]
    public void Timeouts_must_be_a_duration_up_to_a_day(string field)
    {
        var error = Single(LoadWith($"steps:\n  implement: {{ {field} }}"));

        Assert.Equal(("steps.implement.timeout", ProfileErrorCodes.Format), (error.Path, error.Code));
    }

    [Fact]
    public void Whole_number_written_as_decimal_is_an_integer()
    {
        Assert.Equal(ProfileErrorCodes.VersionUnsupported, Single(Load("version: 5.0")).Code);
        Assert.Equal(2, ProfileLoader.FromJson("""{"version":1,"tasks":{"max_parallel":2.0}}""").Profile!.Tasks.MaxParallel);
    }

    [Fact]
    public void Infinite_number_is_a_string_not_a_crash()
    {
        var error = Single(LoadWith("tasks: { max_parallel: 1e999 }"));

        Assert.Equal(("tasks.max_parallel", ProfileErrorCodes.Type), (error.Path, error.Code));
    }

    [Fact]
    public void Deep_nesting_is_a_syntax_error()
    {
        var error = Single(LoadWith("bogus: " + new string('[', 70) + new string(']', 70)));

        Assert.Equal(ProfileErrorCodes.YamlSyntax, error.Code);
    }

    [Fact]
    public void Alias_expansion_bomb_is_a_syntax_error()
    {
        var yaml = "version: 1\na: &a [x, x, x, x, x, x, x, x, x, x]\n";
        for (var i = 0; i < 8; i++)
        {
            var name = (char)('b' + i);
            var previous = (char)('a' + i);
            yaml += $"{name}: &{name} [*{previous}, *{previous}, *{previous}, *{previous}, *{previous}, *{previous}, *{previous}, *{previous}, *{previous}, *{previous}]\n";
        }

        Assert.Equal(ProfileErrorCodes.YamlSyntax, Single(Load(yaml)).Code);
    }

    [Fact]
    public void Repeated_key_in_json_is_an_error()
    {
        Assert.Equal(ProfileErrorCodes.YamlSyntax, Single(ProfileLoader.FromJson("""{"version":1,"version":1}""")).Code);
    }

    [Fact]
    public void Numeric_key_in_a_mapping_is_a_key_not_an_index()
    {
        var error = Single(LoadWith("environment:\n  services:\n    env:\n      '123': x"));

        Assert.Equal(("environment.services.env.123", ProfileErrorCodes.Format, 5), (error.Path, error.Code, error.Line));
    }

    [Fact]
    public void Error_text_shows_path_line_and_parameters()
    {
        var error = Single(LoadWith("tasks:\n  max_parallel: 9"));

        Assert.Equal("tasks.max_parallel (line 3): range min=1, max=5", error.ToString());
    }
}
