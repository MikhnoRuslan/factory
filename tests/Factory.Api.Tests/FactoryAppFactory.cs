using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Factory.Api.Tests;

/// <summary>The factory host with machine checks off; a database is given per test when it needs one.</summary>
public sealed class FactoryAppFactory(string? connectionString = null, bool migrate = false, bool liveEvents = false, string? dataDirectory = null)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Factory:Api:LiveEvents", liveEvents ? "true" : "false");
        builder.UseSetting("Factory:Startup:CheckEnvironment", "false");
        builder.UseSetting("Factory:Startup:MigrateDatabase", migrate ? "true" : "false");
        builder.UseSetting("Factory:Orchestrator:Enabled", "false");
        builder.UseSetting("Factory:AgentRunner:Enabled", "false");
        builder.UseSetting("Factory:Acceptance:Enabled", "false");
        builder.UseSetting("Factory:Publish:Enabled", "false");
        builder.UseSetting("Factory:Intake:GitHub:Enabled", "false");
        builder.UseSetting("Factory:Intake:Jira:Enabled", "false");
        builder.UseSetting("Factory:Evals:Enabled", "false");
        builder.UseSetting("Factory:Notifications:Enabled", "false");
        builder.UseSetting("Factory:Evals:Root", EvalsRoot());
        builder.UseSetting("Factory:DataDirectory", dataDirectory ?? Path.Combine(Path.GetTempPath(), "factory-tests"));
        if (connectionString is not null)
        {
            builder.UseSetting("ConnectionStrings:FactoryDb", connectionString);
        }
    }

    /// <summary>The repository's eval dataset; runs start but no worker takes their cases.</summary>
    private static string EvalsRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Factory.slnx")))
            {
                return Path.Combine(folder.FullName, "evals");
            }
        }

        throw new InvalidOperationException("Factory.slnx not found above the test folder.");
    }
}
