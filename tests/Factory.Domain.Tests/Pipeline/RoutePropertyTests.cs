using Factory.Domain.Pipeline;
using static Factory.Domain.Pipeline.StepRef;

namespace Factory.Domain.Tests.Pipeline;

/// <summary>
/// Properties that hold for any verdicts: the route is deterministic, always ends, and never exceeds the round and fix
/// limits (worst case per ADR-0008: all rounds, the judge, all fixes).
/// </summary>
public sealed class RoutePropertyTests
{
    private static readonly StepVerdict[] RefinementVerdicts = [StepVerdict.NoQuestions, StepVerdict.Questions];
    private static readonly StepVerdict[] CriticVerdicts = [StepVerdict.Accept, StepVerdict.Reject];
    private static readonly StepVerdict[] JudgeVerdicts = [StepVerdict.Decided, StepVerdict.Undecided];
    private static readonly StepVerdict[] CheckVerdicts = [StepVerdict.Pass, StepVerdict.Fail];

    public static TheoryData<PipelineOptions> Profiles => new()
    {
        new PipelineOptions(),
        new PipelineOptions { Judge = false, MaxRounds = 2, MaxFixes = 1 },
        new PipelineOptions { Critic = false, WriteTests = false, Publish = false },
        new PipelineOptions
        {
            MaxRounds = 5,
            MaxFixes = 4,
            CustomSteps =
            [
                new CustomStepDefinition("triage", "triage", CustomStepKind.Agent, Stage.Preparation, StepKind.Refinement),
                new CustomStepDefinition("lint", "lint", CustomStepKind.Command, Stage.Production, StepKind.Implement),
                new CustomStepDefinition("explain", "explain", CustomStepKind.Agent, Stage.Production, StepKind.Judge),
                new CustomStepDefinition("smoke", "smoke", CustomStepKind.Command, Stage.Acceptance, StepKind.Acceptance),
            ],
        },
    };

    [Theory]
    [MemberData(nameof(Profiles))]
    public void Any_verdicts_give_a_deterministic_bounded_route(PipelineOptions options)
    {
        var pipeline = new TaskPipeline(options);

        for (var seed = 0; seed < 500; seed++)
        {
            foreach (var source in new[] { TaskSource.Manual, TaskSource.Jira })
            {
                var first = RouteSimulator.Run(pipeline, source, Script(seed));
                var second = RouteSimulator.Run(new TaskPipeline(options), source, Script(seed));

                Assert.Equal(first.Path, second.Path);
                Assert.Equal(first.Final, second.Final);
                Assert.True(first.Final is Decision.Done or Decision.Stopped);

                var critic = first.Path.Count(s => s == Critic);
                Assert.True(critic <= options.MaxRounds + options.MaxFixes, $"seed {seed}: {critic} critic runs");
                Assert.True(first.Path.Count(s => s == Judge) <= 1, $"seed {seed}: judge ran twice");
                Assert.True(first.Path.Count(s => s == Acceptance) <= options.MaxFixes + 1, $"seed {seed}: too many acceptance runs");
                Assert.True(first.Path.Count(s => s == Implement) <= options.MaxRounds + options.MaxFixes, $"seed {seed}: too many implement runs");
                Assert.True(first.Final.State.FixCount <= options.MaxFixes);
                // Tracker tasks never wait for plan approval; manual tasks always do before implementing.
                var reachedImplement = first.Path.Contains(Implement);
                Assert.Equal(source == TaskSource.Manual && reachedImplement, first.Waits.Contains(WaitingKind.PlanApproval));
            }
        }
    }

    /// <summary>A reproducible verdict per (step, run) from the seed.</summary>
    private static Func<StepRef, int, StepVerdict> Script(int seed) => (step, run) =>
    {
        var random = new Random(HashCode.Combine(seed, step.ToString().GetHashCode(StringComparison.Ordinal), run));
        return step.Kind switch
        {
            StepKind.Refinement => Pick(random, RefinementVerdicts),
            StepKind.Critic => Pick(random, CriticVerdicts),
            StepKind.Judge => Pick(random, JudgeVerdicts),
            StepKind.Acceptance or StepKind.SecurityReview or StepKind.Custom => Pick(random, CheckVerdicts),
            _ => StepVerdict.Done,
        };
    };

    private static StepVerdict Pick(Random random, StepVerdict[] verdicts) => verdicts[random.Next(verdicts.Length)];
}
