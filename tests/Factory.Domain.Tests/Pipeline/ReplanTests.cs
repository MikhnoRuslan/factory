using Factory.Domain.Pipeline;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>Back to Planning once before a STOP over rounds or fixes (T-038, profile <c>replan_before_stop</c>).</summary>
public sealed class ReplanTests
{
    private static readonly TaskPipeline Replanning = new(new PipelineOptions { ReplanBeforeStop = true });

    [Fact]
    public void An_undecided_judge_sends_the_task_back_to_planning_once()
    {
        var next = Assert.IsType<Decision.RunNext>(Replanning.Decide(Judge, StepVerdict.Undecided, new RouteState(TaskSource.Jira, 3, 0, false)));

        Assert.Equal(Planning, next.Step);
        Assert.Equal(StopCode.JudgeUndecided, next.Instead?.Code);
        Assert.Equal(new RouteState(TaskSource.Jira, 0, 0, false, Replanned: true), next.NewState);
    }

    [Fact]
    public void The_second_time_the_task_stops_for_a_human()
    {
        var stopped = Assert.IsType<Decision.Stopped>(
            Replanning.Decide(Judge, StepVerdict.Undecided, new RouteState(TaskSource.Jira, 3, 0, false, Replanned: true)));

        Assert.Equal(StopCode.JudgeUndecided, stopped.Reason.Code);
    }

    [Fact]
    public void Rejected_rounds_without_a_judge_go_back_to_planning()
    {
        var pipeline = new TaskPipeline(new PipelineOptions { ReplanBeforeStop = true, Judge = false });

        var next = Assert.IsType<Decision.RunNext>(pipeline.Decide(Critic, StepVerdict.Reject, new RouteState(TaskSource.Jira, 3, 0, false)));

        Assert.Equal((Planning, StopCode.CriticRejected), (next.Step, next.Instead?.Code));
    }

    [Fact]
    public void Exhausted_fixes_go_back_to_planning_with_fresh_counters()
    {
        var next = Assert.IsType<Decision.RunNext>(Replanning.Decide(Acceptance, StepVerdict.Fail, new RouteState(TaskSource.Jira, 2, 3, false)));

        Assert.Equal((Planning, StopCode.FixesExhausted), (next.Step, next.Instead?.Code));
        Assert.Equal(new RouteState(TaskSource.Jira, 0, 0, false, Replanned: true), next.NewState);
    }

    [Fact]
    public void Other_stops_do_not_replan()
    {
        Assert.IsType<Decision.Stopped>(Replanning.Decide(Refinement, StepVerdict.Blocked, RouteState.New(TaskSource.Jira)));
        Assert.IsType<Decision.Stopped>(Replanning.Decide(Implement, StepVerdict.NeedsHuman, new RouteState(TaskSource.Jira, 1, 1, true)));
    }

    [Fact]
    public void Off_by_default()
    {
        var stopped = Assert.IsType<Decision.Stopped>(
            new TaskPipeline(new PipelineOptions()).Decide(Judge, StepVerdict.Undecided, new RouteState(TaskSource.Jira, 3, 0, false)));

        Assert.Equal(StopCode.JudgeUndecided, stopped.Reason.Code);
        Assert.False(new PipelineOptions().ReplanBeforeStop);
    }

    [Fact]
    public void The_new_plan_waits_for_approval_on_a_manual_task_and_starts_at_round_one()
    {
        var replanned = new RouteState(TaskSource.Manual, 0, 0, false, Replanned: true);

        var wait = Assert.IsType<Decision.WaitHuman>(Replanning.Decide(Planning, StepVerdict.Done, replanned));

        Assert.Equal((WaitingKind.PlanApproval, Implement), (wait.Kind, wait.Resume));
        Assert.Equal(replanned with { CriticRound = 1 }, wait.NewState);
    }

    [Fact]
    public void A_whole_route_replans_once_then_stops()
    {
        var route = RouteTests.Simulate(Replanning, TaskSource.Jira, (step, _) =>
            step == Critic ? StepVerdict.Reject : step == Judge ? StepVerdict.Undecided : null);

        Assert.Equal(2, route.Path.Count(s => s == Planning));
        Assert.Equal(2, route.Path.Count(s => s == Judge));
        var stopped = Assert.IsType<Decision.Stopped>(route.Final);
        Assert.Equal(StopCode.JudgeUndecided, stopped.Reason.Code);
        Assert.True(stopped.State.Replanned);
        Assert.True(route.Path.Count <= Replanning.MaxRouteLength);
    }

    [Fact]
    public void Profile_flag_reaches_the_route()
    {
        var yaml = "version: 4\nsteps:\n  planning:\n    replan_before_stop: true\n";
        var loaded = Factory.Domain.Profiles.ProfileLoader.FromYaml(yaml);

        Assert.Empty(loaded.Errors);
        Assert.True(loaded.Profile!.ToPipelineOptions().ReplanBeforeStop);
    }
}
