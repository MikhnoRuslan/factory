using Factory.Api.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Factory.Api.Tests;

public sealed class StartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("1.2.3 (Claude Code)", "1.2.3")]
    [InlineData("codex-cli 0.172.0", "0.172.0")]
    [InlineData("git version 2.56.1.windows.1", "2.56.1")]
    [InlineData("Docker version 27.1", "27.1.0")]
    [InlineData("no version here", null)]
    public void Finds_the_version_in_cli_output(string output, string? expected)
    {
        Assert.Equal(expected, ToolVersion.Find(output)?.ToString());
    }

    [Theory]
    [InlineData("urls", "http://localhost:5180", true)]
    [InlineData("urls", "http://127.0.0.1:5180;https://[::1]:7180", true)]
    [InlineData("urls", "http://0.0.0.0:5180", false)]
    [InlineData("urls", "http://*:5180", false)]
    [InlineData("urls", "http://+:5180", false)]
    [InlineData("urls", "http://loopback:5180", false)]
    [InlineData("urls", "http://factory.example.com:80", false)]
    [InlineData("http_ports", "5180", false)]
    [InlineData("https_ports", "7180", false)]
    [InlineData("Kestrel:Endpoints:Public:Url", "http://0.0.0.0:5180", false)]
    [InlineData("Kestrel:Endpoints:Local:Url", "http://localhost:5180", true)]
    [InlineData("urls", null, true)]
    public void Local_mode_accepts_only_loopback_bindings(string key, string? value, bool accepted)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        Assert.Equal(accepted, !FactoryStartup.NonLoopbackBindings(configuration).Any());
    }

    [Theory]
    [InlineData("http://127.0.0.1:5180", true)]
    [InlineData("http://[::1]:5180", true)]
    [InlineData("http://[::]:5180", false)]
    [InlineData("http://0.0.0.0:5180", false)]
    public void Listening_addresses_are_checked_after_binding(string address, bool accepted)
    {
        Assert.Equal(accepted, !FactoryStartup.NonLoopbackAddresses([address]).Any());
    }

    [Fact]
    public void Default_configuration_is_valid()
    {
        Assert.True(new FactoryOptionsValidator().Validate(null, new FactoryOptions()).Succeeded);
    }

    [Fact]
    public void A_number_that_is_no_mode_is_refused()
    {
        var result = new FactoryOptionsValidator().Validate(null, new FactoryOptions { Mode = (FactoryMode)2 });

        Assert.Contains(result.Failures!, f => f.StartsWith("Factory:Mode", StringComparison.Ordinal));
    }

    [Fact]
    public void Server_mode_needs_the_app_registration_it_signs_in_with()
    {
        var failures = new FactoryOptionsValidator().Validate(null, new FactoryOptions { Mode = FactoryMode.Server }).Failures!;

        Assert.Contains(failures, f => f.StartsWith("Factory:Auth:TenantId", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.StartsWith("Factory:Auth:ClientId", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.StartsWith("Factory:Auth:ClientSecret", StringComparison.Ordinal));

        var configured = new FactoryOptions { Mode = FactoryMode.Server };
        configured.Auth.TenantId = "contoso.example";
        configured.Auth.ClientId = "00000000-0000-0000-0000-000000000002";
        configured.Auth.ClientSecret = "not-a-secret";
        Assert.True(new FactoryOptionsValidator().Validate(null, configured).Succeeded);

        configured.Auth.Instance = "http://login.example";
        Assert.Contains(new FactoryOptionsValidator().Validate(null, configured).Failures!, f => f.StartsWith("Factory:Auth:Instance", StringComparison.Ordinal));
    }

    [Fact]
    public void Version_parts_too_long_for_an_int_are_not_a_version()
    {
        Assert.Null(ToolVersion.Find("build 12345678901.2.3"));
    }

    [Fact]
    public void Bad_version_range_names_the_key()
    {
        var options = new FactoryOptions();
        options.Codex.MinVersion = "latest";
        options.Claude.MaxVersion = "1.0.0";

        var failures = new FactoryOptionsValidator().Validate(null, options).Failures!;

        Assert.Contains(failures, f => f.StartsWith("Factory:Codex:MinVersion", StringComparison.Ordinal));
        Assert.Contains(failures, f => f.StartsWith("Factory:Claude:MaxVersion", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, null, FactoryStartup.LocalConnectionString)]
    [InlineData("Local", "Host=db", "Host=db")]
    [InlineData("Server", "Host=db", "Host=db")]
    public void Connection_string_falls_back_to_compose_only_in_local_mode(string? mode, string? configured, string expected)
    {
        Assert.Equal(expected, FactoryStartup.ResolveConnectionString(Configuration(mode, configured)));
    }

    [Fact]
    public void Server_mode_without_a_connection_string_is_refused()
    {
        Assert.Throws<InvalidOperationException>(() => FactoryStartup.ResolveConnectionString(Configuration("Server", null)));
    }

    [Fact]
    public async Task Unreachable_database_stops_the_start_and_says_how_to_start_it()
    {
        var logger = new ListLogger();
        await using var services = Services("Host=127.0.0.1;Port=1;Timeout=2");

        var ok = await FactoryStartup.PrepareAsync(services, Configuration(null, null), checkOnly: false, logger, Ct);

        Assert.False(ok);
        Assert.Contains(logger.Errors, e => e.Contains("./factory.ps1 up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Non_loopback_url_in_local_mode_stops_the_start()
    {
        var logger = new ListLogger();
        await using var services = Services("Host=127.0.0.1;Port=1", migrate: false);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://0.0.0.0:5180" })
            .Build();

        var ok = await FactoryStartup.PrepareAsync(services, configuration, checkOnly: false, logger, Ct);

        Assert.False(ok);
        Assert.Contains(logger.Errors, e => e.Contains("http://0.0.0.0:5180", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Malformed_connection_string_is_reported_not_thrown()
    {
        var logger = new ListLogger();
        await using var services = Services("Host=localhost;NoSuchKeyword=1");

        var ok = await FactoryStartup.PrepareAsync(services, Configuration(null, null), checkOnly: false, logger, Ct);

        Assert.False(ok);
        Assert.Contains(logger.Errors, e => e.Contains("ConnectionStrings:FactoryDb is invalid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Database_is_not_touched_after_a_fatal_problem()
    {
        var logger = new ListLogger();
        await using var services = Services("Host=127.0.0.1;Port=1;Timeout=2");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://0.0.0.0:5180" })
            .Build();

        await FactoryStartup.PrepareAsync(services, configuration, checkOnly: false, logger, Ct);

        Assert.DoesNotContain(logger.Errors, e => e.Contains("factory db", StringComparison.Ordinal));
    }

    private static ServiceProvider Services(string connectionString, bool migrate = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IValidateOptions<FactoryOptions>, FactoryOptionsValidator>();
        services.AddOptions<FactoryOptions>().Configure(o =>
        {
            o.Startup.CheckEnvironment = false;
            o.Startup.MigrateDatabase = migrate;
        });
        // Lazy, as in Program.cs, so a malformed connection string fails inside PrepareAsync.
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        return services.BuildServiceProvider();
    }

    private static IConfiguration Configuration(string? mode, string? connectionString) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Factory:Mode"] = mode,
                ["ConnectionStrings:FactoryDb"] = connectionString,
            })
            .Build();

    private sealed class ListLogger : ILogger
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
