using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using Factory.Domain.Risk;
using static Factory.Domain.Tests.Profiles.ProfileTestData;

namespace Factory.Domain.Tests.Risk;

/// <summary>The risk of a change by code from its files (T-041): the factory's rules, the project's rules and the size.</summary>
public sealed class RiskClassifierTests
{
    private static readonly RiskSettings Defaults = new();

    private static ChangedFile Modified(string path, int lines = 5) => new(path, DiffChangeKind.Modified, lines, 0);

    private static RiskAssessment Assess(params ChangedFile[] files) => RiskClassifier.Assess(files, Defaults);

    [Fact]
    public void Small_change_of_code_and_its_tests_is_low_and_trivial()
    {
        var risk = Assess(Modified("src/Orders/Export.cs", 4), new ChangedFile("tests/Orders.Tests/ExportTests.cs", DiffChangeKind.Added, 5, 0));

        Assert.Equal((RiskLevel.Low, ChangeSize.Trivial, 9, 2), (risk.Level, risk.Size, risk.Lines, risk.Files));
        Assert.Empty(risk.Reasons);
    }

    [Fact]
    public void Lite_change_stays_low_up_to_the_thresholds()
    {
        var risk = Assess(Modified("src/Orders/Export.cs", 60), Modified("src/Orders/Csv.cs", 40));

        Assert.Equal((RiskLevel.Low, ChangeSize.Lite), (risk.Level, risk.Size));
    }

    [Theory]
    [InlineData("src/Data/Migrations/20261204_AddOrders.cs", RiskReasons.Migration)]
    [InlineData("db/schema/V3__orders.sql", RiskReasons.Migration)]
    [InlineData(".github/workflows/ci.yml", RiskReasons.Ci)]
    [InlineData("azure-pipelines.yml", RiskReasons.Ci)]
    [InlineData("src/Auth/TokenValidator.cs", RiskReasons.Auth)]
    [InlineData("src/Web/SignInManager.cs", RiskReasons.Auth)]
    [InlineData("src/Api/OAuthCallback.cs", RiskReasons.Auth)]
    [InlineData("src/Billing/InvoiceService.cs", RiskReasons.Money)]
    [InlineData("src/Checkout/PaymentGateway.ts", RiskReasons.Money)]
    [InlineData("setup/Installer.wxs", RiskReasons.Installer)]
    [InlineData("src/AutoUpdater/Program.cs", RiskReasons.Installer)]
    public void Sensitive_paths_are_high(string path, string reason)
    {
        var risk = Assess(Modified(path));

        Assert.Equal((RiskLevel.High, ChangeSize.Full), (risk.Level, risk.Size));
        Assert.Contains(risk.Reasons, r => r.Code == reason && r.Path == path && r.Level == RiskLevel.High);
    }

    [Theory]
    [InlineData("src/Api/appsettings.Production.json", RiskReasons.Config)]
    [InlineData("Dockerfile", RiskReasons.Config)]
    [InlineData("deploy/values.yaml", RiskReasons.Config)]
    [InlineData("src/Orders/Orders.csproj", RiskReasons.Dependencies)]
    [InlineData("Directory.Packages.props", RiskReasons.Dependencies)]
    [InlineData("package-lock.json", RiskReasons.Dependencies)]
    [InlineData("src/Api/Controllers/OrdersController.cs", RiskReasons.PublicApi)]
    [InlineData("proto/orders.proto", RiskReasons.PublicApi)]
    public void Wide_paths_are_medium(string path, string reason)
    {
        var risk = Assess(Modified(path));

        Assert.Equal(RiskLevel.Medium, risk.Level);
        Assert.Contains(risk.Reasons, r => r.Code == reason && r.Level == RiskLevel.Medium);
    }

