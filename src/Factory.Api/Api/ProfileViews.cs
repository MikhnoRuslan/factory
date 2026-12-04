using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Factory.AgentRunner.Steps;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;

namespace Factory.Api.Api;

// The profile as the project settings screen edits it (src/Factory.Web/src/api/types.ts, Profile). The stored form is
// the factory.yaml document (ADR-0009); ProfileViews maps between the two, the loader validates.

public sealed record StepSkillDto(string Name, string Source);

public sealed record SecondPlanDto(bool Enabled, string Model, string? Effort);

public sealed record SynthesisDto(string Model, string? Effort);

public sealed record StepSettingDto(
    string Kind, string Name, bool Fundamental, bool Enabled, string Executor, string? Model = null, string? Effort = null,
    IReadOnlyList<StepSkillDto>? Skills = null, SecondPlanDto? SecondPlan = null, SynthesisDto? Synthesis = null);

/// <summary>
/// A custom step of the settings screen. <c>Skills</c> are the profile paths of the project skills bound to it
/// (<c>skills[].path</c>, T-046); null on a save leaves its bindings as they are.
/// </summary>
public sealed record CustomStepDto(
    string Id, string Name, string Kind, string Stage, string After, bool Enabled, string? Model = null, string? Prompt = null,
    string? Run = null, string? Description = null, IReadOnlyList<string>? Skills = null);

/// <summary>A project skill a step can be bound to: its profile path (<c>skills/review</c>), name and front matter.</summary>
public sealed record SkillOptionDto(string Path, string Name, string? Description, bool AllowedTools);

public sealed record ThresholdsDto(int Mutation, int Coverage, int MaxRounds, int MaxFixes);

public sealed record GateSettingDto(string Kind, string Group, bool Enabled, bool Mandatory, string? Model = null);

/// <param name="Branch">The <c>release.branch</c> template of ticket tasks (T-047); null leaves the profile's as it is.</param>
public sealed record ReleaseDto(string Merge, IReadOnlyList<string> Reviewers, string? Branch = null);

public sealed record MemorySettingsDto(int BudgetTokens, string Lint);

public sealed record RepoChangeDto(long DetectedAt, string Diff);

/// <summary>
/// The settings screen's profile. <c>SkillOptions</c> is read-only: the skills a custom step can be bound to.
/// <c>ForbiddenPaths</c> are the policies gate's <c>forbidden_paths</c> (T-039); null on a save leaves them as they are.
/// </summary>
public sealed record ProfileDto(
    string ProjectId, int Version, IReadOnlyList<StepSettingDto> Steps, IReadOnlyList<CustomStepDto> CustomSteps, ThresholdsDto Thresholds,
    IReadOnlyList<GateSettingDto> Gates, ReleaseDto Release, int MaxParallel, MemorySettingsDto Memory, RepoChangeDto? RepoChange = null,
    IReadOnlyList<SkillOptionDto>? SkillOptions = null, IReadOnlyList<string>? ForbiddenPaths = null);

public static class ProfileViews
{
    private static readonly string[] TestGates = ["build", "unit", "integration", "property", "mutation", "coverage", "lint"];
    private static readonly string[] SecurityGates = ["sast", "sca", "secrets", "security_review", "policies"];
    private static readonly string[] ExclusiveFields = ["model", "prompt", "run"];

    /// <summary>Steps in the order of the settings screen; the ones without a switch are fundamental (ADR-0014).</summary>
    private static readonly (StepKind Kind, string Name, bool Fundamental)[] Steps =
    [
        (StepKind.Refinement, "Refinement", true),
        (StepKind.Planning, "Planning", true),
        (StepKind.PlanApproval, "Plan approval", true),
        (StepKind.Implement, "Implement", true),
        (StepKind.WriteTests, "Write tests", false),
        (StepKind.Critic, "Critic", false),
        (StepKind.Judge, "Judge", false),
        (StepKind.Acceptance, "Acceptance (tests + security)", true),
        (StepKind.ReleaseNotes, "Release notes", true),
        (StepKind.Publish, "Publish PR", false),
    ];

