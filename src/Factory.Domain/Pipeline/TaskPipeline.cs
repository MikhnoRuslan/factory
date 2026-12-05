using Factory.Domain.Risk;

namespace Factory.Domain.Pipeline;

/// <summary>
/// The deterministic route of a task (ADR-0001, ADR-0008, ADR-0014): which step runs after a completed one, from the
/// step's verdict, the task's route state and the profile. A pure function of its inputs; the Orchestrator persists the
/// returned state together with the transition.
/// </summary>
/// <remarks>
/// <para>The forward line is Refinement → Planning → Plan approval → Implement → Write tests → Critic → Acceptance →
/// Release notes → Publish; Release notes goes with Publish PR. Each built-in step is followed by the custom steps anchored to it, in profile order.</para>
/// <para>Custom steps run only when their anchor completes successfully and the route moves on along the line: never
/// on a loop back (a new critic round, a fix). Custom steps after Critic run only when the critic accepts, not on the
/// way to the judge; custom steps after Judge run only when the judge picked a round; custom steps after Plan approval
/// run for every task, whether or not it waited for approval. Turning off Write tests, Critic or Publish removes the
/// step but keeps the custom steps anchored to it in place.</para>
/// <para>Hooks run around steps a worker executes; Plan approval is a human gate and has none.</para>
/// <para>A failed custom step of the acceptance stage counts as failed acceptance (fix loop); elsewhere it stops the
/// task for a human.</para>
/// </remarks>
public sealed class TaskPipeline
{
    private static readonly StepKind[] Line =
    [
        StepKind.Refinement, StepKind.Planning, StepKind.PlanApproval, StepKind.Implement, StepKind.WriteTests,
        StepKind.Critic, StepKind.Judge, StepKind.Acceptance, StepKind.SecurityReview, StepKind.ReleaseNotes, StepKind.Publish,
    ];

    private readonly PipelineOptions _options;
    private readonly Segment[] _segments;
    private readonly Dictionary<string, CustomStepDefinition> _customs;

    public TaskPipeline(PipelineOptions options)
    {
        var errors = Validate(options);
        if (errors.Count > 0)
        {
            throw new ArgumentException("Invalid pipeline options: " + string.Join(" ", errors), nameof(options));
        }

        _options = options;
        _customs = options.CustomSteps.ToDictionary(c => c.Id, StringComparer.Ordinal);
        _segments = [.. Line.Select(kind => new Segment(
            kind,
            IsActive(kind, options),
            [.. options.CustomSteps.Where(c => c.Enabled && c.After == kind).Select(c => c.Id)]))];
    }

    public static StepRef First => StepRef.Refinement;

    /// <summary>
    /// An upper bound on steps in one task's route: every critic round and fix repeats at most the whole line, and a
    /// return to Planning (T-038) repeats all of that once.
    /// </summary>
    public int MaxRouteLength =>
        (_options.MaxRounds + _options.MaxFixes + 2) * (Line.Length + _customs.Count) * (_options.ReplanBeforeStop ? 2 : 1);

    /// <summary>
    /// The forward line for display: active built-in steps with their custom steps, Plan approval and Judge included
    /// (they are taken only for manual tasks and after the last rejected round).
    /// </summary>
    public IReadOnlyList<StepRef> Steps =>
        [.. _segments.SelectMany(s => (s.Active ? [StepRef.Builtin(s.Kind)] : Array.Empty<StepRef>()).Concat(s.Customs.Select(StepRef.Custom)))];

