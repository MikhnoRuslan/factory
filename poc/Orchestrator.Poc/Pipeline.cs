namespace Orchestrator.Poc;

public enum Step
{
    Refinement,
    Planning,
    Implement,
    WriteTests,
    Critic,
    Judge,
    Acceptance,
    Publish,
}

public sealed record PipelineOptions(
    bool WriteTests = true,
    bool Critic = true,
    bool Judge = true,
    int MaxCriticRounds = 3,
    int MaxFixes = 3);

/// <summary>Routing-relevant task state. Persisted in the tasks table.</summary>
public sealed record TaskState(string Source, int CriticRound, int FixCount, bool InFix)
{
    public static TaskState New(string source) => new(source, 0, 0, false);
}

public abstract record Decision(TaskState State)
{
    public sealed record Next(Step Step, TaskState NewState) : Decision(NewState);

    public sealed record WaitHuman(string Kind, Step ResumeStep, TaskState NewState) : Decision(NewState);

    public sealed record Done(TaskState NewState) : Decision(NewState);

    public sealed record Stopped(string Reason, TaskState NewState) : Decision(NewState);
}

/// <summary>
/// The deterministic route of a task. Pure function: same completed step + verdict + state always gives the same decision.
/// Verdicts: refinement "questions"|"none"; critic "accept"|"reject"; judge "decided"|"undecided";
/// acceptance "pass"|"fail"; other steps "done".
/// </summary>
public static class Pipeline
{
    public const Step FirstStep = Step.Refinement;

    public static Decision Decide(Step completed, string verdict, TaskState s, PipelineOptions o) => completed switch
    {
        Step.Refinement => verdict == "questions"
            ? new Decision.WaitHuman("answers", Step.Planning, s)
            : new Decision.Next(Step.Planning, s),

        Step.Planning => s.Source == "manual"
            ? new Decision.WaitHuman("plan_approval", Step.Implement, s with { CriticRound = 1 })
            : new Decision.Next(Step.Implement, s with { CriticRound = 1 }),

        Step.Implement => o.WriteTests ? new Decision.Next(Step.WriteTests, s) : AfterTests(s, o),

        Step.WriteTests => AfterTests(s, o),

        Step.Critic when verdict == "accept" => new Decision.Next(Step.Acceptance, s with { InFix = false }),
        Step.Critic when s.InFix => FailedFix(s, o, "critic rejected the fix"),
        Step.Critic when s.CriticRound < o.MaxCriticRounds =>
            new Decision.Next(Step.Implement, s with { CriticRound = s.CriticRound + 1 }),
        Step.Critic when o.Judge => new Decision.Next(Step.Judge, s),
        Step.Critic => new Decision.Stopped($"critic rejected {o.MaxCriticRounds} rounds", s),

        Step.Judge => verdict == "decided"
            ? new Decision.Next(Step.Acceptance, s)
            : new Decision.Stopped("judge could not decide", s),

        Step.Acceptance => verdict == "pass"
            ? new Decision.Next(Step.Publish, s)
            : FailedFix(s, o, "acceptance failed"),

        Step.Publish => new Decision.Done(s),

        _ => throw new ArgumentOutOfRangeException(nameof(completed), completed, null),
    };

    private static Decision AfterTests(TaskState s, PipelineOptions o) =>
        o.Critic ? new Decision.Next(Step.Critic, s) : new Decision.Next(Step.Acceptance, s);

    private static Decision FailedFix(TaskState s, PipelineOptions o, string reason) =>
        s.FixCount < o.MaxFixes
            ? new Decision.Next(Step.Implement, s with { InFix = true, FixCount = s.FixCount + 1 })
            : new Decision.Stopped($"{reason}, {o.MaxFixes} fixes used", s);

    /// <summary>Runs the whole route in memory with a scripted scenario; humans always answer. Used as the expected path.</summary>
    public static (IReadOnlyList<Step> Path, string FinalStatus) Simulate(Scenario scenario, string source, PipelineOptions o)
    {
        var path = new List<Step>();
        var counts = new Dictionary<Step, int>();
        var state = TaskState.New(source);
        var step = FirstStep;
        for (var guard = 0; guard < 200; guard++)
        {
            path.Add(step);
            var index = counts.GetValueOrDefault(step);
            counts[step] = index + 1;
            switch (Decide(step, scenario.VerdictFor(step, index), state, o))
            {
                case Decision.Next next:
                    (step, state) = (next.Step, next.NewState);
                    break;
                case Decision.WaitHuman wait:
                    (step, state) = (wait.ResumeStep, wait.NewState);
                    break;
                case Decision.Done:
                    return (path, "done");
                case Decision.Stopped:
                    return (path, "stopped");
            }
        }

        throw new InvalidOperationException("route did not terminate");
    }
}

/// <summary>Scripted verdicts per step, indexed by how many times that step already ran for the task.</summary>
public sealed record Scenario(Dictionary<string, string[]> Verdicts)
{
    public static Scenario Default { get; } = new(new Dictionary<string, string[]>());

    public string VerdictFor(Step step, int index)
    {
        if (Verdicts.TryGetValue(step.ToString(), out var list) && list.Length > 0)
        {
            return list[Math.Min(index, list.Length - 1)];
        }

        return step switch
        {
            Step.Refinement => "none",
            Step.Critic => "accept",
            Step.Judge => "decided",
            Step.Acceptance => "pass",
            _ => "done",
        };
    }
}
