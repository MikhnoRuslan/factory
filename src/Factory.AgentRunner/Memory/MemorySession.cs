using System.Globalization;
using System.Text.Json;
using Factory.AgentRunner.Agents;
using Factory.Data;
using Factory.Domain.Pipeline;
using Json.Schema;

namespace Factory.AgentRunner.Memory;

/// <summary>Who the tokens of a memory session are counted for: a task (the curator) or a project (lint).</summary>
public sealed record MemoryAccount(long? TaskId, long ProjectId);

/// <summary>
/// One Haiku session of project memory (ADR-0018): the curator and the lint model. It works on the data in its message
/// only, in an empty folder with read-only tools; its instructions are the system prompt, so what tasks wrote cannot
/// pose as an instruction. Tokens and limits are recorded like a step's.
/// </summary>
public sealed class MemorySession(IEnumerable<IAgentBackend> backends, AgentRunRepository runs, AgentRunnerOptions runner, MemoryOptions options)
{
    /// <summary>The structured answer, or null when it did not match the schema. Throws when the session did not finish.</summary>
    public async Task<JsonElement?> RunAsync(
        string name, string instructions, string message, string schema, JsonSchema parsed, MemoryAccount account, CancellationToken cancellationToken)
    {
        var backend = backends.FirstOrDefault(b => b.Executor == Executor.Claude)
            ?? throw new CuratorUnavailableException($"no Claude backend for the {name}");
        var folder = Path.Combine(runner.DataDirectory, name, Guid.NewGuid().ToString("N"));
        var rules = folder + ".md";
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(rules, instructions, cancellationToken);
            var owner = account.TaskId is { } task
                ? task.ToString(CultureInfo.InvariantCulture)
                : "project-" + account.ProjectId.ToString(CultureInfo.InvariantCulture);
            var log = Path.Combine(runner.DataDirectory, "logs", owner,
                string.Create(CultureInfo.InvariantCulture, $"{name}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.jsonl.gz"));
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            var request = new AgentRequest(folder, message, options.CuratorModel, "low", schema, AgentAccess.ReadOnly, rules, options.CuratorTimeout, log);
            var result = await backend.RunAsync(request, _ => { }, cancellationToken);
            if (result.Usage.Total > 0)
            {
                var usage = new TokenUsageRecord("claude", result.Model ?? options.CuratorModel, result.Usage.Input,
                    result.Usage.CacheRead, result.Usage.CacheWrite, result.Usage.Output, result.EquivalentCostUsd);
                await (account.TaskId is { } taskId
                    ? runs.AddTokenUsageAsync(taskId, null, usage, CancellationToken.None)
                    : runs.AddProjectTokenUsageAsync(account.ProjectId, usage, CancellationToken.None));
            }

            foreach (var window in result.RateLimit?.Windows ?? [])
            {
                try
                {
                    await runs.AddRateLimitAsync(new RateLimitReading("claude", AgentStepRunner.WindowName(window.Window), (decimal)window.Utilization * 100,
                        DbValues.LimitStatus.ToDb(AgentStepRunner.ReadStatus(window.Status)), window.ResetsAt), CancellationToken.None);
                }
                catch (Npgsql.PostgresException)
                {
                }
            }

            if (result.Outcome != RunOutcome.Succeeded)
            {
                throw new CuratorUnavailableException($"{name} {result.Outcome}: {result.Error}");
            }

            return result.StructuredOutput is { } output && parsed.Evaluate(output).IsValid ? output : null;
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                File.Delete(rules);
            }
            catch (IOException)
            {
            }
        }
    }
}