    [Theory]
    [InlineData("tests/Auth.Tests/LoginTests.cs")]
    [InlineData("src/Billing/InvoiceService.test.ts")]
    [InlineData("docs/payments.md")]
    [InlineData("src/Books/AuthorList.cs")]
    [InlineData("src/Parsing/SyntaxTree.cs")]
    public void Tests_documents_and_look_alike_words_are_not_sensitive(string path)
    {
        Assert.Equal(RiskLevel.Low, Assess(Modified(path)).Level);
    }

    [Fact]
    public void Deleted_file_is_high_and_a_rename_is_not_a_deletion()
    {
        Assert.Equal(RiskLevel.High, Assess(new ChangedFile("src/Legacy/Export.cs", DiffChangeKind.Deleted, 0, 120)).Level);
        Assert.Equal(RiskLevel.Low, Assess(new ChangedFile("src/Orders/Export.cs", DiffChangeKind.Renamed, 1, 1)).Level);
    }

    [Fact]
    public void Rename_is_judged_by_its_old_path_too()
    {
        var moved = new ChangedFile("docs/old/V3__orders.txt", DiffChangeKind.Renamed, 0, 0, OldPath: "db/migrations/V3__orders.sql");

        var risk = Assess(moved);

        Assert.Equal(RiskLevel.High, risk.Level);
        Assert.Contains(risk.Reasons, r => r.Code == RiskReasons.Migration && r.Path == "db/migrations/V3__orders.sql");
        Assert.Null(DiffNoise.Of(moved with { Path = "docs/old/V3__orders.min.js" }));
    }

    [Fact]
    public void Many_files_or_lines_make_a_change_at_least_medium_and_full()
    {
        var files = Enumerable.Range(1, 21).Select(i => Modified($"src/Orders/File{i}.cs", 1)).ToArray();

        var many = Assess(files);
        var longer = Assess(Modified("src/Orders/Export.cs", 101));

        Assert.Equal((RiskLevel.Medium, ChangeSize.Full), (many.Level, many.Size));
        Assert.Contains(many.Reasons, r => r.Code == RiskReasons.ManyFiles);
        Assert.Equal((RiskLevel.Medium, ChangeSize.Full), (longer.Level, longer.Size));
        Assert.Contains(longer.Reasons, r => r.Code == RiskReasons.ManyLines);
    }

    [Fact]
    public void Lock_minified_and_generated_files_do_not_count_toward_the_size()
    {
        var risk = Assess(
            Modified("src/Orders/Export.cs", 8),
            Modified("web/yarn.lock", 4000),
            Modified("web/dist/app.min.js", 900),
            Modified("web/dist/app.js.map", 900),
            new ChangedFile("src/Generated/Client.cs", DiffChangeKind.Modified, 3000, 0, Generated: true));

        Assert.Equal((8, 1), (risk.Lines, risk.Files));
    }

    [Fact]
    public void Project_rules_add_to_the_factorys_and_only_raise_the_level()
    {
        var settings = new RiskSettings { Rules = new Dictionary<string, RiskLevel> { ["src/Pricing/**"] = RiskLevel.High, ["docs/**"] = RiskLevel.Low } };

        var risk = RiskClassifier.Assess([Modified("src/Pricing/Discounts.cs"), Modified("src/Api/appsettings.json")], settings);

        Assert.Equal(RiskLevel.High, risk.Level);
        Assert.Contains(risk.Reasons, r => r is { Code: RiskReasons.ProjectRule, Rule: "src/Pricing/**", Path: "src/Pricing/Discounts.cs" });
        Assert.Contains(risk.Reasons, r => r.Code == RiskReasons.Config);
    }

