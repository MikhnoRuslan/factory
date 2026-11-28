using Orchestrator.Poc;

namespace Orchestrator.Poc.Tests;

public class PipelineTests
{
    private static readonly PipelineOptions Defaults = new();

    [Fact]
    public void Happy_path_from_jira_has_no_human_steps()
    {
        var (path, status) = Pipeline.Simulate(Scenario.Default, "jira", Defaults);

        Assert.Equal("done", status);
        Assert.Equal(
            [Step.Refinement, Step.Planning, Step.Implement, Step.WriteTests, Step.Critic, Step.Acceptance, Step.Publish],
            path);
    }

    [Fact]
    public void Manual_task_waits_for_plan_approval_and_jira_task_does_not()
    {
        var state = TaskState.New("manual");

        Assert.IsType<Decision.WaitHuman>(Pipeline.Decide(Step.Planning, "done", state, Defaults));
        Assert.IsType<Decision.Next>(Pipeline.Decide(Step.Planning, "done", TaskState.New("jira"), Defaults));
    }

    [Fact]
    public void Questions_in_refinement_wait_for_answers_then_resume_planning()
    {
        var decision = Assert.IsType<Decision.WaitHuman>(Pipeline.Decide(Step.Refinement, "questions", TaskState.New("jira"), Defaults));

        Assert.Equal("answers", decision.Kind);
        Assert.Equal(Step.Planning, decision.ResumeStep);
    }

    [Fact]
    public void Critic_rejecting_three_rounds_goes_to_judge()
    {
        var scenario = new Scenario(new() { ["Critic"] = ["reject"], ["Judge"] = ["decided"] });

        var (path, status) = Pipeline.Simulate(scenario, "jira", Defaults);

        Assert.Equal("done", status);
        Assert.Equal(3, path.Count(s => s == Step.Critic));
        Assert.Equal(1, path.Count(s => s == Step.Judge));
    }

    [Fact]
    public void Undecided_judge_stops_the_task()
    {
        var scenario = new Scenario(new() { ["Critic"] = ["reject"], ["Judge"] = ["undecided"] });

        Assert.Equal("stopped", Pipeline.Simulate(scenario, "jira", Defaults).FinalStatus);
    }

    [Fact]
    public void Without_judge_three_rejections_stop_the_task()
    {
        var state = new TaskState("jira", 3, 0, false);

        var decision = Pipeline.Decide(Step.Critic, "reject", state, Defaults with { Judge = false });

        Assert.IsType<Decision.Stopped>(decision);
    }

    [Fact]
    public void Acceptance_failures_use_separate_fix_counter_and_stop_after_three_fixes()
    {
        var scenario = new Scenario(new() { ["Acceptance"] = ["fail"] });

        var (path, status) = Pipeline.Simulate(scenario, "jira", Defaults);

        Assert.Equal("stopped", status);
        Assert.Equal(4, path.Count(s => s == Step.Acceptance));
        Assert.Equal(0, path.Count(s => s == Step.Judge));
    }

    [Fact]
    public void Critic_rejecting_a_fix_burns_a_fix_attempt_not_a_critic_round()
    {
        var inFix = new TaskState("jira", 1, 1, true);

        var decision = Assert.IsType<Decision.Next>(Pipeline.Decide(Step.Critic, "reject", inFix, Defaults));

        Assert.Equal(Step.Implement, decision.Step);
        Assert.Equal(2, decision.NewState.FixCount);
        Assert.Equal(1, decision.NewState.CriticRound);
    }

    [Fact]
    public void Disabled_write_tests_and_critic_go_straight_to_acceptance()
    {
        var options = Defaults with { WriteTests = false, Critic = false };

        var (path, _) = Pipeline.Simulate(Scenario.Default, "jira", options);

        Assert.Equal([Step.Refinement, Step.Planning, Step.Implement, Step.Acceptance, Step.Publish], path);
    }

    [Fact]
    public void Same_input_always_gives_same_route()
    {
        var scenario = new Scenario(new() { ["Critic"] = ["reject", "accept"], ["Acceptance"] = ["fail", "pass"] });

        var first = Pipeline.Simulate(scenario, "manual", Defaults);
        var second = Pipeline.Simulate(scenario, "manual", Defaults);

        Assert.Equal(first.Path, second.Path);
        Assert.Equal(first.FinalStatus, second.FinalStatus);
    }
}
