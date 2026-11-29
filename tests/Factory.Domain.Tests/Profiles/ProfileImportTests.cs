using System.Text.Json.Nodes;
using Factory.Domain.Profiles;
using static Factory.Domain.Tests.Profiles.ProfileTestData;

namespace Factory.Domain.Tests.Profiles;

/// <summary>Import of .factory/ at connection, secrets, and detecting changes in the repository.</summary>
public sealed class ProfileImportTests
{
    private const string GitHubToken = "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB";

    [Fact]
    public void Repository_without_factory_folder_gets_the_default_profile()
    {
        var import = ProfileImport.Import(null);

        Assert.True(import.IsValid);
        Assert.Equal(ProfileSource.Default, import.Source);
        Assert.Null(import.RepoCommit);
        Assert.True(JsonNode.DeepEquals(ProfileLoader.Defaults().Document, import.Document));
    }

    [Fact]
    public void Folder_without_factory_yaml_gets_the_default_profile()
    {
        var import = ProfileImport.Import(new FactoryFolder("c1", new Dictionary<string, string> { ["prompts/a.md"] = "x" }));

        Assert.Equal(ProfileSource.Default, import.Source);
    }

    [Fact]
    public void Factory_folder_is_imported_with_its_commit()
    {
        var import = ProfileImport.Import(MiroFolder("abc123"));

        Assert.Empty(import.Errors);
        Assert.Equal((ProfileSource.Repo, "abc123"), (import.Source, import.RepoCommit));
        Assert.Equal(2, import.Profile!.CustomSteps.Count);
    }

    [Fact]
    public void Files_the_profile_points_to_must_exist()
    {
        var folder = MiroFolder();
        var files = folder.Files.Where(f => f.Key is not "prompts/api-contract.md" and not "hooks/regen-api-client.sh" and not "skills/ef-migrations/SKILL.md")
            .ToDictionary();

        var import = ProfileImport.Import(folder with { Files = files });

        Assert.Equal(
            [
                ("custom_steps[0].prompt", "prompts/api-contract.md"),
                ("hooks[0].run", "hooks/regen-api-client.sh"),
                ("skills[0].path", "skills/ef-migrations"),
            ],
            import.Errors.Select(e => (e.Path, (string)e.Params!["file"])));
        Assert.All(import.Errors, e => Assert.Equal(ProfileErrorCodes.FileMissing, e.Code));
        Assert.Null(import.Document);
    }

    [Fact]
    public void Inline_prompts_and_plain_commands_are_not_files()
    {
        var import = ProfileImport.Import(new FactoryFolder("c1", new Dictionary<string, string>
        {
            [FactoryFolder.ProfileFile] = """
                version: 1
                custom_steps:
                  - { name: review, after: critic, kind: agent, prompt: Check the naming of public types. }
                  - { name: lint, after: implement, kind: command, run: dotnet format --verify-no-changes }
                """,
        }));

        Assert.Empty(import.Errors);
    }