    public static ProfileDto ToDto(
        long projectId, int version, FactoryProfile profile, ProfileRepoChange? change, IReadOnlyList<SkillOptionDto>? skillOptions = null)
    {
        var steps = profile.Steps;
        var tests = profile.Acceptance.Tests;
        var security = profile.Acceptance.Security;
        return new ProfileDto(
            TaskViews.Id(projectId),
            version,
            [.. Steps.Select(s => Step(profile, s.Kind, s.Name, s.Fundamental))],
            [.. profile.CustomSteps.Select(c => new CustomStepDto(
                c.Name, c.Name, Snake(c.Kind), Snake(c.Stage ?? Stages.Of(BuiltinStep.Parse(c.After))), c.After, c.Enabled,
                c.Model, c.Prompt, c.Run, c.Description,
                [.. profile.Skills.Where(s => s.Steps.Contains(c.Name)).Select(s => s.Path.Trim('/')).Distinct()]))],
            new ThresholdsDto(tests.Mutation.MinScore, tests.Coverage.MinNewLines, steps.Critic.MaxRounds, profile.Acceptance.MaxFixes),
            [
                new("build", "tests", tests.Build.Enabled, true),
                new("unit", "tests", tests.Unit.Enabled, false),
                new("integration", "tests", tests.Integration.Enabled, false),
                new("property", "tests", tests.Property.Enabled, false),
                new("mutation", "tests", tests.Mutation.Enabled, false),
                new("coverage", "tests", tests.Coverage.Enabled, false),
                new("lint", "tests", tests.Lint.Enabled, false),
                new("sast", "security", security.Sast.Enabled, true),
                new("sca", "security", security.Sca.Enabled, true),
                new("secrets", "security", security.Secrets.Enabled, true),
                new("security_review", "security", security.SecurityReview.Enabled, true, security.SecurityReview.Model),
                new("policies", "security", security.Policies.Enabled, true),
            ],
            new ReleaseDto(Snake(profile.Release.Merge), profile.Release.Reviewers, profile.Release.Branch),
            profile.Tasks.MaxParallel,
            new MemorySettingsDto(profile.Memory.BudgetTokens, Snake(profile.Memory.Lint)),
            change is { CanImport: true } ? new RepoChangeDto(change.DetectedAt.ToUnixTimeMilliseconds(), change.Diff ?? "") : null,
            skillOptions,
            security.Policies.ForbiddenPaths);
    }

    /// <summary>
    /// The skills a custom step can be bound to (T-046): with files from the factory, the skill folders of the stored
    /// version; and every skill the profile already lists (<c>skills[].path</c>), which is all the factory knows of a
    /// repository's skills without reading it.
    /// </summary>
    public static IReadOnlyList<SkillOptionDto> SkillOptions(FactoryProfile profile, ProjectFileTree? stored)
    {
        var options = new List<SkillOptionDto>();
        foreach (var folder in stored?.SkillFolders ?? [])
        {
            var front = ProjectFiles.FrontMatter(stored!.Text($"{folder}/{ProjectFiles.SkillFile}") ?? "");
            options.Add(new SkillOptionDto(
                ProjectFiles.ProfilePath(folder).Trim('/'), ProjectFiles.SkillName(folder), front?.GetValueOrDefault("description"),
                front?.ContainsKey("allowed-tools") == true));
        }

        foreach (var path in profile.Skills.Select(s => s.Path.Trim('/')).Distinct())
        {
            if (options.All(o => o.Path != path))
            {
                options.Add(new SkillOptionDto(path, ProjectFiles.SkillName(path), null, false));
            }
        }

        return [.. options.OrderBy(o => o.Name, StringComparer.Ordinal).ThenBy(o => o.Path, StringComparer.Ordinal)];
    }

