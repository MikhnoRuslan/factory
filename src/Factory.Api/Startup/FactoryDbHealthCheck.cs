using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace Factory.Api.Startup;

/// <summary>Readiness: Factory DB answers.</summary>
public sealed class FactoryDbHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (NpgsqlException e)
        {
            return HealthCheckResult.Unhealthy("Factory DB is unreachable.", e);
        }
    }
}