    [Fact]
    public void Thresholds_come_from_the_profile()
    {
        var profile = LoadWith("""
            acceptance:
              change_size: { trivial_lines: 2, lite_lines: 5, lite_files: 1 }
              security:
                policies:
                  risk: { "src/Pricing/**": high }
            """).Profile!;
        var settings = RiskSettings.Of(profile);

        Assert.Equal((2, 5, 1), (settings.TrivialLines, settings.LiteLines, settings.LiteFiles));
        Assert.Equal(RiskLevel.High, settings.Rules["src/Pricing/**"]);
        Assert.Equal(RiskLevel.Medium, RiskClassifier.Assess([Modified("a.cs", 3), Modified("b.cs", 1)], settings).Level);
    }

    [Fact]
    public void Task_keeps_the_highest_level_and_every_reason_across_rounds()
    {
        var first = Assess(Modified("db/migrations/V3__orders.sql"));
        var second = Assess(Modified("src/Orders/Export.cs", 3));

        var combined = RiskAssessment.Combine(first, second);

        Assert.Equal((RiskLevel.High, ChangeSize.Full, 3), (combined.Level, combined.Size, combined.Lines));
        Assert.Contains(combined.Reasons, r => r.Code == RiskReasons.Migration);
        Assert.Equal(combined.Reasons, RiskAssessment.FromJson(combined.ToJson())!.Reasons);
    }

    [Fact]
    public void Pull_request_names_the_published_change_at_the_level_of_a_discarded_attempt()
    {
        // The first attempt added a migration, then a return to Planning started again from the base commit (T-038).
        var task = Assess(Modified("db/migrations/V3__orders.sql"));
        var published = Assess(Modified("src/Orders/Export.cs", 3));

        var shown = RiskAssessment.Published(task, published);

        Assert.Equal(RiskLevel.High, shown.Level);
        Assert.DoesNotContain(shown.Reasons, r => r.Code == RiskReasons.Migration);
        Assert.Contains(shown.Reasons, r => r.Code == RiskReasons.EarlierAttempt);
        Assert.Same(published, RiskAssessment.Published(null, published));
        Assert.Same(published, RiskAssessment.Published(published, published));
    }

    [Fact]
    public void Finding_left_to_a_person_makes_the_change_high_without_changing_its_size()
    {
        var low = Assess(Modified("src/Orders/Export.cs", 3));

        var raised = RiskAssessment.WithReasons(low, [new RiskReason(RiskReasons.SecurityDecision, RiskLevel.High, "src/Orders/Export.cs", "authz")]);

        Assert.Equal((RiskLevel.High, ChangeSize.Trivial, 3, 1), (raised.Level, raised.Size, raised.Lines, raised.Files));
        Assert.Contains(raised.Reasons, r => r.Code == RiskReasons.SecurityDecision);
    }

    [Theory]
    [InlineData("package-lock.json", false, DiffNoise.Lock)]
    [InlineData("web/static/vendor.min.css", false, DiffNoise.Minified)]
    [InlineData("web/app.js.map", false, DiffNoise.SourceMap)]
    [InlineData("src/Client.g.cs", true, DiffNoise.GeneratedCode)]
    [InlineData("src/Migrations/20261204_Orders.Designer.cs", true, null)]
    [InlineData("db/V3__orders.sql", true, null)]
    [InlineData("src/Orders/Export.cs", false, null)]
    public void Critic_and_judge_skip_noise_but_never_a_migration(string path, bool generated, string? reason)
    {
        Assert.Equal(reason, DiffNoise.Of(new ChangedFile(path, DiffChangeKind.Modified, 1, 1, generated)));
    }

    [Fact]
    public void Generated_files_are_known_by_a_marker_in_their_first_lines()
    {
        Assert.True(DiffNoise.IsGenerated(["// <auto-generated />", "namespace X;"]));
        Assert.True(DiffNoise.IsGenerated(["# @generated by protoc"]));
        Assert.False(DiffNoise.IsGenerated(["a", "b", "c", "d", "e", "// <auto-generated />"]));
    }

