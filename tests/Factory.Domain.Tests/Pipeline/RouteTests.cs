using Factory.Domain.Pipeline;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>Built-in route: preparation, critic rounds, judge, fixes (ADR-0008); ported from PoC-3 and extended.</summary>
public sealed class RouteTests
{
    private static readonly TaskPipeline Defaults = new(new PipelineOptions());

    [Fact]
    public void Happy_path_from_a_tracker_has_no_human_gates()
    {
        var route = Simulate(Defaults, TaskSource.Jira);

        Assert.Equal([Refinement, Planning, Implement, WriteTests, Critic, Acceptance, SecurityReview, ReleaseNotes, Publish], route.Path);
        Assert.Equal(new Decision.Done(true, new RouteState(TaskSource.Jira, 1, 0, false)), route.Final);
        Assert.Empty(route.Waits);
    }

    [Fact]
    public void Manual_task_waits_for_plan_approval_then_implements()
    {
        var decision = Defaults.Decide(Planning, StepVerdict.Done, RouteState.New(TaskSource.Manual));

        var wait = Assert.IsType<Decision.WaitHuman>(decision);
        Assert.Equal((WaitingKind.PlanApproval, Implement, 1), (wait.Kind, wait.Resume, wait.NewState.CriticRound));
    }

    [Theory]
    [InlineData(TaskSource.Jira)]
    [InlineData(TaskSource.GitHub)]
    public void Tracker_tasks_skip_plan_approval(TaskSource source)
    {
        var next = Assert.IsType<Decision.RunNext>(Defaults.Decide(Planning, StepVerdict.Done, RouteState.New(source)));

        Assert.Equal(Implement, next.Step);
    }

    [Fact]
    public void Questions_wait_for_answers_and_resume_at_planning()
    {
        var wait = Assert.IsType<Decision.WaitHuman>(Defaults.Decide(Refinement, StepVerdict.Questions, RouteState.New(TaskSource.Jira)));

        Assert.Equal((WaitingKind.Answers, Planning), (wait.Kind, wait.Resume));
    }

    [Fact]
    public void Manual_task_with_questions_waits_twice()
    {
        var route = Simulate(Defaults, TaskSource.Manual, (step, _) => step == Refinement ? StepVerdict.Questions : null);

        Assert.Equal([WaitingKind.Answers, WaitingKind.PlanApproval], route.Waits);
        Assert.IsType<Decision.Done>(route.Final);
    }

    [Fact]
    public void Rejected_round_goes_back_to_implement_with_the_next_round()
    {
        var next = Assert.IsType<Decision.RunNext>(Defaults.Decide(Critic, StepVerdict.Reject, new RouteState(TaskSource.Jira, 1, 0, false)));

        Assert.Equal((Implement, 2), (next.Step, next.NewState.CriticRound));
    }

    [Fact]
    public void Three_rejected_rounds_go_to_the_judge_who_picks_one()
    {
        var route = Simulate(Defaults, TaskSource.Jira, (step, _) => step == Critic ? StepVerdict.Reject : null);

        Assert.Equal(3, route.Path.Count(s => s == Critic));
        Assert.Equal(1, route.Path.Count(s => s == Judge));
        Assert.Equal(Acceptance, route.Path[route.Path.ToList().IndexOf(Judge) + 1]);
        Assert.IsType<Decision.Done>(route.Final);
    }

    [Fact]
    public void Undecided_judge_stops_the_task()
    {
        var route = Simulate(
            Defaults,
            TaskSource.Jira,
            (step, _) => step == Critic ? StepVerdict.Reject : step == Judge ? StepVerdict.Undecided : null);

        Assert.Equal(StopCode.JudgeUndecided, Assert.IsType<Decision.Stopped>(route.Final).Reason.Code);
    }

