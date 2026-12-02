using Factory.Domain.Profiles;

namespace Factory.Domain.Pipeline;

/// <summary>Who runs a step; workers claim only the steps of their executors.</summary>
public enum Executor
{
    Claude,
    Codex,

    /// <summary>A deterministic tool: acceptance gates, publish, command steps (Verification Runner, SCM).</summary>
    Tool,

    /// <summary>A human gate; never enqueued.</summary>
    Human,
    Orchestrator,
}

/// <summary>How a step run is labelled and dispatched: display name, executor, model and effort from the profile.</summary>
public sealed record StepSpec(string Name, Executor Executor, string? Model, Effort? Effort);

/// <summary>Turns a step of the route into a step run description for the queue, from the task's profile.</summary>
public static class StepCatalog
{
    public static StepSpec Describe(FactoryProfile profile, StepRef step)
    {
        var steps = profile.Steps;
        return step.Kind switch
        {
            StepKind.Refinement => Agent("Refinement", steps.Refinement),
            StepKind.Planning => Agent("Planning", steps.Planning),
            StepKind.PlanApproval => new StepSpec("Plan approval", Executor.Human, null, null),
            StepKind.Implement => Agent("Implement", steps.Implement),
            StepKind.WriteTests => Agent("Write tests", steps.WriteTests),
            StepKind.Critic => Agent("Critic", steps.Critic),
            StepKind.Judge => Agent("Judge", steps.Judge),
            StepKind.Acceptance => new StepSpec("Acceptance", Executor.Tool, null, null),
            StepKind.SecurityReview => SecurityReview(profile.Acceptance.Security.SecurityReview),
            StepKind.ReleaseNotes => Agent("Release notes", steps.ReleaseNotes),
            StepKind.Publish => new StepSpec("Publish PR", Executor.Tool, null, null),
            _ => Custom(profile, step.CustomId!),
        };
    }

    /// <summary>The CLI a model runs on: GPT models on Codex, everything else on Claude Code (ADR-0004).</summary>
    public static Executor ForModel(string? model) =>
        model is not null && model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? Executor.Codex : Executor.Claude;

    private static StepSpec SecurityReview(SecurityReviewSettings settings) =>
        new("Security review", ForModel(settings.Model), settings.Model, settings.Effort);

    private static StepSpec Agent(string name, StepSettings settings) =>
        new(name, ForModel(settings.Model), settings.Model, settings.Effort);

    private static StepSpec Custom(FactoryProfile profile, string id)
    {
        var custom = profile.CustomSteps.FirstOrDefault(c => c.Name == id)
            ?? throw new ArgumentException($"Custom step '{id}' is not in the profile.", nameof(id));
        return custom.Kind == CustomStepKind.Agent
            ? new StepSpec(custom.Name, ForModel(custom.Model), custom.Model, custom.Effort)
            : new StepSpec(custom.Name, Executor.Tool, null, null);
    }
}
