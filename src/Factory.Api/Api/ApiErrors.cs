using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Factory.Api.Api;

/// <summary>
/// A failure the UI renders by code (src/Factory.Web/src/api/errors.ts): problem details with <c>code</c> and
/// <c>params</c>, never prose the UI would have to parse.
/// </summary>
public sealed class ApiException(int status, string code, IReadOnlyDictionary<string, object>? parameters = null) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IReadOnlyDictionary<string, object> Parameters { get; } = parameters ?? new Dictionary<string, object>();

    public static ApiException NotFound(string code, string? id = null) =>
        new(StatusCodes.Status404NotFound, code, id is null ? null : new Dictionary<string, object> { ["id"] = id });

    public static ApiException Invalid(string code, IReadOnlyDictionary<string, object>? parameters = null) =>
        new(StatusCodes.Status400BadRequest, code, parameters);

    public static ApiException Conflict(string code, IReadOnlyDictionary<string, object>? parameters = null) =>
        new(StatusCodes.Status409Conflict, code, parameters);
}

public static class ApiErrors
{
    public static ProblemDetails Problem(int status, string code, IReadOnlyDictionary<string, object>? parameters = null)
    {
        var problem = new ProblemDetails { Status = status, Title = code, Type = $"https://dark-factory.local/errors/{code}" };
        problem.Extensions["code"] = code;
        problem.Extensions["params"] = parameters ?? new Dictionary<string, object>();
        return problem;
    }

    /// <summary>
    /// Turns <see cref="ApiException"/> into its problem details: an expected answer, not logged as an error. Anything
    /// else is a 500 without details, logged by the exception handler.
    /// </summary>
    public static IApplicationBuilder UseApiErrors(this IApplicationBuilder app)
    {
        app.UseExceptionHandler(handler => handler.Run(context =>
            WriteAsync(context, Problem(StatusCodes.Status500InternalServerError, "internal_error"))));
        return app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (ApiException api) when (!context.Response.HasStarted)
            {
                await WriteAsync(context, Problem(api.Status, api.Code, api.Parameters));
            }
        });
    }

    private static Task WriteAsync(HttpContext context, ProblemDetails problem)
    {
        context.Response.StatusCode = problem.Status!.Value;
        return context.Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }
}
