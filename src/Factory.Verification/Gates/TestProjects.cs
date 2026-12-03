using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Verification.Gates;

/// <summary>A .NET test project of the repository: its path, root namespace, and whether it tests against real services.</summary>
public sealed record TestProject(string Path, string Namespace, bool Integration);

/// <summary>
/// Tells the unit test projects of a .NET repository from its integration ones, so the unit gate does not run tests
/// that need containers and the integration gate gets them instead. A test project is named <c>*Tests</c>,
/// <c>*Test</c> or <c>*Specs</c>, or references the test SDK; it is an integration one when its name says so
/// (integration, e2e, end-to-end, functional, acceptance) or it references Testcontainers.
/// </summary>
public static partial class TestProjects
{
    private const int MaxProjects = 500;
    private const int MaxDepth = 8;

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git", ".factory-run", ".vs", ".idea"];

    public static IReadOnlyList<TestProject> Find(string repository)
    {
        var projects = new List<TestProject>();
        foreach (var file in ProjectFiles(repository, 0).Take(MaxProjects))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue;
            }

            var name = System.IO.Path.GetFileNameWithoutExtension(file);
            if (!TestName().IsMatch(name) && !text.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("<IsTestProject>true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var integration = IntegrationName().IsMatch(name) || text.Contains("Include=\"Testcontainers", StringComparison.OrdinalIgnoreCase);
            var path = System.IO.Path.GetRelativePath(repository, file).Replace('\\', '/');
            projects.Add(new TestProject(path, RootNamespace(name, text), integration));
        }

        return [.. projects.OrderBy(p => p.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// <c>dotnet test --filter</c> expressions for the unit tests (not in an integration project's namespace) and the
    /// integration tests (in one); null when the repository has no integration test project.
    /// </summary>
    public static (string Unit, string Integration)? Filters(IReadOnlyList<TestProject> projects)
    {
        var namespaces = projects.Where(p => p.Integration).Select(p => p.Namespace + ".").Distinct(StringComparer.Ordinal).ToList();
        return namespaces.Count == 0
            ? null
            : (string.Join('&', namespaces.Select(n => "FullyQualifiedName!~" + n)), string.Join('|', namespaces.Select(n => "FullyQualifiedName~" + n)));
    }

    /// <summary>The project's <c>RootNamespace</c>, or its name the way MSBuild makes one from it.</summary>
    public static string RootNamespace(string projectName, string projectText)
    {
        if (RootNamespaceElement().Match(projectText) is { Success: true } match && match.Groups[1].Value.Trim() is { Length: > 0 } declared)
        {
            return declared;
        }

        var parts = projectName.Split('.').Select(part =>
        {
            var builder = new StringBuilder(part.Length + 1);
            foreach (var c in part)
            {
                builder.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            }

            return builder.Length > 0 && char.IsDigit(builder[0]) ? "_" + builder : builder.ToString();
        });
        return string.Join('.', parts);
    }

    private static IEnumerable<string> ProjectFiles(string folder, int depth)
    {
        IEnumerable<string> files;
        IEnumerable<string> folders;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.csproj").ToList();
            folders = depth < MaxDepth ? Directory.EnumerateDirectories(folder).ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var file in files)
        {
            yield return file;
        }

        foreach (var child in folders.Where(f => !SkippedFolders.Contains(System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)))
        {
            foreach (var file in ProjectFiles(child, depth + 1))
            {
                yield return file;
            }
        }
    }

    [GeneratedRegex(@"(Tests?|Specs?)$")]
    private static partial Regex TestName();

    [GeneratedRegex(@"Integration|E2E|EndToEnd|End2End|Functional|Acceptance", RegexOptions.IgnoreCase)]
    private static partial Regex IntegrationName();

    [GeneratedRegex(@"<RootNamespace>([^<]*)</RootNamespace>", RegexOptions.IgnoreCase)]
    private static partial Regex RootNamespaceElement();
}
