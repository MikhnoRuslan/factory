using Factory.Domain.Pipeline;
using static Factory.Domain.Pipeline.StepRef;
using static Factory.Domain.Tests.Pipeline.RouteTests;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>A project's own steps in the route (ADR-0014) and hooks around steps.</summary>
public sealed class CustomStepTests
{
    [Fact]
    public void Custom_steps_run_right_after_their_anchor_in_profile_order()
    {
        var pipeline = With(
            Def("lint", Stage.Production, StepKind.Implement),
            Def("smoke", Stage.Acceptance, StepKind.Acceptance),
            Def("format", Stage.Production, StepKind.Implement));

        var route = Simulate(pipeline, TaskSource.Jira);

        Assert.Equal(
            [Refinement, Planning, Implement, Custom("lint"), Custom("format"), WriteTests, Critic, Acceptance, Custom("smoke"), SecurityReview, ReleaseNotes, Publish],
            route.Path);
    }

    [Fact]
    public void Custom_step_after_implement_runs_in_every_round()
    {
        var pipeline = With(Def("lint", Stage.Production, StepKind.Implement));

        var route = Simulate(pipeline, TaskSource.Jira, (step, run) => step == Critic && run < 2 ? StepVerdict.Reject : null);

        Assert.Equal(3, route.Path.Count(s => s == Custom("lint")));
    }

    [Fact]
    public void Custom_step_after_the_critic_runs_only_when_the_critic_accepts()
    {
        var pipeline = With(Def("notify", Stage.Production, StepKind.Critic));

        var route = Simulate(pipeline, TaskSource.Jira, (step, run) => step == Critic && run == 0 ? StepVerdict.Reject : null);

        Assert.Equal(
            [Critic, Implement, WriteTests, Critic, Custom("notify"), Acceptance, SecurityReview],
            route.Path.SkipWhile(s => s != Critic).TakeWhile(s => s != ReleaseNotes));
    }

    [Fact]
    public void Custom_step_after_the_critic_does_not_run_on_the_way_to_the_judge()
    {
        var pipeline = With(Def("notify", Stage.Production, StepKind.Critic));

        var next = Assert.IsType<Decision.RunNext>(pipeline.Decide(Critic, StepVerdict.Reject, new RouteState(TaskSource.Jira, 3, 0, false)));

        Assert.Equal(Judge, next.Step);
    }

    [Fact]
    public void Custom_step_after_the_judge_cannot_complete_without_an_escalation()
    {
        var pipeline = With(Def("explain", Stage.Production, StepKind.Judge));

        Assert.Throws<ArgumentException>(
            () => pipeline.Decide(Custom("explain"), StepVerdict.Pass, new RouteState(TaskSource.Jira, 1, 0, false)));
    }

    [Fact]
    public void Custom_step_after_the_judge_runs_only_when_the_judge_ran()
    {
        var pipeline = With(Def("explain", Stage.Production, StepKind.Judge));

        var calm = Simulate(pipeline, TaskSource.Jira);
        var escalated = Simulate(pipeline, TaskSource.Jira, (step, _) => step == Critic ? StepVerdict.Reject : null);

        Assert.DoesNotContain(Custom("explain"), calm.Path);
        Assert.Equal([Judge, Custom("explain"), Acceptance], escalated.Path.Skip(escalated.Path.ToList().IndexOf(Judge)).Take(3));
    }

    [Fact]
    public void Custom_step_after_plan_approval_runs_for_every_task_and_is_where_a_manual_task_resumes()
    {
        var pipeline = With(Def("estimate", Stage.Preparation, StepKind.PlanApproval));

        var tracker = Simulate(pipeline, TaskSource.GitHub);
        var wait = Assert.IsType<Decision.WaitHuman>(pipeline.Decide(Planning, StepVerdict.Done, RouteState.New(TaskSource.Manual)));

        Assert.Equal([Planning, Custom("estimate"), Implement], tracker.Path.Skip(1).Take(3));
        Assert.Equal(Custom("estimate"), wait.Resume);
    }

    [Fact]
    public void Questions_resume_at_a_custom_step_after_refinement()
    {
        var pipeline = With(Def("triage", Stage.Preparation, StepKind.Refinement));

        var wait = Assert.IsType<Decision.WaitHuman>(pipeline.Decide(Refinement, StepVerdict.Questions, RouteState.New(TaskSource.Jira)));

        Assert.Equal(Custom("triage"), wait.Resume);
    }

    [Fact]
    public void Custom_step_of_a_turned_off_step_keeps_its_place()
    {
        var pipeline = new TaskPipeline(new PipelineOptions
        {
            WriteTests = false,
            Publish = false,
            CustomSteps = [Def("tests-script", Stage.Production, StepKind.WriteTests), Def("tag", Stage.Release, StepKind.Publish)],
        });

        var route = Simulate(pipeline, TaskSource.Jira);

        Assert.Equal([Implement, Custom("tests-script"), Critic, Acceptance, SecurityReview, Custom("tag")], route.Path.Skip(2));
        Assert.False(Assert.IsType<Decision.Done>(route.Final).Published);
    }

