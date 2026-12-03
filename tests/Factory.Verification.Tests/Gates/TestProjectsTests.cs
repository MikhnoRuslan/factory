using Factory.Verification.Gates;

namespace Factory.Verification.Tests.Gates;

/// <summary>Unit test projects are told from integration ones, so the unit gate does not run tests that need containers.</summary>
public sealed class TestProjectsTests : IDisposable
{
    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("factory-test-projects-");

    [Fact]
    public void Integration_projects_are_found_by_name_or_by_testcontainers_and_get_filters_by_namespace()
    {
        Write("src/Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("test/Shop.UnitTests/Shop.UnitTests.csproj", "<Project />");
        Write("test/My-Shop.IntegrationTests/My-Shop.IntegrationTests.csproj", "<Project />");
        Write("test/Shop.Api.Checks/Shop.Api.Checks.csproj",
            "<Project><PropertyGroup><RootNamespace>Shop.ApiChecks</RootNamespace></PropertyGroup>"
            + "<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"Testcontainers.PostgreSql\" /></ItemGroup></Project>");
        Write("test/Shop.UnitTests/obj/Copy.IntegrationTests.csproj", "<Project />");

        var projects = TestProjects.Find(_repo.FullName);

        Assert.Equal(
            [
                new TestProject("test/My-Shop.IntegrationTests/My-Shop.IntegrationTests.csproj", "My_Shop.IntegrationTests", true),
                new TestProject("test/Shop.Api.Checks/Shop.Api.Checks.csproj", "Shop.ApiChecks", true),
                new TestProject("test/Shop.UnitTests/Shop.UnitTests.csproj", "Shop.UnitTests", false),
            ],
            projects);
        Assert.Equal(
            ("FullyQualifiedName!~My_Shop.IntegrationTests.&FullyQualifiedName!~Shop.ApiChecks.", "FullyQualifiedName~My_Shop.IntegrationTests.|FullyQualifiedName~Shop.ApiChecks."),
            TestProjects.Filters(projects));
    }

    [Fact]
    public void A_repository_without_integration_projects_is_not_split()
    {
        Write("tests/Shop.Tests/Shop.Tests.csproj", "<Project />");

        Assert.Null(TestProjects.Filters(TestProjects.Find(_repo.FullName)));
    }

    [Theory]
    [InlineData("Shop.Tests", "Shop.Tests")]
    [InlineData("3d-Render.Tests", "_3d_Render.Tests")]
    public void A_project_without_a_root_namespace_gets_the_one_msbuild_makes_from_its_name(string name, string expected) =>
        Assert.Equal(expected, TestProjects.RootNamespace(name, "<Project />"));

    public void Dispose() => _repo.Delete(recursive: true);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_repo.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
