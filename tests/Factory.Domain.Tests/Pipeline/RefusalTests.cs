using Factory.Domain.Pipeline;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>A task the factory refuses, and a fix that needs a person (T-037): both stop at once with their own code.</summary>
public sealed class RefusalTests
{
    private static readonly TaskPipeline Defaults = new(new PipelineOptions());

    [Theory]
    [InlineData(TaskSource.Jira)]
    [InlineData(TaskSource.Manual)]
    public void Refinement_that_refuses_the_task_stops_it_before_planning(TaskSource source)
    {
        var stop = Assert.IsType<Decision.Stopped>(Defaults.Decide(Refinement, StepVerdict.Blocked, RouteState.New(source)));

        Assert.Equal(StopCode.TaskBlocked, stop.Reason.Code);
        Assert.Equal(RouteState.New(source), stop.NewState);
    }

    [Theory]
    [InlineData(TaskSource.Jira)]
    [InlineData(TaskSource.Manual)]
    public void Planning_that_refuses_the_task_stops_it_before_plan_approval(TaskSource source)
    {
        var state = RouteState.New(source);

        var stop = Assert.IsType<Decision.Stopped>(Defaults.Decide(Planning, StepVerdict.Blocked, state));

        Assert.Equal(StopCode.TaskBlocked, stop.Reason.Code);
        Assert.Equal(state, stop.NewState);
    }

    [Fact]
    public void Restarting_a_refused_task_starts_again_from_refinement_with_fresh_counters()
    {
        var next = Assert.IsType<Decision.RunNext>(
            Defaults.ResolveStop(StopCode.TaskBlocked, new StopResolution.Restart("It is the new invoices only."), RouteState.New(TaskSource.Jira)));

        Assert.Equal((Refinement, 0, 0, false), (next.Step, next.NewState.CriticRound, next.NewState.FixCount, next.NewState.InFix));
    }

    [Fact]
    public void A_refused_task_has_no_round_to_take()
    {
        Assert.Throws<ArgumentException>(() => Defaults.ResolveStop(StopCode.TaskBlocked, new StopResolution.TakeRound(1), RouteState.New(TaskSource.Jira)));
    }

    [Fact]
    public void Fix_that_needs_a_human_stops_the_task_without_spending_the_fixes_left()
    {
        var inFix = new RouteState(TaskSource.Jira, 1, 1, true);

        var stop = Assert.IsType<Decision.Stopped>(Defaults.Decide(Implement, StepVerdict.NeedsHuman, inFix));

        Assert.Equal(StopCode.NeedsHuman, stop.Reason.Code);
        Assert.Equal(1, stop.NewState.FixCount);
    }

    [Fact]
    public void Restarting_after_a_fix_that_needed_a_human_goes_back_to_implement()
    {
        var next = Assert.IsType<Decision.RunNext>(
            Defaults.ResolveStop(StopCode.NeedsHuman, new StopResolution.Restart("Keep the endpoint open."), new RouteState(TaskSource.Jira, 1, 2, true)));

        Assert.Equal((Implement, 1, 0), (next.Step, next.NewState.CriticRound, next.NewState.FixCount));
    }

    [Theory]
    [InlineData(StepKind.WriteTests)]
    [InlineData(StepKind.Critic)]
    public void Only_refinement_and_planning_refuse_and_only_implement_asks_for_a_human(StepKind kind)
    {
        var state = new RouteState(TaskSource.Jira, 1, 0, false);

        Assert.Throws<ArgumentException>(() => Defaults.Decide(Builtin(kind), StepVerdict.Blocked, state));
        Assert.Throws<ArgumentException>(() => Defaults.Decide(Builtin(kind), StepVerdict.NeedsHuman, state));
    }
}