    [Fact]
    public void Disabled_custom_step_is_not_in_the_route()
    {
        var pipeline = With(Def("lint", Stage.Production, StepKind.Implement) with { Enabled = false });

        Assert.DoesNotContain(Custom("lint"), Simulate(pipeline, TaskSource.Jira).Path);
        Assert.Throws<ArgumentException>(() => pipeline.Decide(Custom("lint"), StepVerdict.Pass, RouteState.New(TaskSource.Jira)));
    }

    [Fact]
    public void Failed_custom_step_of_acceptance_is_failed_acceptance()
    {
        var pipeline = With(Def("smoke", Stage.Acceptance, StepKind.Acceptance));

        var next = Assert.IsType<Decision.RunNext>(pipeline.Decide(Custom("smoke"), StepVerdict.Fail, new RouteState(TaskSource.Jira, 1, 0, false)));

        Assert.Equal((Implement, 1, true), (next.Step, next.NewState.FixCount, next.NewState.InFix));
    }

    [Theory]
    [InlineData(Stage.Preparation, StepKind.Planning)]
    [InlineData(Stage.Production, StepKind.Implement)]
    [InlineData(Stage.Release, StepKind.Publish)]
    public void Failed_custom_step_outside_acceptance_stops_the_task(Stage stage, StepKind after)
    {
        var pipeline = With(Def("x", stage, after));

        var stopped = Assert.IsType<Decision.Stopped>(pipeline.Decide(Custom("x"), StepVerdict.Fail, new RouteState(TaskSource.Jira, 1, 0, false)));

        Assert.Equal(StopCode.CustomStepFailed, stopped.Reason.Code);
    }

    [Fact]
    public void Steps_lists_the_forward_line_with_custom_steps()
    {
        var pipeline = new TaskPipeline(new PipelineOptions
        {
            Critic = false,
            CustomSteps = [Def("lint", Stage.Production, StepKind.Implement), Def("explain", Stage.Production, StepKind.Judge)],
        });

        Assert.Equal(
            [Refinement, Planning, PlanApproval, Implement, Custom("lint"), WriteTests, Judge, Custom("explain"), Acceptance, SecurityReview, ReleaseNotes, Publish],
            pipeline.Steps);
    }

    [Fact]
    public void Hooks_of_a_step_come_in_profile_order_split_by_timing()
    {
        var pipeline = new TaskPipeline(new PipelineOptions
        {
            CustomSteps = [Def("lint", Stage.Production, StepKind.Implement)],
            Hooks =
            [
                new StepHook(Implement, HookTiming.Post, "post-1.sh"),
                new StepHook(Implement, HookTiming.Pre, "pre-1.sh"),
                new StepHook(Critic, HookTiming.Pre, "critic.sh"),
                new StepHook(Implement, HookTiming.Post, "post-2.sh"),
                new StepHook(Custom("lint"), HookTiming.Pre, "lint-pre.sh"),
            ],
        });

        var (pre, post) = pipeline.HooksFor(Implement);

        Assert.Equal(["pre-1.sh"], pre.Select(h => h.Run));
        Assert.Equal(["post-1.sh", "post-2.sh"], post.Select(h => h.Run));
        Assert.Equal(["lint-pre.sh"], pipeline.HooksFor(Custom("lint")).Pre.Select(h => h.Run));
        Assert.Empty(pipeline.HooksFor(Acceptance).Pre);
    }

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void Invalid_profile_is_rejected(PipelineOptions options, string problem)
    {
        var error = Assert.Throws<ArgumentException>(() => new TaskPipeline(options));

        Assert.Contains(problem, error.Message, StringComparison.Ordinal);
    }

    public static TheoryData<PipelineOptions, string> InvalidOptions => new()
    {
        { new PipelineOptions { CustomSteps = [Def("x", Stage.Release, StepKind.Implement)] }, "cannot follow Implement" },
        { new PipelineOptions { CustomSteps = [Def("x", Stage.Production, StepKind.Custom)] }, "must follow a built-in step" },
        { new PipelineOptions { CustomSteps = [Def("x", Stage.Production, StepKind.Implement), Def("x", Stage.Production, StepKind.Critic)] }, "used twice" },
        { new PipelineOptions { Hooks = [new StepHook(PlanApproval, HookTiming.Pre, "a.sh")] }, "has no hooks" },
        { new PipelineOptions { Hooks = [new StepHook(Custom("ghost"), HookTiming.Pre, "a.sh")] }, "unknown custom step 'ghost'" },
        { new PipelineOptions { Hooks = [new StepHook(Implement, HookTiming.Pre, " ")] }, "has no script" },
        { new PipelineOptions { MaxRounds = 0 }, "MaxRounds" },
        { new PipelineOptions { MaxFixes = -1 }, "MaxFixes" },
    };

    private static TaskPipeline With(params CustomStepDefinition[] customs) => new(new PipelineOptions { CustomSteps = customs });

    private static CustomStepDefinition Def(string id, Stage stage, StepKind after) =>
        new(id, id, CustomStepKind.Command, stage, after);
}
