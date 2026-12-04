using System.Text.Json.Serialization;
using Factory.Data;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Factory.Api.Api;

/// <summary>
/// The Factory API (T-021): REST under <c>/api</c>, live events on the SignalR hub <c>/api/live</c>, the OpenAPI
/// description at <c>/api/openapi.json</c>. The UI's contract is <c>src/Factory.Web/src/api/types.ts</c>.
/// </summary>
public static class FactoryApi
{
    public static IServiceCollection AddFactoryApi(this IServiceCollection services, bool liveEvents = true)
    {
        services.ConfigureHttpJsonOptions(options =>
        {
            // camelCase fields (web defaults); an absent optional field is left out, as the UI's types expect.
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        services.AddProblemDetails();
        services.AddOpenApi(options => options.ShouldInclude = description => description.RelativePath?.StartsWith("api/", StringComparison.Ordinal) == true);
        services.AddSignalR().AddJsonProtocol(options =>
            options.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TaskRepository>();
        services.TryAddSingleton<ProjectRepository>();
        services.TryAddSingleton<ProfileRepository>();
        services.TryAddSingleton<ProjectFilesRepository>();
        services.TryAddSingleton<AgentRunRepository>();
        services.TryAddSingleton<AcceptanceReportRepository>();
        services.TryAddSingleton<ApiReadRepository>();
        services.TryAddSingleton<MemoryRepository>();
        services.TryAddSingleton<EvalRepository>();
        services.TryAddSingleton<ProjectCheckRepository>();
        services.AddSingleton<TaskViews>();
        services.AddSingleton<QueueReasons>();
        services.AddHttpContextAccessor();
        services.AddSingleton<ActionRunner>();
        services.AddSingleton<LiveEvents>();
        if (liveEvents)
        {
            services.AddHostedService<LiveEventsBridge>();
        }

        return services;
    }

    /// <summary>The UI's dev server, which proxies <c>/api</c> to the factory (T-022).</summary>
    private static readonly string[] DevOrigins = ["http://localhost:5173", "http://127.0.0.1:5173"];

    public static WebApplication MapFactoryApi(this WebApplication app)
    {
        app.UseApiErrors();

        // A page from another site in the user's browser must not change tasks through the local API (no sign-in in
        // local mode, ADR-0017): a request that changes something and says it comes from another origin is refused.
        var allowed = app.Configuration.GetSection("Factory:Api:AllowedOrigins").Get<string[]>() ?? DevOrigins;
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path.StartsWithSegments("/api")
                && !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
                && request.Headers.Origin.ToString() is { Length: > 0 } origin
                && !SameHost(origin, request.Host)
                && !allowed.Contains(origin, StringComparer.OrdinalIgnoreCase))
            {
                throw new ApiException(StatusCodes.Status403Forbidden, "origin_forbidden");
            }

            await next(context);
        });
        app.MapOpenApi("/api/openapi.json");
        var api = app.MapGroup("/api");
        api.MapProjectEndpoints();
        api.MapProfileEndpoints();
        api.MapProjectFilesEndpoints();
        api.MapProjectVariablesEndpoints();
        api.MapNotificationEndpoints();

        api.MapTaskEndpoints();
        api.MapLimitEndpoints();
        api.MapMemoryEndpoints();
        api.MapEvalEndpoints();
        api.MapReadinessEndpoints();
        api.MapReviewEndpoints();
        // Server mode (T-025): a connection ends with its sign-in, so live events do not outlast the session.
        app.MapHub<LiveHub>(LiveHub.Path, options => options.CloseOnAuthenticationExpiration = true);
        return app;
    }

    private static bool SameHost(string origin, HostString host) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && string.Equals(uri.Authority, host.Value, StringComparison.OrdinalIgnoreCase);
}