    [Fact]
    public void Secret_in_factory_yaml_fails_the_import_without_showing_it()
    {
        var yaml = $"version: 1\nenvironment:\n  services:\n    env:\n      GH: {GitHubToken}\n";

        var import = ProfileImport.Import(MiroFolder(yaml: yaml));

        var error = Assert.Single(import.Errors);
        Assert.Equal(("environment.services.env.GH", ProfileErrorCodes.SecretFound, 5), (error.Path, error.Code, error.Line));
        Assert.Equal("github_token", error.Params!["kind"]);
        Assert.DoesNotContain(GitHubToken, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Secret_is_reported_even_next_to_schema_errors()
    {
        var result = LoadWith($"bogus: 1\nhooks:\n  - {{ step: implement, when: post, run: \"curl -H 'Authorization: {GitHubToken}'\" }}");

        Assert.Equal(
            [("bogus", ProfileErrorCodes.UnknownKey), ("hooks[0].run", ProfileErrorCodes.SecretFound)],
            result.Errors.Select(e => (e.Path, e.Code)).Order());
    }

    [Fact]
    public void Secret_in_another_file_of_the_folder_fails_the_import()
    {
        var folder = MiroFolder();
        var files = new Dictionary<string, string>(folder.Files)
        {
            ["hooks/regen-api-client.sh"] = "#!/bin/sh\nexport API_TOKEN=s3cr3tS3cr3tValue\nnpm run generate:client\n",
        };

        var import = ProfileImport.Import(folder with { Files = files });

        var error = Assert.Single(import.Errors);
        Assert.Equal(("hooks/regen-api-client.sh", ProfileErrorCodes.SecretFound, 2), (error.Path, error.Code, error.Line));
        Assert.Equal("credential", error.Params!["kind"]);
    }

    [Theory]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----", "private_key")]
    [InlineData("AKIAIOSFODNN7EXAMPLE", "aws_access_key")]
    [InlineData("xoxb-1234567890-abcdefghij", "slack_token")]
    [InlineData("ATATT3xFfGF0abcdefghijklmnopqrstuvwxyz", "atlassian_token")]
    [InlineData("sk-ant-api03-abcdefghijklmnopqrstuvwxyz", "api_key")]
    [InlineData("github_pat_11ABCDEFG0123456789_abcdefghijklmnop", "github_token")]
    public void Known_token_formats_are_found(string value, string kind)
    {
        var error = Assert.Single(SecretScanner.ScanFile("prompts/x.md", $"text\n{value}\n"));

        Assert.Equal((kind, 2), ((string)error.Params!["kind"], error.Line));
    }

    [Theory]
    [InlineData("export GITHUB_TOKEN=${GITHUB_TOKEN}")]
    [InlineData("PASSWORD=test")]
    [InlineData("password: must be rotated every quarter")]
    [InlineData("token=$(cat /run/secrets/token)")]
    [InlineData("TEST_PG=Host=localhost;Port=5432;Password=test")]
    public void Placeholders_test_passwords_and_prose_are_not_secrets(string line)
    {
        Assert.Empty(SecretScanner.ScanFile("hooks/x.sh", line));
    }

    [Fact]
    public void Credential_named_variable_with_a_literal_value_is_a_secret()
    {
        var result = LoadWith("environment:\n  services:\n    env:\n      JIRA_API_TOKEN: abcdefgh12345678\n      DB_PASSWORD: \"{secrets:db}\"");

        var error = Single(result);
        Assert.Equal(("environment.services.env.JIRA_API_TOKEN", ProfileErrorCodes.SecretFound), (error.Path, error.Code));
    }

    [Fact]
    public void Repository_matching_the_profile_is_unchanged()
    {
        var current = ProfileImport.Import(MiroFolder()).Document!;

        var check = ProfileImport.CheckRepository(current, current, MiroFolder("c2"));

        Assert.Equal(RepoCheckOutcome.Unchanged, check.Outcome);
    }

    [Fact]
    public void Edits_in_the_ui_on_top_of_an_import_are_not_a_repository_change()
    {
        var imported = ProfileImport.Import(MiroFolder()).Document!;
        var edited = ProfileLoader.FromJson(SetMaxParallel(imported, 4).ToJsonString()).Document!;

        var check = ProfileImport.CheckRepository(edited, imported, MiroFolder("c2"));

        Assert.Equal(RepoCheckOutcome.Unchanged, check.Outcome);
    }

    [Fact]
    public void Changed_factory_folder_is_offered_with_a_diff()
    {
        var current = ProfileImport.Import(MiroFolder()).Document!;
        var changed = MiroExample.Replace("min_score: 50", "min_score: 60", StringComparison.Ordinal);

        var check = ProfileImport.CheckRepository(current, current, MiroFolder("c2", changed));

        Assert.Equal((RepoCheckOutcome.Changed, "c2"), (check.Outcome, check.RepoCommit));
        Assert.Equal(["acceptance.tests.mutation.min_score"], check.Diff!.ChangedPaths);
        Assert.Contains("-    mutation: {enabled: true, min_score: 50}\n+    mutation: {enabled: true, min_score: 60}\n", check.Diff.Text, StringComparison.Ordinal);
        Assert.StartsWith("--- current\n+++ repository\n@@ -", check.Diff.Text, StringComparison.Ordinal);
        Assert.Equal(60L, (long)check.Document!["acceptance"]!["tests"]!["mutation"]!["min_score"]!);
    }

    [Fact]
    public void Invalid_factory_folder_is_reported_with_its_errors()
    {
        var current = ProfileImport.Import(MiroFolder()).Document!;

        var check = ProfileImport.CheckRepository(current, current, MiroFolder("c2", "version: 1\nsteps: { implement: { enabled: false } }"));

        Assert.Equal(RepoCheckOutcome.Invalid, check.Outcome);
        Assert.Equal(ProfileErrorCodes.FundamentalStep, Assert.Single(check.Errors).Code);
    }

    [Fact]
    public void Factory_folder_added_to_a_project_on_defaults_is_offered()
    {
        var current = ProfileLoader.Defaults().Document!;

        var check = ProfileImport.CheckRepository(current, null, MiroFolder("c2"));

        Assert.Equal(RepoCheckOutcome.Changed, check.Outcome);
    }

    [Fact]
    public void Project_configured_in_the_ui_without_factory_folder_is_unchanged()
    {
        var current = ProfileLoader.FromJson(SetMaxParallel(ProfileLoader.Defaults().Document!, 4).ToJsonString()).Document!;

        var check = ProfileImport.CheckRepository(current, null, Empty("c2"));

        Assert.Equal(RepoCheckOutcome.Unchanged, check.Outcome);
    }

    [Fact]
    public void Factory_folder_removed_from_the_repository_offers_the_defaults()
    {
        var imported = ProfileImport.Import(MiroFolder()).Document!;

        var check = ProfileImport.CheckRepository(imported, imported, Empty("c2"));

        Assert.Equal((RepoCheckOutcome.Changed, "c2"), (check.Outcome, check.RepoCommit));
        Assert.True(JsonNode.DeepEquals(ProfileLoader.Defaults().Document, check.Document));
    }

    [Fact]
    public void Secret_in_a_folder_without_factory_yaml_fails_the_import()
    {
        var folder = new FactoryFolder("c1", new Dictionary<string, string> { ["hooks/a.sh"] = "export JIRA_API_TOKEN=literal123 # service credential\n" });

        var import = ProfileImport.Import(folder);

        Assert.Equal(("hooks/a.sh", ProfileErrorCodes.SecretFound, 1), (Assert.Single(import.Errors).Path, import.Errors[0].Code, import.Errors[0].Line));
        Assert.Null(import.Document);
    }

    [Fact]
    public void Missing_file_error_points_to_its_line()
    {
        var import = ProfileImport.Import(new FactoryFolder("c1", new Dictionary<string, string>
        {
            [FactoryFolder.ProfileFile] = "version: 1\nhooks:\n  - step: implement\n    when: post\n    run: hooks/no.sh\n",
        }));

        var error = Assert.Single(import.Errors);
        Assert.Equal(("hooks[0].run", ProfileErrorCodes.FileMissing, 5), (error.Path, error.Code, error.Line));
    }

    [Theory]
    [InlineData("TEST_DB_PASSWORD_URL: 'Host=localhost;Port=5432;Password=Str0ngTestPass'")]
    [InlineData("DB_URL: \"Server={db:1433};User Id=sa;Password=Your_strong_pass1\"")]
    public void Connection_strings_to_test_services_are_not_secrets(string variable)
    {
        Assert.Empty(LoadWith($"environment:\n  services:\n    env:\n      {variable}").Errors);
    }

    [Fact]
    public void Connection_string_with_a_real_password_to_a_remote_host_is_a_secret()
    {
        var error = Single(LoadWith("environment:\n  services:\n    env:\n      DB: \"Host=db.acme.example;Password=Pr0dPassw0rd\""));

        Assert.Equal(("environment.services.env.DB", ProfileErrorCodes.SecretFound), (error.Path, error.Code));
    }

    [Fact]
    public void Assignments_in_prompts_are_prose()
    {
        Assert.Empty(SecretScanner.ScanFile("prompts/review.md", "token: verification\npassword: required-everywhere\n"));
    }

    private static FactoryFolder Empty(string commit) => new(commit, new Dictionary<string, string>());

    private static JsonObject SetMaxParallel(JsonObject document, int value)
    {
        var copy = (JsonObject)document.DeepClone();
        copy["tasks"]!["max_parallel"] = value;
        return copy;
    }
}