    private static StepSettingDto Step(FactoryProfile profile, StepKind kind, string name, bool fundamental)
    {
        var steps = profile.Steps;
        StepSettings? agent = kind switch
        {
            StepKind.Refinement => steps.Refinement,
            StepKind.Planning => steps.Planning,
            StepKind.Implement => steps.Implement,
            StepKind.WriteTests => steps.WriteTests,
            StepKind.Critic => steps.Critic,
            StepKind.Judge => steps.Judge,
            StepKind.ReleaseNotes => steps.ReleaseNotes,
            _ => null,
        };
        var key = BuiltinStep.Name(kind);
        if (agent is null)
        {
            var enabled = kind switch
            {
                StepKind.PlanApproval => steps.PlanApproval.Enabled,
                StepKind.Acceptance => steps.Acceptance.Enabled,
                _ => steps.Publish.Enabled,
            };
            return new StepSettingDto(key, name, fundamental, enabled, kind == StepKind.PlanApproval ? "human" : "tool");
        }

        // The skills a step loads (ADR-0014): the factory's own, then the project's bound to it.
        var skills = BuiltinSkills.For(StepRef.Builtin(kind)).Select(s => new StepSkillDto(s.Name, "factory"))
            .Concat(kind == StepKind.Planning && steps.Planning.HasSecondPlan ? BuiltinSkills.Synthesis.Select(s => new StepSkillDto(s.Name, "factory")) : [])
            .Concat(profile.Skills.Where(s => s.Steps.Contains(key)).Select(s => new StepSkillDto(s.Path.TrimEnd('/').Split('/')[^1], "project")))
            .DistinctBy(s => (s.Name, s.Source))
            .ToList();
        var planning = kind == StepKind.Planning ? steps.Planning : null;
        return new StepSettingDto(
            key, name, fundamental, agent.Enabled, DbValues(StepCatalog.ForModel(agent.Model)), agent.Model, Snake(agent.Effort), skills,
            planning?.SecondPlan is { Model: { } second } plan ? new SecondPlanDto(plan.Enabled, second, Snake(plan.Effort)) : null,
            planning is not null ? new SynthesisDto(planning.Synthesis?.Model ?? planning.Model ?? "", Snake(planning.Synthesis?.Effort)) : null);
    }

