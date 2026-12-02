using Factory.Domain.Evals;

namespace Factory.Verification.Evals;

/// <summary>A dataset or a case that cannot be run: missing folders, a malformed <c>case.yaml</c>.</summary>
public sealed class EvalDatasetException(string message) : Exception(message);

/// <summary>A case of the dataset with the folders the harness reads around it.</summary>
public sealed record EvalCaseFolder(EvalCase Case, string Folder, string ProjectFolder)
{
    /// <summary>Tests laid over the released branch; null when the case has none.</summary>
    public string? Hidden => NonEmpty(Path.Combine(Folder, "hidden"));

    /// <summary>Broken versions of the code the task's tests must catch.</summary>
    public IReadOnlyList<string> Mutants =>
        Directory.Exists(Path.Combine(Folder, "mutants"))
            ? [.. Directory.GetDirectories(Path.Combine(Folder, "mutants")).Where(m => NonEmpty(m) is not null).Order(StringComparer.Ordinal)]
            : [];

    private static string? NonEmpty(string path) =>
        Directory.Exists(path) && Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any() ? path : null;
}

/// <summary>The cases of one dataset version: <c>&lt;root&gt;/&lt;version&gt;/cases/*/case.yaml</c> (ADR-0016, T-026).</summary>
public static class EvalDataset
{
    public static IReadOnlyList<EvalCaseFolder> Load(string? root, string version)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new EvalDatasetException("No eval dataset is configured (Factory:Evals:Root).");
        }

        var cases = Path.Combine(root, version, "cases");
        if (!Directory.Exists(cases))
        {
            throw new EvalDatasetException($"The eval dataset {version} is not in {root}.");
        }

        var result = new List<EvalCaseFolder>();
        foreach (var folder in Directory.GetDirectories(cases).Order(StringComparer.Ordinal))
        {
            var file = Path.Combine(folder, EvalCaseFormat.FileName);
            if (!File.Exists(file))
            {
                continue;
            }

            var (parsed, errors) = EvalCaseFormat.Parse(File.ReadAllText(file));
            if (parsed is null)
            {
                throw new EvalDatasetException($"{Path.GetFileName(folder)}: {string.Join("; ", errors)}");
            }

            var project = Path.Combine(root, version, "projects", parsed.Project);
            if (!Directory.Exists(project))
            {
                throw new EvalDatasetException($"{parsed.Id}: the project {parsed.Project} is not in the dataset.");
            }

            result.Add(new EvalCaseFolder(parsed, folder, project));
        }

        return result.Count > 0 ? result : throw new EvalDatasetException($"The eval dataset {version} has no cases.");
    }
}
