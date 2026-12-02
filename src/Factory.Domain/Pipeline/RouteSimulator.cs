namespace Factory.Domain.Pipeline;

/// <summary>How a simulated route ended.</summary>
public sealed record SimulatedRoute(IReadOnlyList<StepRef> Path, Decision Final, IReadOnlyList<WaitingKind> Waits);

/// <summary>
/// Runs a whole route in memory with scripted verdicts; a human always answers and approves. The reference path the
/// Orchestrator's runs are compared with (PoC-3 did the same).
/// </summary>
public static class RouteSimulator
{
    /// <param name="verdict">The verdict of a step on its n-th run (0-based) for the task.</param>
    public static SimulatedRoute Run(TaskPipeline pipeline, TaskSource source, Func<StepRef, int, StepVerdict> verdict)
    {
        var path = new List<StepRef>();
        var waits = new List<WaitingKind>();
        var runs = new Dictionary<StepRef, int>();
        var state = RouteState.New(source);
        var step = TaskPipeline.First;

        while (path.Count < pipeline.MaxRouteLength)
        {
            path.Add(step);
            var run = runs.GetValueOrDefault(step);
            runs[step] = run + 1;

            switch (pipeline.Decide(step, verdict(step, run), state))
            {
                case Decision.RunNext next:
                    (step, state) = (next.Step, next.NewState);
                    break;
                case Decision.WaitHuman wait:
                    waits.Add(wait.Kind);
                    (step, state) = (wait.Resume, wait.NewState);
                    break;
                case var final:
                    return new SimulatedRoute(path, final, waits);
            }
        }

        throw new InvalidOperationException($"The route did not end within {pipeline.MaxRouteLength} steps.");
    }

    /// <summary>The verdict a step gives when the scenario says nothing: everything succeeds, nothing to ask.</summary>
    public static StepVerdict Success(StepRef step) => step.Kind switch
    {
        StepKind.Refinement => StepVerdict.NoQuestions,
        StepKind.Critic => StepVerdict.Accept,
        StepKind.Judge => StepVerdict.Decided,
        StepKind.Acceptance or StepKind.SecurityReview or StepKind.Custom => StepVerdict.Pass,
        _ => StepVerdict.Done,
    };
}