    /// <summary>Rules a profile must satisfy; T-006 turns them into validation codes for the UI.</summary>
    public static IReadOnlyList<string> Validate(PipelineOptions options)
    {
        var errors = new List<string>();
        if (options.MaxRounds < 1)
        {
            errors.Add("MaxRounds must be at least 1.");
        }

        if (options.MaxFixes < 0)
        {
            errors.Add("MaxFixes must not be negative.");
        }

        foreach (var duplicate in options.CustomSteps.GroupBy(c => c.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            errors.Add($"Custom step id '{duplicate.Key}' is used twice.");
        }

        foreach (var custom in options.CustomSteps)
        {
            if (string.IsNullOrWhiteSpace(custom.Id))
            {
                errors.Add("A custom step has no id.");
            }
            else if (custom.After == StepKind.Custom)
            {
                errors.Add($"Custom step '{custom.Id}' must follow a built-in step.");
            }
            else if (Stages.Of(custom.After) != custom.Stage)
            {
                errors.Add($"Custom step '{custom.Id}' of stage {custom.Stage} cannot follow {custom.After}.");
            }
        }

        var ids = options.CustomSteps.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var hook in options.Hooks)
        {
            if (hook.Step.Kind == StepKind.PlanApproval)
            {
                errors.Add("Plan approval is a human gate and has no hooks.");
            }
            else if (hook.Step.IsCustom && !ids.Contains(hook.Step.CustomId!))
            {
                errors.Add($"Hook refers to unknown custom step '{hook.Step.CustomId}'.");
            }

            if (string.IsNullOrWhiteSpace(hook.Run))
            {
                errors.Add($"Hook of {hook.Step} has no script.");
            }
        }

        return errors;
    }

    /// <summary>Hooks of a step in profile order; the worker runs them around the step (T-005, T-007).</summary>
    public (IReadOnlyList<StepHook> Pre, IReadOnlyList<StepHook> Post) HooksFor(StepRef step)
    {
        var hooks = _options.Hooks.Where(h => h.Step == step).ToList();
        return ([.. hooks.Where(h => h.Timing == HookTiming.Pre)], [.. hooks.Where(h => h.Timing == HookTiming.Post)]);
    }

    public Decision Decide(StepRef completed, StepVerdict verdict, RouteState state)
    {
        if (completed.IsCustom)
        {
            return DecideCustom(completed, verdict, state);
        }

        if (completed.Kind != StepKind.PlanApproval && !IsActive(completed.Kind, _options))
        {
            throw new ArgumentException($"{completed} is turned off in this profile and cannot have run.", nameof(completed));
        }

        if (completed.Kind == StepKind.Judge)
        {
            RequireEscalation(completed, state);
        }

        return completed.Kind switch
        {
            StepKind.Refinement => Expect(completed, verdict, StepVerdict.NoQuestions, StepVerdict.Questions, StepVerdict.Blocked) switch
            {
                StepVerdict.Questions => new Decision.WaitHuman(WaitingKind.Answers, ResumeAfter(completed, state), state),
                StepVerdict.Blocked => new Decision.Stopped(new StopReason(StopCode.TaskBlocked, "refinement refused the task"), state),
                _ => Advance(completed, state),
            },

            StepKind.Planning => AfterPlanning(verdict, state),

            // A fix that needs a human stops at once: the fixes left would be spent on what no fix can answer.
            StepKind.Implement => Expect(completed, verdict, StepVerdict.Done, StepVerdict.NeedsHuman) == StepVerdict.NeedsHuman
                ? new Decision.Stopped(new StopReason(StopCode.NeedsHuman, "implementation needs a human decision"), state)
                : Advance(completed, state),

            StepKind.WriteTests => Advance(completed, Expect(completed, verdict, state, StepVerdict.Done)),

            StepKind.Critic => DecideCritic(verdict, state),

            StepKind.Judge => Expect(completed, verdict, StepVerdict.Decided, StepVerdict.Undecided) == StepVerdict.Decided
                ? Advance(completed, state)
                : StopOrReplan(new StopReason(StopCode.JudgeUndecided, "judge could not decide"), state),

            StepKind.Acceptance => Expect(completed, verdict, StepVerdict.Pass, StepVerdict.Fail) == StepVerdict.Pass
                ? Advance(completed, state)
                : FailedFix(state, "acceptance failed"),

            StepKind.SecurityReview => Expect(completed, verdict, StepVerdict.Pass, StepVerdict.Fail) == StepVerdict.Pass
                ? Advance(completed, state)
                : FailedFix(state, "security review found blocking issues"),

            StepKind.ReleaseNotes or StepKind.Publish => Advance(completed, Expect(completed, verdict, state, StepVerdict.Done)),

            _ => throw new ArgumentException($"{completed} is not a step that completes.", nameof(completed)),
        };
    }

