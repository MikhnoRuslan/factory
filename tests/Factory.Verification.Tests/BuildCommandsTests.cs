namespace Factory.Verification.Tests;

/// <summary>Restore by the lock files and build, from the profile or from the repository's stack.</summary>
public sealed class BuildCommandsTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "factory-build-" + Guid.NewGuid().ToString("N")[..8]);

    public BuildCommandsTests() => Directory.CreateDirectory(_repo);

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    [Fact]
    public void Dotnet_solution_with_lock_files_restores_in_locked_mode()
    {
        Write("Orders.slnx", "<Solution />");
        Write("src/Orders/packages.lock.json", "{}");

        var plan = BuildCommands.Detect(_repo);

        Assert.Equal(["dotnet restore Orders.slnx --locked-mode"], plan.Restore);
        Assert.Equal(["dotnet build Orders.slnx --no-restore"], plan.Build);
    }

    [Fact]
    public void Lock_files_in_build_output_or_node_modules_do_not_count()
    {
        Write("Orders.csproj", "<Project />");
        Write("bin/Debug/packages.lock.json", "{}");
        Write("node_modules/x/packages.lock.json", "{}");

        Assert.Equal(["dotnet restore Orders.csproj"], BuildCommands.Detect(_repo).Restore);
    }

    [Fact]
    public void Several_solutions_at_the_root_need_the_profile()
    {
        Write("Orders.sln", "");
        Write("Orders.Tools.sln", "");

        Assert.Throws<EnvironmentException>(() => BuildCommands.Detect(_repo));
        Assert.Equal(["make restore"], BuildCommands.For(_repo, "make restore", "make").Restore);
    }

    [Theory]
    [InlineData("package-lock.json", null, "npm ci", "npm run build")]
    [InlineData("pnpm-lock.yaml", null, "pnpm install --frozen-lockfile", "pnpm run build")]
    [InlineData("yarn.lock", ".yarnrc.yml", "yarn install --immutable", "yarn run build")]
    [InlineData("yarn.lock", null, "yarn install --frozen-lockfile", "yarn run build")]
    public void Node_installs_by_its_lock_file(string lockFile, string? extra, string restore, string build)
    {
        Write("package.json", """{ "scripts": { "build": "tsc" } }""");
        Write(lockFile, "");
        if (extra is not null)
        {
            Write(extra, "");
        }

        var plan = BuildCommands.Detect(_repo);

        Assert.Equal([restore], plan.Restore);
        Assert.Equal([build], plan.Build);
    }

    [Fact]
    public void Node_package_without_a_build_script_is_only_installed()
    {
        Write("package.json", """{ "scripts": { "test": "vitest" } }""");
        Write("package-lock.json", "");

        var plan = BuildCommands.Detect(_repo);

        Assert.Equal(["npm ci"], plan.Restore);
        Assert.Empty(plan.Build);
    }

    [Fact]
    public void Dotnet_backend_and_node_frontend_at_the_root_both_build()
    {
        Write("Shop.sln", "");
        Write("package.json", """{ "scripts": { "build": "vite build" } }""");
        Write("package-lock.json", "");

        var plan = BuildCommands.Detect(_repo);

        Assert.Equal(["dotnet restore Shop.sln", "npm ci"], plan.Restore);
        Assert.Equal(["dotnet build Shop.sln --no-restore", "npm run build"], plan.Build);
    }

    [Fact]
    public void Profile_commands_replace_what_is_found_and_an_unknown_stack_has_none()
    {
        var unknown = BuildCommands.Detect(_repo);
        Assert.Empty(unknown.Restore);
        Assert.Empty(unknown.Build);

        Write("Orders.slnx", "");
        var plan = BuildCommands.For(_repo, null, "dotnet build Orders.slnx -c Release");

        Assert.Equal(["dotnet restore Orders.slnx"], plan.Restore);
        Assert.Equal(["dotnet build Orders.slnx -c Release"], plan.Build);
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