    [Fact]
    public void Format_4_profile_gets_the_risk_defaults()
    {
        var profile = Load("version: 4").Profile!;

        Assert.Equal(ProfileFormat.LatestVersion, profile.Version);
        Assert.Equal((10, 100, 20), (profile.Acceptance.ChangeSize.TrivialLines, profile.Acceptance.ChangeSize.LiteLines, profile.Acceptance.ChangeSize.LiteFiles));
        Assert.Empty(profile.Acceptance.Security.Policies.Risk);
        Assert.True(profile.Steps.Critic.HasSecondReviewer);
        Assert.NotEqual(profile.Steps.Critic.Model, profile.Steps.Critic.SecondReviewer!.Model);
        Assert.False(profile.Steps.Judge.SkipOnLowRisk);
        Assert.False(profile.ToPipelineOptions().SkipJudgeOnLowRisk);
    }

    [Theory]
    [InlineData("acceptance:\n  change_size: { lite_lines: 0 }", "acceptance.change_size.lite_lines")]
    [InlineData("acceptance:\n  change_size: { trivial_lines: 50, lite_lines: 20 }", "acceptance.change_size.trivial_lines")]
    [InlineData("acceptance:\n  change_size: { lite_files: 0 }", "acceptance.change_size.lite_files")]
    [InlineData("acceptance:\n  security:\n    policies:\n      risk: { \"src/**\": critical }", "acceptance.security.policies.risk")]
    public void Wrong_risk_settings_are_reported(string yaml, string path)
    {
        var result = LoadWith(yaml);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Path.StartsWith(path, StringComparison.Ordinal));
    }

    [Fact]
    public void Second_reviewer_on_the_critics_own_model_is_an_error()
    {
        var result = LoadWith("steps:\n  critic: { model: opus-5.5, second_reviewer: { model: opus-5.5 } }");

        Assert.Contains(result.Errors, e => e.Path == "steps.critic.second_reviewer.model" && e.Code == ProfileErrorCodes.SameModel);
    }
}

/// <summary>What the risk changes on the route (T-041): a low-risk change may go without the judge.</summary>
public sealed class RiskRouteTests
{
    private static RouteState LastRejected(RiskLevel? risk) => new(TaskSource.Jira, 3, 0, false, Risk: risk);

    [Fact]
    public void Judge_is_skipped_for_a_low_risk_change_only_when_the_profile_says_so()
    {
        var skipping = new TaskPipeline(new PipelineOptions { SkipJudgeOnLowRisk = true });
        var strict = new TaskPipeline(new PipelineOptions());

        var stop = Assert.IsType<Decision.Stopped>(skipping.Decide(StepRef.Critic, StepVerdict.Reject, LastRejected(RiskLevel.Low)));
        Assert.Equal(StopCode.CriticRejected, stop.Reason.Code);
        Assert.Equal(StepRef.Judge, Assert.IsType<Decision.RunNext>(strict.Decide(StepRef.Critic, StepVerdict.Reject, LastRejected(RiskLevel.Low))).Step);
    }

    [Theory]
    [InlineData(RiskLevel.Medium)]
    [InlineData(RiskLevel.High)]
    [InlineData(null)]
    public void Judge_still_decides_a_change_that_is_not_low_or_not_assessed(RiskLevel? risk)
    {
        var skipping = new TaskPipeline(new PipelineOptions { SkipJudgeOnLowRisk = true });

        Assert.Equal(StepRef.Judge, Assert.IsType<Decision.RunNext>(skipping.Decide(StepRef.Critic, StepVerdict.Reject, LastRejected(risk))).Step);
    }

    [Fact]
    public void Risk_rides_along_the_route_state()
    {
        var pipeline = new TaskPipeline(new PipelineOptions());
        var state = new RouteState(TaskSource.Jira, 1, 0, false, Risk: RiskLevel.High);

        var next = Assert.IsType<Decision.RunNext>(pipeline.Decide(StepRef.Implement, StepVerdict.Done, state));

        Assert.Equal(RiskLevel.High, next.NewState.Risk);
    }
}