    /// <summary>
    /// The route after a human resolved a STOP. Taking a round continues past the judge (its custom steps, then
    /// acceptance) and is possible only when the stop came from the critic or the judge, with a round that ran.
    /// Restarting goes back to Implement with fresh round and fix counters: the human decided another attempt is worth
    /// it. A task Refinement or Planning refused has no plan to implement: it starts again from Refinement, which reads
    /// the hint as the human's clarification. Cancelling ends the task and has no next step.
    /// </summary>
    public Decision ResolveStop(StopCode stop, StopResolution resolution, RouteState state)
    {
        switch (resolution)
        {
            case StopResolution.TakeRound take:
                if (stop is not (StopCode.CriticRejected or StopCode.JudgeUndecided))
                {
                    throw new ArgumentException($"A round can be taken only after the critic or the judge stopped the task, not after {stop}.", nameof(resolution));
                }

                if (take.Round < 1 || take.Round > state.CriticRound)
                {
                    throw new ArgumentOutOfRangeException(nameof(resolution), take.Round, $"Round {take.Round} did not run; the task is at round {state.CriticRound}.");
                }

                return Advance(StepRef.Judge, state with { InFix = false });

            case StopResolution.Restart when stop == StopCode.TaskBlocked:
                return new Decision.RunNext(First, state with { CriticRound = 0, FixCount = 0, InFix = false });

            case StopResolution.Restart:
                return new Decision.RunNext(StepRef.Implement, state with { CriticRound = 1, FixCount = 0, InFix = false });

            default:
                throw new ArgumentException("Cancelling ends the task; it has no route.", nameof(resolution));
        }
    }

    private Decision AfterPlanning(StepVerdict verdict, RouteState state) =>
        Expect(StepRef.Planning, verdict, StepVerdict.Done, StepVerdict.Blocked) == StepVerdict.Blocked
            ? new Decision.Stopped(new StopReason(StopCode.TaskBlocked, "planning refused the task"), state)
            : Advance(StepRef.Planning, state with { CriticRound = 1 });

    private Decision DecideCritic(StepVerdict verdict, RouteState state)
    {
        if (Expect(StepRef.Critic, verdict, StepVerdict.Accept, StepVerdict.Reject) == StepVerdict.Accept)
        {
            return Advance(StepRef.Critic, state with { InFix = false });
        }

        if (state.InFix)
        {
            return FailedFix(state, "critic rejected the fix");
        }

        if (state.CriticRound < _options.MaxRounds)
        {
            return new Decision.RunNext(StepRef.Implement, state with { CriticRound = state.CriticRound + 1 });
        }

        return JudgeFor(state)
            ? new Decision.RunNext(StepRef.Judge, state)
            : StopOrReplan(new StopReason(StopCode.CriticRejected, $"critic rejected {_options.MaxRounds} rounds"), state);
    }

    /// <summary>
    /// A STOP over rounds or fixes, or once per task, with the profile's <c>replan_before_stop</c>, a return to
    /// Planning instead (T-038): repeated rejections and failed fixes point at the plan more often than at the code,
    /// and the production loop never sees the plan. The new plan starts the rounds and fixes again from the base commit
    /// and goes through plan approval like the first one.
    /// </summary>
    private Decision StopOrReplan(StopReason reason, RouteState state) =>
        _options.ReplanBeforeStop && !state.Replanned
            ? new Decision.RunNext(StepRef.Planning, state with { CriticRound = 0, FixCount = 0, InFix = false, Replanned = true }) { Instead = reason }
            : new Decision.Stopped(reason, state);

    /// <summary>
    /// Whether the judge picks a round after the last rejection: it is on, and the change is not a low-risk one the
    /// profile lets go without it (T-041). A change not assessed yet counts as not low.
    /// </summary>
    private bool JudgeFor(RouteState state) =>
        _options.Judge && !(_options.SkipJudgeOnLowRisk && state.Risk == RiskLevel.Low);

    private Decision DecideCustom(StepRef completed, StepVerdict verdict, RouteState state)
    {
        if (!_customs.TryGetValue(completed.CustomId!, out var custom) || !custom.Enabled)
        {
            throw new ArgumentException($"{completed} is not an enabled custom step of this profile.", nameof(completed));
        }

        if (custom.After == StepKind.Judge)
        {
            RequireEscalation(completed, state);
        }

        if (Expect(completed, verdict, StepVerdict.Pass, StepVerdict.Fail) == StepVerdict.Pass)
        {
            return Advance(completed, state);
        }

        return custom.Stage == Stage.Acceptance
            ? FailedFix(state, $"custom step '{custom.Name}' failed")
            : new Decision.Stopped(new StopReason(StopCode.CustomStepFailed, $"custom step '{custom.Name}' failed"), state);
    }

