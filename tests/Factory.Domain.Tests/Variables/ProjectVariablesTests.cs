using Factory.Domain.Variables;

namespace Factory.Domain.Tests.Variables;

/// <summary>Rules for a project's environment variables (T-045).</summary>
public sealed class ProjectVariablesTests
{
    private static ProjectVariable Variable(string name, string value = "v", bool secret = false) => new(name, value, secret, false);

    [Theory]
    [InlineData("ConnectionStrings__Db")]
    [InlineData("_PRIVATE")]
    [InlineData("Auth__ClientSecret")]
    public void Ordinary_names_are_valid(string name) => Assert.Null(ProjectVariables.Validate([Variable(name)]));

    [Theory]
    [InlineData("1st", "variable_name_invalid")]
    [InlineData("has space", "variable_name_invalid")]
    [InlineData("a-b", "variable_name_invalid")]
    [InlineData("", "variable_name_invalid")]
    [InlineData("PATH", "variable_name_reserved")]
    [InlineData("docker_host", "variable_name_reserved")]
    [InlineData("FACTORY_RESULTS_DIR", "variable_name_reserved")]
    [InlineData("Factory__Scm__GitHub__Token", "variable_name_reserved")]
    [InlineData("CLAUDE_CONFIG_DIR", "variable_name_reserved")]
    [InlineData("NODE_OPTIONS", "variable_name_reserved")]
    [InlineData("DYLD_INSERT_LIBRARIES", "variable_name_reserved")]
    public void Names_the_factory_cannot_set_are_refused(string name, string code) =>
        Assert.Equal((code, name), ProjectVariables.Validate([Variable(name)]));

    [Fact]
    public void Names_differing_only_in_case_are_one_variable() =>
        Assert.Equal(("variable_duplicate", "DB"), ProjectVariables.Validate([Variable("Db"), Variable("DB")]));

    [Fact]
    public void Secrets_are_masked_longest_first_and_short_ones_are_left()
    {
        var secrets = ProjectVariables.SecretValues(
            [Variable("A", "pass", secret: true), Variable("B", "password1", secret: true), Variable("C", "abc", secret: true), Variable("D", "visible")]);

        Assert.Equal(["password1", "pass"], secrets);
        Assert.Equal("login *** then *** then abc and visible", ProjectVariables.Mask("login password1 then pass then abc and visible", secrets));
    }

    [Fact]
    public void The_canonical_text_follows_values_and_flags_not_order()
    {
        var first = ProjectVariables.Canonical([Variable("A", "1"), Variable("B", "2")]);

        Assert.Equal(first, ProjectVariables.Canonical([Variable("B", "2"), Variable("A", "1")]));
        Assert.NotEqual(first, ProjectVariables.Canonical([Variable("A", "1"), Variable("B", "3")]));
        Assert.NotEqual(first, ProjectVariables.Canonical([Variable("A", "1"), Variable("B", "2", secret: true)]));
    }
}
