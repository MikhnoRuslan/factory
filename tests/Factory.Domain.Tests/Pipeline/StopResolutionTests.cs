using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>The route after a human resolved a STOP, and how steps are labelled for the queue.</summary>
public sealed class StopResolutionTests
{
    private static readonly RouteState AtLastRound = new(TaskSource.Jira, 3, 0, false);

    [Fact]
    public void Taking_a_round_continues_past_the_judge_to_acceptance()
    {
        var decision = new TaskPipeline(new PipelineOptions()).ResolveStop(StopCode.JudgeUndecided, new StopResolution.TakeRound(2), AtLastRound);

        Assert.Equal(Acceptance, Assert.IsType<Decision.RunNext>(decision).Step);
    }

    [Fact]
    public void Taking_a_round_runs_the_custom_steps_after_the_judge_first()
    {
        var pipeline = new TaskPipeline(new PipelineOptions
        {
            CustomSteps = [new CustomStepDefinition("notes", "notes", CustomStepKind.Command, Stage.Production, StepKind.Judge)],
        });

        var decision = pipeline.ResolveStop(StopCode.CriticRejected, new StopResolution.TakeRound(1), AtLastRound);

        Assert.Equal(Custom("notes"), Assert.IsType<Decision.RunNext>(decision).Step);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Only_a_round_that_ran_can_be_taken(int round)
    {
        var pipeline = new TaskPipeline(new PipelineOptions());

        Assert.Throws<ArgumentOutOfRangeException>(() => pipeline.ResolveStop(StopCode.CriticRejected, new StopResolution.TakeRound(round), AtLastRound));
    }

    [Theory]
    [InlineData(StopCode.FixesExhausted)]
    [InlineData(StopCode.CustomStepFailed)]
    public void Rounds_cannot_be_taken_when_the_critic_did_not_stop_the_task(StopCode stop)
    {
        var pipeline = new TaskPipeline(new PipelineOptions());

        Assert.Throws<ArgumentException>(() => pipeline.ResolveStop(stop, new StopResolution.TakeRound(1), AtLastRound));
    }

    [Fact]
    public void Restart_goes_back_to_implement_with_fresh_counters()
    {
        var decision = new TaskPipeline(new PipelineOptions())
            .ResolveStop(StopCode.FixesExhausted, new StopResolution.Restart("use the helper"), new RouteState(TaskSource.Jira, 2, 3, true));

        var next = Assert.IsType<Decision.RunNext>(decision);
        Assert.Equal((Implement, new RouteState(TaskSource.Jira, 1, 0, false)), (next.Step, next.NewState));
    }

    [Fact]
    public void Cancel_has_no_route()
    {
        Assert.Throws<ArgumentException>(() => new TaskPipeline(new PipelineOptions()).ResolveStop(StopCode.JudgeUndecided, new StopResolution.Cancel(), AtLastRound));
    }

    [Theory]
    [InlineData("write_tests")]
    [InlineData("plan_approval")]
    [InlineData("custom:api-check")]
    public void Step_keys_round_trip(string key)
    {
        Assert.Equal(key, FromKey(key).ToKey());
    }

    [Fact]
    public void Steps_are_labelled_and_dispatched_from_the_profile()
    {
        var profile = ProfileLoader.FromYaml("""
            version: 1
            custom_steps:
              - { name: review, after: critic, kind: agent, model: gpt-6.2-sol, effort: low, prompt: Review. }
              - { name: smoke, after: acceptance, kind: command, run: ./smoke.sh }
            """).Profile!;

        Assert.Equal(new StepSpec("Refinement", Executor.Claude, "opus-5.5", Effort.High), StepCatalog.Describe(profile, Refinement));
        Assert.Equal(new StepSpec("Critic", Executor.Codex, "gpt-6.2-sol", Effort.High), StepCatalog.Describe(profile, Critic));
        Assert.Equal(new StepSpec("Acceptance", Executor.Tool, null, null), StepCatalog.Describe(profile, Acceptance));
        Assert.Equal(new StepSpec("Publish PR", Executor.Tool, null, null), StepCatalog.Describe(profile, Publish));
        Assert.Equal(new StepSpec("review", Executor.Codex, "gpt-6.2-sol", Effort.Low), StepCatalog.Describe(profile, Custom("review")));
        Assert.Equal(new StepSpec("smoke", Executor.Tool, null, null), StepCatalog.Describe(profile, Custom("smoke")));
    }
}