    /// <summary>
    /// Applies the settings screen's profile to the stored document, field by field: what the screen does not show
    /// (environment, hooks, skills, intake, timeouts) stays as it was.
    /// </summary>
    public static JsonObject Apply(JsonObject current, ProfileDto edited)
    {
        var document = (JsonObject)current.DeepClone();
        var steps = Child(document, "steps");
        foreach (var step in edited.Steps)
        {
            if (!BuiltinStep.TryParse(step.Kind, out var kind))
            {
                continue;
            }

            var node = Child(steps, step.Kind);
            if (kind is StepKind.WriteTests or StepKind.Critic or StepKind.Judge or StepKind.Publish || !step.Enabled)
            {
                // A fundamental step turned off is kept so the loader reports it (fundamental_step), not ignored.
                node["enabled"] = step.Enabled;
            }

            if (step.Model is not null && kind is not (StepKind.PlanApproval or StepKind.Acceptance or StepKind.Publish))
            {
                node["model"] = step.Model;
                Set(node, "effort", step.Effort);
            }

            if (kind == StepKind.Planning)
            {
                if (step.SecondPlan is { } second)
                {
                    var plan = Child(node, "second_plan");
                    plan["enabled"] = second.Enabled;
                    plan["model"] = second.Model;
                    Set(plan, "effort", second.Effort);
                }

                if (step.Synthesis is { } synthesis)
                {
                    var merge = Child(node, "synthesis");
                    merge["model"] = synthesis.Model;
                    Set(merge, "effort", synthesis.Effort);
                }
            }
        }

        Child(steps, "critic")["max_rounds"] = edited.Thresholds.MaxRounds;
        var acceptance = Child(document, "acceptance");
        acceptance["max_fixes"] = edited.Thresholds.MaxFixes;
        foreach (var gate in edited.Gates)
        {
            var group = TestGates.Contains(gate.Kind) ? "tests" : SecurityGates.Contains(gate.Kind) ? "security" : null;
            if (group is null)
            {
                continue;
            }

            var node = Child(Child(acceptance, group), gate.Kind);
            node["enabled"] = gate.Enabled;
            if (gate.Kind == "security_review" && gate.Model is not null)
            {
                node["model"] = gate.Model;
            }
        }

        if (edited.ForbiddenPaths is { } forbidden)
        {
            // Trimmed as the gate reads them; a blank one stays so the loader reports it at its index.
            Child(Child(acceptance, "security"), "policies")["forbidden_paths"] =
                new JsonArray([.. forbidden.Select(p => (JsonNode)(p ?? "").Trim())]);
        }

        Child(Child(acceptance, "tests"), "mutation")["min_score"] = edited.Thresholds.Mutation;
        Child(Child(acceptance, "tests"), "coverage")["min_new_lines"] = edited.Thresholds.Coverage;
        var release = Child(document, "release");
        release["merge"] = edited.Release.Merge;
        release["reviewers"] = new JsonArray([.. edited.Release.Reviewers.Select(r => (JsonNode)r)]);
        if (edited.Release.Branch is { } branch)
        {
            release["branch"] = branch.Trim();
        }
        Child(document, "tasks")["max_parallel"] = edited.MaxParallel;
        var memory = Child(document, "memory");
        memory["budget_tokens"] = edited.Memory.BudgetTokens;
        memory["lint"] = edited.Memory.Lint;

        // Custom steps keep what the screen does not edit (effort, timeout) by their previous name.
        var previous = (document["custom_steps"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => c["name"] is JsonValue)
            .GroupBy(c => (string)c["name"]!)
            .ToDictionary(g => g.Key, g => g.First());
        document["custom_steps"] = new JsonArray([.. edited.CustomSteps.Select(c =>
        {
            var node = previous.TryGetValue(c.Id, out var before) ? (JsonObject)before.DeepClone() : [];
            node["name"] = c.Name;
            node["stage"] = c.Stage;
            node["after"] = c.After;
            node["kind"] = c.Kind;
            node["enabled"] = c.Enabled;
            Set(node, "description", c.Description);
            foreach (var field in ExclusiveFields)
            {
                node.Remove(field);
            }

            if (c.Kind == "agent")
            {
                Set(node, "model", c.Model);
                Set(node, "prompt", c.Prompt);
            }
            else
            {
                Set(node, "run", c.Run);
                node.Remove("effort");
            }

            return (JsonNode)node;
        })]);
        Rename(document, previous.Keys, edited.CustomSteps);
        foreach (var step in edited.CustomSteps)
        {
            // A step that became a command runs no agent, so it drops its skills; an agent step sent without skills
            // keeps its bindings.
            var wasAgent = previous.TryGetValue(step.Id, out var before) && (string?)before["kind"] is "agent" or null;
            if (step.Kind != "agent")
            {
                if (wasAgent)
                {
                    BindStep(document, step.Name, []);
                }
            }
            else if (step.Skills is { } skills)
            {
                BindStep(document, step.Name, skills);
            }
        }

        return document;
    }

    /// <summary>
    /// Binds a step to exactly <paramref name="paths"/> in <c>skills[].steps</c> (T-046): the bindings of other steps
    /// stay, a skill not listed yet gets an entry, and one this left without steps goes away.
    /// </summary>
    private static void BindStep(JsonObject document, string step, IReadOnlyList<string> paths)
    {
        var wanted = paths.Select(SkillPath).Where(p => p.Length > 0).ToHashSet(StringComparer.Ordinal);
        var bindings = new JsonArray();
        foreach (var binding in (document["skills"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var copy = (JsonObject)binding.DeepClone();
            var path = SkillPath((string?)copy["path"] ?? "");
            var steps = (copy["steps"] as JsonArray ?? []).OfType<JsonValue>().Select(s => s.GetValue<string>()).ToList();
            var had = steps.RemoveAll(s => s == step) > 0;
            if (wanted.Remove(path))
            {
                steps.Add(step);
            }

            if (had && steps.Count == 0)
            {
                continue;
            }

            copy["steps"] = new JsonArray([.. steps.Distinct(StringComparer.Ordinal).Select(s => (JsonNode)s)]);
            bindings.Add(copy);
        }

        foreach (var path in wanted.Order(StringComparer.Ordinal))
        {
            bindings.Add(new JsonObject { ["path"] = path, ["steps"] = new JsonArray(step) });
        }

        if (bindings.Count > 0 || document["skills"] is not null)
        {
            document["skills"] = bindings;
        }
    }

    /// <summary>A skill's profile path as the profile keeps it: relative to <c>.factory/</c>, no slashes at the ends.</summary>
    private static string SkillPath(string path) => ProjectFiles.ProfilePath(path.Replace('\\', '/').Trim('/')).Trim('/');

    /// <summary>
    /// Hooks and skill bindings name custom steps: a renamed step keeps them, a removed one takes them along. The
    /// screen cannot edit those references, so leaving them dangling would make the profile unsavable.
    /// </summary>
    private static void Rename(JsonObject document, IEnumerable<string> before, IReadOnlyList<CustomStepDto> after)
    {
        var renamed = after.Where(c => c.Id != c.Name).ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        var removed = before.Where(name => after.All(c => c.Id != name)).ToHashSet(StringComparer.Ordinal);
        string? Map(string step) => removed.Contains(step) ? null : renamed.GetValueOrDefault(step, step);

        if (document["hooks"] is JsonArray hooks)
        {
            document["hooks"] = new JsonArray([.. hooks.OfType<JsonObject>()
                .Where(h => h["step"] is not JsonValue step || Map(step.GetValue<string>()) is not null)
                .Select(h =>
                {
                    var copy = (JsonObject)h.DeepClone();
                    if (copy["step"] is JsonValue step)
                    {
                        copy["step"] = Map(step.GetValue<string>());
                    }

                    return (JsonNode)copy;
                })]);
        }

        if (document["skills"] is JsonArray skills)
        {
            // A binding whose only steps were removed goes away with them: the schema wants at least one step.
            document["skills"] = new JsonArray([.. skills.OfType<JsonObject>()
                .Select(binding =>
                {
                    var copy = (JsonObject)binding.DeepClone();
                    if (copy["steps"] is not JsonArray steps)
                    {
                        return copy;
                    }

                    var mapped = steps.OfType<JsonValue>().Select(s => Map(s.GetValue<string>())).OfType<string>().ToList();
                    if (mapped.Count == 0 && steps.Count > 0)
                    {
                        return null;
                    }

                    copy["steps"] = new JsonArray([.. mapped.Select(s => (JsonNode)s)]);
                    return copy;
                })
                .OfType<JsonObject>()]);
        }
    }

    /// <summary>A loader error with the settings screen's path (<c>steps[3].enabled</c>, <c>thresholds.maxRounds</c>).</summary>
    public static ValidationErrorDto ToDto(ProfileError error)
    {
        const string forbidden = "acceptance.security.policies.forbidden_paths";
        if (error.Path.StartsWith(forbidden, StringComparison.Ordinal))
        {
            // The schema reports an empty line as `empty`; the screen words it as the rule does a blank one.
            var code = error.Code == ProfileErrorCodes.Empty ? ProfileErrorCodes.ForbiddenPathEmpty : error.Code;
            return new ValidationErrorDto("forbiddenPaths" + error.Path[forbidden.Length..], code, error.Params);
        }

        var path = error.Path switch
        {
            "steps.critic.max_rounds" => "thresholds.maxRounds",
            "acceptance.max_fixes" => "thresholds.maxFixes",
            "acceptance.tests.mutation.min_score" => "thresholds.mutation",
            "acceptance.tests.coverage.min_new_lines" => "thresholds.coverage",
            "tasks.max_parallel" => "maxParallel",
            "memory.budget_tokens" => "memory.budgetTokens",
            var p when p.StartsWith("release.reviewers", StringComparison.Ordinal) => "release.reviewers",
            var p when p.Split('.') is ["acceptance", "tests" or "security", var gate, var field]
                && Array.IndexOf([.. TestGates, .. SecurityGates], gate) is var at and >= 0
                => string.Create(CultureInfo.InvariantCulture, $"gates[{at}].{CamelPath(field)}"),
            var p when p.StartsWith("custom_steps[", StringComparison.Ordinal) => CamelPath("customSteps" + p["custom_steps".Length..]),
            var p when p.StartsWith("steps.", StringComparison.Ordinal) && p.Split('.') is [_, var step, var field]
                && Array.FindIndex(Steps, s => BuiltinStep.Name(s.Kind) == step) is var index and >= 0
                => string.Create(CultureInfo.InvariantCulture, $"steps[{index}].{CamelPath(field)}"),
            var p => p,
        };
        return new ValidationErrorDto(path, error.Code, error.Params);
    }

    private static string CamelPath(string path) => string.Join('.', path.Split('.').Select(part => JsonNamingPolicy.CamelCase.ConvertName(
        string.Concat(part.Split('_').Select((w, i) => i == 0 || w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..])))));

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child)
        {
            return child;
        }

        var created = new JsonObject();
        parent[name] = created;
        return created;
    }

    private static void Set(JsonObject node, string name, string? value)
    {
        if (value is null)
        {
            node.Remove(name);
        }
        else
        {
            node[name] = value;
        }
    }

    private static readonly JsonSerializerOptions EnumJson = new() { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

    private static string Snake<T>(T value) where T : struct, Enum => JsonSerializer.Serialize(value, EnumJson).Trim('"');

    private static string? Snake<T>(T? value) where T : struct, Enum => value is { } v ? Snake(v) : null;

    private static string DbValues(Executor executor) => Data.DbValues.Executor.ToDb(executor);
}
