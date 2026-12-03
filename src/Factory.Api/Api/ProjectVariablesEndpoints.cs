using System.Security.Claims;
using Factory.Api.Startup;
using Factory.Data;

namespace Factory.Api.Api;

// A project's environment variables (T-045), in the shapes of src/Factory.Web/src/api/types.ts.

/// <summary>A variable as the screen shows it: a secret's value never leaves the factory.</summary>
public sealed record ProjectVariableDto(string Name, string? Value, bool Secret, bool ForAgents, long UpdatedAt, string UpdatedBy);

/// <summary>
/// A variable to save. A null <c>Value</c> keeps the stored value of <c>Previous</c> (the name it had, for a rename) or
/// of <c>Name</c>; a secret made visible needs its value again, so unticking "secret" never reveals it.
/// </summary>
public sealed record VariableInput(string Name, string? Value, bool Secret, bool ForAgents, string? Previous = null);

public sealed record SaveVariablesInput(IReadOnlyList<VariableInput> Variables);

public static class ProjectVariablesEndpoints
{
    public static void MapProjectVariablesEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/projects/{id}/variables", GetAsync);
        api.MapPut("/projects/{id}/variables", SaveAsync);
    }

    private static async Task<IReadOnlyList<ProjectVariableDto>> GetAsync(
        string id, ProjectRepository projects, ProjectVariableRepository variables, CancellationToken cancellationToken)
    {
        var projectId = await RequireProjectAsync(id, projects, cancellationToken);
        return ToDto(await variables.ListAsync(projectId, cancellationToken));
    }

    private static async Task<IReadOnlyList<ProjectVariableDto>> SaveAsync(
        string id, SaveVariablesInput input, ProjectRepository projects, ProjectVariableRepository variables, ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var projectId = await RequireProjectAsync(id, projects, cancellationToken);
        // A missing list would wipe every variable, a missing item is no variable at all: both are refused.
        if (input?.Variables is null || input.Variables.Any(v => v is null))
        {
            throw ApiException.Invalid("variables_invalid");
        }

        try
        {
            var changes = input.Variables.Select(v => new VariableChange(v.Name ?? "", v.Value, v.Secret, v.ForAgents, v.Previous)).ToList();
            return ToDto(await variables.SaveAsync(projectId, changes, Access.ActorOf(user), cancellationToken));
        }
        catch (VariablesRejectedException e)
        {
            throw ApiException.Invalid(e.Code, new Dictionary<string, object> { ["name"] = e.Name });
        }
    }

    private static async Task<long> RequireProjectAsync(string id, ProjectRepository projects, CancellationToken cancellationToken)
    {
        var projectId = TaskViews.ParseId(id, "project_unknown");
        return await projects.GetAsync(projectId, cancellationToken) is { EvalRunId: null }
            ? projectId
            : throw ApiException.NotFound("project_unknown", id);
    }

    private static IReadOnlyList<ProjectVariableDto> ToDto(IReadOnlyList<StoredVariable> variables) =>
        [.. variables.Select(v => new ProjectVariableDto(
            v.Variable.Name, v.Variable.Secret ? null : v.Variable.Value, v.Variable.Secret, v.Variable.ForAgents,
            v.UpdatedAt.ToUnixTimeMilliseconds(), v.UpdatedBy))];
}