    /// <summary>The judge and its custom steps run only after the critic rejected the last round, outside a fix.</summary>
    private void RequireEscalation(StepRef step, RouteState state)
    {
        if (state.InFix || state.CriticRound < _options.MaxRounds)
        {
            throw new ArgumentException(
                $"{step} runs only after the critic rejected round {_options.MaxRounds}; the task is at round {state.CriticRound}"
                + (state.InFix ? " in a fix." : "."),
                nameof(state));
        }
    }

    private Decision FailedFix(RouteState state, string reason) =>
        state.FixCount < _options.MaxFixes
            ? new Decision.RunNext(StepRef.Implement, state with { InFix = true, FixCount = state.FixCount + 1 })
            : StopOrReplan(new StopReason(StopCode.FixesExhausted, $"{reason}, {_options.MaxFixes} fixes used"), state);

    /// <summary>The next step on the forward line after <paramref name="from"/>.</summary>
    private Decision Advance(StepRef from, RouteState state)
    {
        var (segment, custom) = Position(from);
        return AdvanceFrom(segment, custom + 1, state);
    }

    /// <summary>Walks the line from a segment and the index of the next custom step in it.</summary>
    private Decision AdvanceFrom(int segment, int nextCustom, RouteState state)
    {
        for (var i = segment; i < _segments.Length; i++)
        {
            var current = _segments[i];
            var firstCustom = i == segment ? nextCustom : 0;

            if (i != segment)
            {
                // The judge is an escalation, never on the forward line; its custom steps go with it.
                if (current.Kind == StepKind.Judge)
                {
                    continue;
                }

                if (current.Kind == StepKind.PlanApproval && state.Source == TaskSource.Manual)
                {
                    return new Decision.WaitHuman(WaitingKind.PlanApproval, Resume(AdvanceFrom(i, 0, state)), state);
                }

                if (current.Active && current.Kind != StepKind.PlanApproval)
                {
                    // Reaching acceptance ends a fix's production pass, with or without the critic.
                    var next = current.Kind == StepKind.Acceptance ? state with { InFix = false } : state;
                    return new Decision.RunNext(StepRef.Builtin(current.Kind), next);
                }
            }

            if (firstCustom < current.Customs.Count)
            {
                return new Decision.RunNext(StepRef.Custom(current.Customs[firstCustom]), state);
            }
        }

        return new Decision.Done(_options.Publish, state);
    }

    private StepRef ResumeAfter(StepRef step, RouteState state) => Resume(Advance(step, state));

    private static StepRef Resume(Decision decision) => decision is Decision.RunNext next
        ? next.Step
        : throw new InvalidOperationException($"A human gate must be followed by a step, got {decision}.");

    private (int Segment, int Custom) Position(StepRef step)
    {
        if (!step.IsCustom)
        {
            return (Array.IndexOf(Line, step.Kind), -1);
        }

        var custom = _customs[step.CustomId!];
        var segment = Array.IndexOf(Line, custom.After);
        return (segment, _segments[segment].Customs.ToList().IndexOf(custom.Id));
    }

    private static bool IsActive(StepKind kind, PipelineOptions options) => kind switch
    {
        StepKind.WriteTests => options.WriteTests,
        StepKind.Critic => options.Critic,
        StepKind.Judge => options.Judge,
        StepKind.ReleaseNotes or StepKind.Publish => options.Publish,
        _ => true,
    };

    private static StepVerdict Expect(StepRef step, StepVerdict verdict, params StepVerdict[] allowed) =>
        allowed.Contains(verdict)
            ? verdict
            : throw new ArgumentException($"{step} cannot report {verdict}; expected {string.Join(" or ", allowed)}.", nameof(verdict));

    private static RouteState Expect(StepRef step, StepVerdict verdict, RouteState state, StepVerdict allowed)
    {
        Expect(step, verdict, allowed);
        return state;
    }

    private sealed record Segment(StepKind Kind, bool Active, IReadOnlyList<string> Customs);
}
