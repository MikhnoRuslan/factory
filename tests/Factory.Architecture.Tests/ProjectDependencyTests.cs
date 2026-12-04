using System.Xml.Linq;

namespace Factory.Architecture.Tests;

/// <summary>
/// Keeps the project graph aligned with the C4 L2 containers: the domain depends on nothing, the containers depend
/// only on the domain, Factory DB (Factory.Data) and the shared worktree library (Factory.Workspace) and talk to each
/// other through the database queue, and only the host (Factory.Api) wires them together.
/// </summary>
public sealed class ProjectDependencyTests
{
    private static readonly Dictionary<string, string[]> AllowedReferences = new(StringComparer.Ordinal)
    {
        ["Factory.Domain"] = [],
        ["Factory.Data"] = ["Factory.Domain"],

        // Shared library, not a container: the git worktree of a task and of a claimed step, used by every container
        // that works in it.
        ["Factory.Workspace"] = ["Factory.Domain", "Factory.Data"],
        ["Factory.Orchestrator"] = ["Factory.Domain", "Factory.Data"],
        ["Factory.AgentRunner"] = ["Factory.Domain", "Factory.Data", "Factory.Workspace"],
        ["Factory.Verification"] = ["Factory.Domain", "Factory.Data", "Factory.Workspace"],
        ["Factory.Scm"] = ["Factory.Domain", "Factory.Data", "Factory.Workspace"],
        ["Factory.Notifications"] = ["Factory.Domain", "Factory.Data"],
        ["Factory.Api"] = ["Factory.Domain", "Factory.Data", "Factory.Workspace", "Factory.Orchestrator", "Factory.AgentRunner", "Factory.Verification", "Factory.Scm", "Factory.Notifications"],
    };

    public static TheoryData<string> SourceProjects => [.. FindSourceProjects().Keys];

    [Fact]
    public void Every_source_project_has_a_dependency_rule()
    {
        var projects = FindSourceProjects().Keys.Order(StringComparer.Ordinal);

        Assert.Equal(AllowedReferences.Keys.Order(StringComparer.Ordinal), projects);
    }

    [Theory]
    [MemberData(nameof(SourceProjects))]
    public void Project_references_only_allowed_projects(string project)
    {
        var references = ReadProjectReferences(FindSourceProjects()[project]);

        var forbidden = references.Except(AllowedReferences[project], StringComparer.Ordinal);

        Assert.Empty(forbidden);
    }

    [Fact]
    public void Every_project_is_in_the_solution()
    {
        var root = RepositoryRoot();
        var solution = XDocument.Load(Path.Combine(root, "Factory.slnx"));
        var inSolution = solution.Descendants("Project")
            .Select(p => Path.GetFileNameWithoutExtension((string)p.Attribute("Path")!))
            .ToHashSet(StringComparer.Ordinal);

        var onDisk = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
            .Select(Path.GetFileNameWithoutExtension);
        var missing = onDisk.Where(p => !inSolution.Contains(p!)).ToList();

        Assert.Empty(missing);
    }

    private static Dictionary<string, string> FindSourceProjects() =>
        Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.csproj", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetFileNameWithoutExtension(p), StringComparer.Ordinal);

    private static IEnumerable<string> ReadProjectReferences(string csproj) =>
        XDocument.Load(csproj)
            .Descendants("ProjectReference")
            .Select(r => Path.GetFileNameWithoutExtension(((string)r.Attribute("Include")!).Replace('\\', '/')));

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Factory.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Factory.slnx not found above " + AppContext.BaseDirectory);
    }
}
