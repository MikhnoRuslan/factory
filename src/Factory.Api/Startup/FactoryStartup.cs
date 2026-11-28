using System.Net;
using System.Net.Sockets;
using Factory.Data.Migrations;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Factory.Api.Startup;

/// <summary>
/// Everything that must hold before the factory serves: valid configuration, a loopback-only API in local mode,
/// the tools on this machine, a reachable and migrated Factory DB. Problems are logged with what to do and the
/// process exits with code 1.
/// </summary>
public static class FactoryStartup
{
    public const string ConnectionStringName = "FactoryDb";

    /// <summary>The database compose.yml starts; used in local mode when ConnectionStrings:FactoryDb is not set.</summary>
    public const string LocalConnectionString =
        "Host=localhost;Port=55433;Database=factory;Username=factory;Password=factory";

    public static string ResolveConnectionString(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString(ConnectionStringName);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var mode = configuration[$"{FactoryOptions.Section}:{nameof(FactoryOptions.Mode)}"];
        return mode is null || string.Equals(mode, nameof(FactoryMode.Local), StringComparison.OrdinalIgnoreCase)
            ? LocalConnectionString
            : throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} must be set outside local mode.");
    }

    /// <param name="checkOnly">Report the environment and the database connection, change nothing.</param>
    public static async Task<bool> PrepareAsync(
        IServiceProvider services,
        IConfiguration configuration,
        bool checkOnly,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        FactoryOptions options;
        try
        {
            options = services.GetRequiredService<IOptions<FactoryOptions>>().Value;
        }
        catch (OptionsValidationException e)
        {
            foreach (var failure in e.Failures)
            {
                logger.ConfigurationProblem(failure);
            }

            return false;
        }

        var ok = true;

        if (options.Mode == FactoryMode.Local)
        {
            foreach (var binding in NonLoopbackBindings(configuration))
            {
                logger.NonLoopbackUrl(binding);
                ok = false;
            }
        }

        if (options.Startup.CheckEnvironment || checkOnly)
        {
            var results = await new EnvironmentCheck(services.GetRequiredService<IToolProbe>(), options, readOnly: checkOnly).RunAsync(cancellationToken);
            foreach (var result in results)
            {
                switch (result.Severity)
                {
                    case CheckSeverity.Ok:
                        logger.CheckOk(result.Name, result.Message);
                        break;
                    case CheckSeverity.Warning:
                        logger.CheckWarning(result.Name, result.Message);
                        break;
                    default:
                        logger.CheckFailed(result.Name, result.Message);
                        ok = false;
                        break;
                }
            }
        }

        // Do not touch the database after a fatal problem; `check` still reports it.
        if (!ok && !checkOnly)
        {
            return false;
        }

        if (options.Startup.MigrateDatabase || checkOnly)
        {
            NpgsqlDataSource dataSource;
            try
            {
                dataSource = services.GetRequiredService<NpgsqlDataSource>();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                logger.CheckFailed("factory db", $"ConnectionStrings:{ConnectionStringName} is invalid: {e.Message}");
                return false;
            }

            ok &= await PrepareDatabaseAsync(dataSource, checkOnly, logger, cancellationToken);
        }

        return ok;
    }

    /// <summary>
    /// Configured bindings that would listen beyond loopback: <c>urls</c> (ASPNETCORE_URLS, launch profile),
    /// <c>http_ports</c>/<c>https_ports</c> (always every interface) and Kestrel endpoints.
    /// </summary>
    public static IEnumerable<string> NonLoopbackBindings(IConfiguration configuration)
    {
        var urls = (configuration["urls"] ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(e => e["Url"])
            .OfType<string>();

        foreach (var url in urls.Concat(endpoints).Where(u => !IsLoopback(u)))
        {
            yield return url;
        }

        foreach (var key in new[] { "http_ports", "https_ports" })
        {
            if (!string.IsNullOrWhiteSpace(configuration[key]))
            {
                yield return $"{key}={configuration[key]} (ports bind every interface)";
            }
        }
    }

    /// <summary>Addresses the server actually listens on that are not loopback (a wildcard shows as [::] or 0.0.0.0).</summary>
    public static IEnumerable<string> NonLoopbackAddresses(IEnumerable<string> addresses) =>
        addresses.Where(a => !IsLoopback(a));

    /// <summary>
    /// Only "localhost" and loopback IP literals. Kestrel binds any other host name, including "loopback",
    /// to every interface, although <see cref="Uri.IsLoopback"/> says true for it.
    /// </summary>
    private static bool IsLoopback(string url)
    {
        // Kestrel's own parser, so the host is read exactly as Kestrel will bind it ("*", "+", names, IPs).
        BindingAddress address;
        try
        {
            address = BindingAddress.Parse(url);
        }
        catch (FormatException)
        {
            return false;
        }

        if (string.Equals(address.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);
    }

    private static async Task<bool> PrepareDatabaseAsync(
        NpgsqlDataSource dataSource,
        bool checkOnly,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var target = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString);
        var where = $"{target.Host}:{target.Port}/{target.Database}";
        try
        {
            if (checkOnly)
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                logger.DbReachable(where);
                return true;
            }

            var applied = await new MigrationRunner(dataSource).MigrateAsync(cancellationToken);
            logger.DbMigrated(where, applied.Count == 0 ? "none, schema up to date" : string.Join(", ", applied));
            return true;
        }
        catch (Exception e) when (e is NpgsqlException or SocketException or TimeoutException)
        {
            logger.DbUnreachable(where, e.Message.TrimEnd('.'));
            return false;
        }
        catch (MigrationChecksumException e)
        {
            logger.CheckFailed("factory db", e.Message);
            return false;
        }
    }
}
