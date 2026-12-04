using System.Text.RegularExpressions;
using Factory.Domain.Pipeline;

namespace Factory.Domain.Profiles;

/// <summary>
/// Rules the schema cannot express: ranges, fundamental steps, mandatory gates, custom step anchors, references
/// between steps, hooks and skills. Matches the settings screen's checks; a rule that has no effect right now (the
/// threshold of a disabled gate, reviewers without Publish PR) is not checked (ADR-0009).
/// </summary>
public static partial class ProfileRules
{
    private static readonly StepKind[] Fundamental =
        [StepKind.Refinement, StepKind.Planning, StepKind.PlanApproval, StepKind.Implement, StepKind.Acceptance];

    public static IReadOnlyList<ProfileError> Validate(FactoryProfile profile)
    {
        var errors = new List<ProfileError>();
        CheckRanges(profile, errors);
        CheckTimeouts(profile, errors);
        CheckSwitches(profile, errors);
        CheckReviewers(profile, errors);
        CheckBranch(profile, errors);
        CheckLabels(profile, errors);
        var customNames = CheckCustomSteps(profile, errors);
        CheckHooks(profile, customNames, errors);
        CheckSkills(profile, customNames, errors);
        return errors;
    }

    private static void CheckRanges(FactoryProfile p, List<ProfileError> errors)
    {
        void Range(string path, int value, int min, int max)
        {
            if (value < min || value > max)
            {
                errors.Add(new ProfileError(path, ProfileErrorCodes.Range, new Dictionary<string, object> { ["min"] = min, ["max"] = max }));
            }
        }

        Range("tasks.max_parallel", p.Tasks.MaxParallel, 1, 5);
        if (p.Steps.Critic.Enabled)
        {
            Range("steps.critic.max_rounds", p.Steps.Critic.MaxRounds, 1, 5);
        }

        Range("acceptance.max_fixes", p.Acceptance.MaxFixes, 0, 5);
        if (p.Acceptance.Tests.Mutation.Enabled)
        {
            Range("acceptance.tests.mutation.min_score", p.Acceptance.Tests.Mutation.MinScore, 0, 100);
        }

        if (p.Acceptance.Tests.Coverage.Enabled)
        {
            Range("acceptance.tests.coverage.min_new_lines", p.Acceptance.Tests.Coverage.MinNewLines, 0, 100);
        }

        var size = p.Acceptance.ChangeSize;
        Range("acceptance.change_size.lite_lines", size.LiteLines, 1, 10000);
        Range("acceptance.change_size.trivial_lines", size.TrivialLines, 0, Math.Clamp(size.LiteLines, 0, 1000));
        Range("acceptance.change_size.lite_files", size.LiteFiles, 1, 1000);
        Range("memory.budget_tokens", p.Memory.BudgetTokens, 500, 16000);
    }

    private static void CheckTimeouts(FactoryProfile p, List<ProfileError> errors)
    {
        var steps = p.Steps;
        (string Path, string? Value)[] timeouts =
        [
            ("steps.refinement.timeout", steps.Refinement.Timeout),
            ("steps.planning.timeout", steps.Planning.Timeout),
            ("steps.implement.timeout", steps.Implement.Timeout),
            ("steps.write_tests.timeout", steps.WriteTests.Timeout),
            ("steps.critic.timeout", steps.Critic.Timeout),
            ("steps.judge.timeout", steps.Judge.Timeout),
            .. p.CustomSteps.Select((c, i) => ($"custom_steps[{i}].timeout", c.Timeout)),
        ];
        foreach (var (path, value) in timeouts)
        {
            if (value is not null && !Durations.TryParse(value, out _))
            {
                errors.Add(new ProfileError(path, ProfileErrorCodes.Format, new Dictionary<string, object> { ["max"] = "24h" }));
            }
        }
    }

