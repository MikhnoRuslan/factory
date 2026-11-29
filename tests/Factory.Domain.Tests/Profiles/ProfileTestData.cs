using Factory.Domain.Profiles;

namespace Factory.Domain.Tests.Profiles;

internal static class ProfileTestData
{
    public static string MiroExample => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Profiles", "miro-example.yaml"));

    /// <summary>The files the Miro example points to, so its import has nothing missing.</summary>
    public static FactoryFolder MiroFolder(string commit = "c1", string? yaml = null) => new(commit, new Dictionary<string, string>
    {
        [FactoryFolder.ProfileFile] = yaml ?? MiroExample,
        ["prompts/api-contract.md"] = "Check that the public API contract did not change by accident.",
        ["hooks/check-migrations.sh"] = "#!/bin/sh\ndotnet ef migrations has-pending-model-changes\n",
        ["hooks/regen-api-client.sh"] = "#!/bin/sh\nnpm run generate:client\n",
        ["skills/ef-migrations/SKILL.md"] = "# EF migrations\nOne migration per change.\n",
    });

    public static ProfileResult Load(string yaml) => ProfileLoader.FromYaml(yaml);

    /// <summary>A minimal valid file with extra lines appended.</summary>
    public static ProfileResult LoadWith(string yaml) => ProfileLoader.FromYaml("version: 1\n" + yaml);

    public static ProfileError Single(ProfileResult result)
    {
        Assert.False(result.IsValid);
        return Assert.Single(result.Errors);
    }
}
