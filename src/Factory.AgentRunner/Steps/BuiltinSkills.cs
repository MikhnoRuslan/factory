using Factory.AgentRunner.Agents;
using Factory.Domain.Pipeline;

namespace Factory.AgentRunner.Steps;

/// <summary>
/// The factory's own skills per step (ADR-0014): the method of a step, kept apart from its thin prompt and versioned
/// with the factory. Each is a folder <c>Steps/Skills/&lt;name&gt;/</c> with <c>SKILL.md</c> in the native skill format,
/// embedded in this assembly and loaded natively into the step's CLI session (<see cref="StepSkills"/>).
/// </summary>
public static class BuiltinSkills
{
    private const string Prefix = "Factory.AgentRunner.Skills/";

    /// <summary>The skills of each built-in step. One skill can serve several steps.</summary>
    public static readonly IReadOnlyDictionary<StepKind, string[]> ByStep = new Dictionary<StepKind, string[]>
    {
        [StepKind.Refinement] = ["task-questions"],
        [StepKind.Planning] = ["implementation-plan"],
        [StepKind.Implement] = ["existing-codebase"],
        [StepKind.WriteTests] = ["tests-like-existing"],
        [StepKind.Critic] = ["code-review"],
        [StepKind.Judge] = ["code-review", "compare-rounds"],
        [StepKind.SecurityReview] = ["security-review"],
        [StepKind.ReleaseNotes] = ["commit-and-pr"],
    };

    /// <summary>The synthesis of a Planning step with two plans (T-034): what a plan is, and how to merge two.</summary>
    public static IReadOnlyList<SkillPackage> Synthesis => [Get("implementation-plan"), Get("plan-synthesis")];

    /// <summary>Added to Implement when it fixes a change that failed acceptance.</summary>
    public const string AcceptanceFix = "acceptance-fix";

    private static readonly Lazy<Dictionary<string, SkillPackage>> All = new(Load);

    /// <summary>
    /// The skills of a step, in order. Custom steps have none of the factory's; Implement gets
    /// <see cref="AcceptanceFix"/> on top when <paramref name="fix"/> is set.
    /// </summary>
    public static IReadOnlyList<SkillPackage> For(StepRef step, bool fix = false)
    {
        if (step.IsCustom || !ByStep.TryGetValue(step.Kind, out var names))
        {
            return [];
        }

        var withFix = fix && step.Kind == StepKind.Implement ? [.. names, AcceptanceFix] : names;
        return [.. withFix.Select(Get)];
    }

    private static SkillPackage Get(string name) =>
        All.Value.TryGetValue(name, out var skill) ? skill : throw new InvalidOperationException($"Built-in skill '{name}' is not embedded.");

    public static IReadOnlyCollection<string> Names => All.Value.Keys;

    private static Dictionary<string, SkillPackage> Load()
    {
        var assembly = typeof(BuiltinSkills).Assembly;
        var files = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            // The folder separator in the resource name is the build machine's.
            var path = resource[Prefix.Length..].Replace('\\', '/');
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var skill = files.TryGetValue(path[..slash], out var existing) ? existing : files[path[..slash]] = new(StringComparer.Ordinal);
            skill[path[(slash + 1)..]] = reader.ReadToEnd();
        }

        return files.ToDictionary(f => f.Key, f => new SkillPackage(f.Key, f.Value), StringComparer.Ordinal);
    }
}
