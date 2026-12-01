using System.Reflection;
using Factory.Domain.Pipeline;

namespace Factory.AgentRunner.Steps;

/// <summary>
/// The factory's own skills per step (ADR-0014): the method of a step, kept apart from its prompt and versioned with
/// the factory. Each is a folder <c>Steps/Skills/&lt;name&gt;/SKILL.md</c> in the native skill format, embedded in this
/// assembly. A step gets them in its run folder for now; loading them natively into the CLI is T-033.
/// </summary>
public static class BuiltinSkills
{
    private const string Prefix = "Factory.AgentRunner.Skills/";

    private static readonly Dictionary<StepKind, string[]> ByStep = new()
    {
        [StepKind.ReleaseNotes] = ["commit-and-pr"],
    };

    private static readonly Lazy<Dictionary<string, string>> All = new(Load);

    /// <summary>The skills of a step, by name, with their SKILL.md text. Custom steps have none of the factory's.</summary>
    public static IReadOnlyList<(string Name, string Content)> For(StepRef step) =>
        step.IsCustom || !ByStep.TryGetValue(step.Kind, out var names)
            ? []
            : [.. names.Select(n => (n, All.Value.TryGetValue(n, out var content) ? content : throw new InvalidOperationException($"Built-in skill '{n}' is not embedded.")))];

    public static IReadOnlyCollection<string> Names => All.Value.Keys;

    private static Dictionary<string, string> Load()
    {
        var assembly = typeof(BuiltinSkills).Assembly;
        var skills = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            // The folder separator in the resource name is the build machine's.
            var name = resource[Prefix.Length..].Replace('\\', '/').Split('/')[0];
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            skills[name] = reader.ReadToEnd();
        }

        return skills;
    }
}