    [Fact]
    public void Without_the_judge_the_last_rejection_stops_the_task()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { Judge = false });

        var stopped = Assert.IsType<Decision.Stopped>(pipeline.Decide(Critic, StepVerdict.Reject, new RouteState(TaskSource.Jira, 3, 0, false)));

        Assert.Equal(StopCode.CriticRejected, stopped.Reason.Code);
    }

    [Fact]
    public void Max_rounds_comes_from_the_profile()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { MaxRounds = 1 });

        var route = Simulate(pipeline, TaskSource.Jira, (step, _) => step == Critic ? StepVerdict.Reject : null);

        Assert.Equal(1, route.Path.Count(s => s == Critic));
        Assert.Contains(Judge, route.Path);
    }

    [Fact]
    public void Failed_acceptance_uses_its_own_counter_and_stops_after_the_last_fix()
    {
        var route = Simulate(Defaults, TaskSource.Jira, (step, _) => step == Acceptance ? StepVerdict.Fail : null);

        Assert.Equal(4, route.Path.Count(s => s == Acceptance));
        Assert.DoesNotContain(Judge, route.Path);
        var stopped = Assert.IsType<Decision.Stopped>(route.Final);
        Assert.Equal((StopCode.FixesExhausted, 3, 1), (stopped.Reason.Code, stopped.NewState.FixCount, stopped.NewState.CriticRound));
    }

    [Fact]
    public void Fix_passes_once_through_the_critic_and_back_to_acceptance()
    {
        var route = Simulate(Defaults, TaskSource.Jira, (step, run) => step == Acceptance && run == 0 ? StepVerdict.Fail : null);

        Assert.Equal(
            [Refinement, Planning, Implement, WriteTests, Critic, Acceptance, Implement, WriteTests, Critic, Acceptance, SecurityReview, ReleaseNotes, Publish],
            route.Path);
    }

    [Fact]
    public void Failed_security_review_sends_the_change_to_a_fix_and_through_acceptance_again()
    {
        var route = Simulate(Defaults, TaskSource.Jira, (step, run) => step == SecurityReview && run == 0 ? StepVerdict.Fail : null);

        Assert.Equal(
            [Refinement, Planning, Implement, WriteTests, Critic, Acceptance, SecurityReview, Implement, WriteTests, Critic, Acceptance, SecurityReview, ReleaseNotes, Publish],
            route.Path);
        Assert.Equal(1, Assert.IsType<Decision.Done>(route.Final).State.FixCount);
    }

    [Fact]
    public void Security_review_failing_every_fix_stops_after_the_last_one()
    {
        var route = Simulate(Defaults, TaskSource.Jira, (step, _) => step == SecurityReview ? StepVerdict.Fail : null);

        Assert.Equal(4, route.Path.Count(s => s == SecurityReview));
        var stopped = Assert.IsType<Decision.Stopped>(route.Final);
        Assert.Equal((StopCode.FixesExhausted, 3), (stopped.Reason.Code, stopped.NewState.FixCount));
    }

    [Fact]
    public void Critic_rejecting_a_fix_burns_a_fix_not_a_round()
    {
        var next = Assert.IsType<Decision.RunNext>(Defaults.Decide(Critic, StepVerdict.Reject, new RouteState(TaskSource.Jira, 3, 1, true)));

        Assert.Equal((Implement, 3, 2, true), (next.Step, next.NewState.CriticRound, next.NewState.FixCount, next.NewState.InFix));
    }

    [Fact]
    public void Accepted_fix_leaves_fix_mode()
    {
        var next = Assert.IsType<Decision.RunNext>(Defaults.Decide(Critic, StepVerdict.Accept, new RouteState(TaskSource.Jira, 1, 1, true)));

        Assert.Equal((Acceptance, false), (next.Step, next.NewState.InFix));
    }

    [Fact]
    public void Zero_fixes_stop_at_the_first_failed_acceptance()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { MaxFixes = 0 });

        Assert.IsType<Decision.Stopped>(pipeline.Decide(Acceptance, StepVerdict.Fail, new RouteState(TaskSource.Jira, 1, 0, false)));
    }

    [Fact]
    public void Optional_steps_turned_off_are_skipped()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { WriteTests = false, Critic = false, Publish = false });

        var route = Simulate(pipeline, TaskSource.Jira);

        Assert.Equal([Refinement, Planning, Implement, Acceptance, SecurityReview], route.Path);
        Assert.False(Assert.IsType<Decision.Done>(route.Final).Published);
    }

    [Fact]
    public void Without_the_critic_a_fix_goes_straight_back_to_acceptance()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { Critic = false });

        var route = Simulate(pipeline, TaskSource.Jira, (step, run) => step == Acceptance && run == 0 ? StepVerdict.Fail : null);

        Assert.Equal([Refinement, Planning, Implement, WriteTests, Acceptance, Implement, WriteTests, Acceptance, SecurityReview, ReleaseNotes, Publish], route.Path);
    }

    [Theory]
    [InlineData(StepKind.Refinement, StepVerdict.Done)]
    [InlineData(StepKind.Critic, StepVerdict.Pass)]
    [InlineData(StepKind.Acceptance, StepVerdict.Accept)]
    [InlineData(StepKind.Implement, StepVerdict.Reject)]
    public void A_verdict_the_step_cannot_give_is_rejected(StepKind kind, StepVerdict verdict)
    {
        Assert.Throws<ArgumentException>(() => Defaults.Decide(Builtin(kind), verdict, RouteState.New(TaskSource.Jira)));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    public void Judge_cannot_complete_outside_an_escalation(int round, bool inFix)
    {
        Assert.Throws<ArgumentException>(
            () => Defaults.Decide(Judge, StepVerdict.Decided, new RouteState(TaskSource.Jira, round, inFix ? 1 : 0, inFix)));
    }

    [Fact]
    public void Without_the_critic_a_passed_fix_leaves_fix_mode()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { Critic = false });

        var route = Simulate(pipeline, TaskSource.Jira, (step, run) => step == Acceptance && run == 0 ? StepVerdict.Fail : null);

        Assert.Equal(new RouteState(TaskSource.Jira, 1, 1, false), route.Final.State);
    }

    [Fact]
    public void Long_but_finite_routes_are_simulated_to_the_end()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { MaxRounds = 200, MaxFixes = 50 });

        var route = Simulate(
            pipeline,
            TaskSource.Jira,
            (step, _) => step == Critic ? StepVerdict.Reject : step == Acceptance ? StepVerdict.Fail : null);

        Assert.Equal(StopCode.FixesExhausted, Assert.IsType<Decision.Stopped>(route.Final).Reason.Code);
        Assert.True(route.Path.Count <= pipeline.MaxRouteLength);
    }

    [Fact]
    public void A_turned_off_step_cannot_complete()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { Critic = false });

        Assert.Throws<ArgumentException>(() => pipeline.Decide(Critic, StepVerdict.Accept, RouteState.New(TaskSource.Jira)));
    }

    [Fact]
    public void Plan_approval_is_a_gate_not_a_step_that_completes()
    {
        Assert.Throws<ArgumentException>(() => Defaults.Decide(PlanApproval, StepVerdict.Done, RouteState.New(TaskSource.Manual)));
    }

    internal static SimulatedRoute Simulate(TaskPipeline pipeline, TaskSource source, Func<StepRef, int, StepVerdict?>? script = null) =>
        RouteSimulator.Run(pipeline, source, (step, run) => script?.Invoke(step, run) ?? RouteSimulator.Success(step));
}