    private static void CheckSwitches(FactoryProfile p, List<ProfileError> errors)
    {
        var steps = p.Steps;
        foreach (var kind in Fundamental)
        {
            var enabled = kind switch
            {
                StepKind.Refinement => steps.Refinement.Enabled,
                StepKind.Planning => steps.Planning.Enabled,
                StepKind.PlanApproval => steps.PlanApproval.Enabled,
                StepKind.Implement => steps.Implement.Enabled,
                _ => steps.Acceptance.Enabled,
            };
            if (!enabled)
            {
                var name = BuiltinStep.Name(kind);
                errors.Add(new ProfileError($"steps.{name}.enabled", ProfileErrorCodes.FundamentalStep, new Dictionary<string, object> { ["step"] = name }));
            }
        }

        var security = p.Acceptance.Security;
        (string Gate, bool Enabled)[] gates =
        [
            ("sast", security.Sast.Enabled),
            ("sca", security.Sca.Enabled),
            ("secrets", security.Secrets.Enabled),
            ("security_review", security.SecurityReview.Enabled),
            ("policies", security.Policies.Enabled),
        ];
        foreach (var (gate, enabled) in gates.Where(g => !g.Enabled))
        {
            errors.Add(new ProfileError($"acceptance.security.{gate}.enabled", ProfileErrorCodes.GateMandatory, new Dictionary<string, object> { ["gate"] = gate }));
        }

        // The second reviewer of a high-risk change is independent only on another model (T-041).
        var critic = steps.Critic;
        if (critic.Enabled && critic.SecondReviewer is { Enabled: true, Model: { } second } && string.Equals(second, critic.Model, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(new ProfileError("steps.critic.second_reviewer.model", ProfileErrorCodes.SameModel, new Dictionary<string, object> { ["model"] = second }));
        }
    }

    private static void CheckReviewers(FactoryProfile p, List<ProfileError> errors)
    {
        if (!p.Steps.Publish.Enabled)
        {
            return;
        }

        for (var i = 0; i < p.Release.Reviewers.Count; i++)
        {
            var login = p.Release.Reviewers[i];
            if (!LoginPattern().IsMatch(login))
            {
                errors.Add(new ProfileError($"release.reviewers[{i}]", ProfileErrorCodes.ReviewerLogin, new Dictionary<string, object> { ["login"] = login }));
            }
        }
    }

    private static void CheckBranch(FactoryProfile p, List<ProfileError> errors)
    {
        if (TaskBranches.TemplateError(p.Release.Branch) is { } code)
        {
            errors.Add(new ProfileError("release.branch", code, new Dictionary<string, object> { ["template"] = p.Release.Branch }));
        }
    }

    /// <summary>The issue labels: each one label in both trackers, and no two the same (the state would be ambiguous).</summary>
    private static void CheckLabels(FactoryProfile p, List<ProfileError> errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, name) in IssueLabelNames.Of(p.Tasks.Labels).All)
        {
            if (!IssueLabelNames.IsValid(name))
            {
                errors.Add(new ProfileError(path, ProfileErrorCodes.LabelInvalid, new Dictionary<string, object> { ["label"] = name }));
            }
            else if (!seen.Add(name))
            {
                errors.Add(new ProfileError(path, ProfileErrorCodes.LabelDuplicate, new Dictionary<string, object> { ["label"] = name }));
            }
        }
    }

    private static HashSet<string> CheckCustomSteps(FactoryProfile p, List<ProfileError> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < p.CustomSteps.Count; i++)
        {
            var step = p.CustomSteps[i];
            var at = $"custom_steps[{i}]";
            if (string.IsNullOrWhiteSpace(step.Name))
            {
                errors.Add(new ProfileError($"{at}.name", ProfileErrorCodes.NameRequired));
            }
            else if (!NamePattern().IsMatch(step.Name))
            {
                errors.Add(new ProfileError($"{at}.name", ProfileErrorCodes.NameFormat));
            }
            else if (!names.Add(step.Name) || BuiltinStep.TryParse(step.Name.Replace('-', '_'), out _))
            {
                // A built-in step's name would make hooks and skills ambiguous.
                errors.Add(new ProfileError($"{at}.name", ProfileErrorCodes.NameUnique));
            }

            if (!BuiltinStep.TryParse(step.After, out var after))
            {
                errors.Add(new ProfileError($"{at}.after", ProfileErrorCodes.UnknownStep, new Dictionary<string, object> { ["step"] = step.After }));
            }
            else if (step.Stage is { } stage && Stages.Of(after) != stage)
            {
                errors.Add(new ProfileError($"{at}.after", ProfileErrorCodes.AfterOutsideStage, new Dictionary<string, object> { ["step"] = step.After }));
            }

            if (step.Kind == CustomStepKind.Agent && string.IsNullOrWhiteSpace(step.Prompt))
            {
                errors.Add(new ProfileError($"{at}.prompt", ProfileErrorCodes.PromptRequired));
            }

            if (step.Kind == CustomStepKind.Command && string.IsNullOrWhiteSpace(step.Run))
            {
                errors.Add(new ProfileError($"{at}.run", ProfileErrorCodes.CommandRequired));
            }
        }

        return names;
    }

    private static void CheckHooks(FactoryProfile p, HashSet<string> customNames, List<ProfileError> errors)
    {
        for (var i = 0; i < p.Hooks.Count; i++)
        {
            CheckStepReference(p.Hooks[i].Step, $"hooks[{i}].step", customNames, errors);
        }
    }

    private static void CheckSkills(FactoryProfile p, HashSet<string> customNames, List<ProfileError> errors)
    {
        for (var i = 0; i < p.Skills.Count; i++)
        {
            var steps = p.Skills[i].Steps;
            for (var j = 0; j < steps.Count; j++)
            {
                CheckStepReference(steps[j], $"skills[{i}].steps[{j}]", customNames, errors);
            }
        }
    }

    /// <summary>A hook or skill attaches to a step a worker runs: any built-in step but Plan approval, or a custom step.</summary>
    private static void CheckStepReference(string step, string path, HashSet<string> customNames, List<ProfileError> errors)
    {
        if (BuiltinStep.TryParse(step, out var kind))
        {
            if (kind == StepKind.PlanApproval)
            {
                errors.Add(new ProfileError(path, ProfileErrorCodes.HumanGate, new Dictionary<string, object> { ["step"] = step }));
            }
        }
        else if (!customNames.Contains(step))
        {
            errors.Add(new ProfileError(path, ProfileErrorCodes.UnknownStep, new Dictionary<string, object> { ["step"] = step }));
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$")]
    private static partial Regex LoginPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex NamePattern();
}
