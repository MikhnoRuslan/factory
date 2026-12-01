using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Data;
using Factory.Data.Queue;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Workspace;

namespace Factory.AgentRunner.Steps;

/// <summary>A file of the context package, with the line the prompt uses to point the agent at it.</summary>
public sealed record ContextFile(string Name, string Content, string Description);

/// <summary>
/// The factory's step contracts (ADR-0007): for each agent step the context package it gets in
/// <c>.factory-run/context/</c>, its prompt (the factory's base prompt plus the project's additions from
/// <c>.factory/prompts/</c> and skills), the JSON schema of its answer, and how the answer becomes a verdict.
/// Prompts and schemas belong to the factory and are versioned with it; the project only adds to them.
/// </summary>
public sealed partial class StepContracts(TaskRepository tasks, HumanActionRepository steps, AgentRunRepository runs, WorkspaceManager git)
    : IStepContracts
{
    public const string ContextFolder = WorkspaceManager.RunFolder + "/context";

    public async Task<StepInvocation> BuildAsync(StepContext context, CancellationToken cancellationToken)
    {
        var files = await PackageAsync(context, cancellationToken);

        // Nothing of an earlier step's run folder survives: the critic must not find the implementer's scratch files.
        var run = Path.Combine(context.Workspace.Path, WorkspaceManager.RunFolder);
        if (Directory.Exists(run))
        {
            Directory.Delete(run, recursive: true);
        }

        var folder = Path.Combine(run, "context");
        foreach (var file in files)
        {
            var path = Path.Combine(folder, file.Name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Content, cancellationToken);
        }

        // The step's built-in skills (ADR-0014), next to its context. Loading them natively is T-033.
        foreach (var (name, content) in BuiltinSkills.For(context.Claim.Step))
        {
            var path = Path.Combine(run, "skills", name, "SKILL.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, cancellationToken);
        }

        return new StepInvocation(await PromptAsync(context, files, cancellationToken), Schema(context.Claim.Step));
    }

    public StepVerdict ReadVerdict(StepContext context, JsonElement result)
    {
        string Text(string name) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : "";
        return context.Claim.Step.Kind switch
        {
            StepKind.Refinement => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("questions", out var questions)
                && questions.ValueKind == JsonValueKind.Array && questions.GetArrayLength() > 0
                ? StepVerdict.Questions
                : StepVerdict.NoQuestions,
            StepKind.Critic => Text("verdict") == "accept" ? StepVerdict.Accept : StepVerdict.Reject,

            // "Decided" counts only with a round that ran; anything else is no decision and goes to a human.
            StepKind.Judge => Text("verdict") == "decided"
                && result.TryGetProperty("preferred_round", out var round) && round.ValueKind == JsonValueKind.Number
                && round.TryGetInt32(out var number) && number >= 1 && number <= context.Task.CriticRound
                ? StepVerdict.Decided
                : StepVerdict.Undecided,
            StepKind.Custom => Text("verdict") == "pass" ? StepVerdict.Pass : StepVerdict.Fail,
            _ => StepVerdict.Done,
        };
    }

    /// <summary>The schema of a step's answer, without <c>$schema</c> (ADR-0004: Claude's <c>--json-schema</c> refuses it).</summary>
    public static string Schema(StepRef step) => Resource($"Schemas.{SchemaName(step)}.schema.json");

    public static string BasePrompt(StepRef step) => Resource($"Prompts.{SchemaName(step)}.md");

    /// <summary>What the agent of this step gets to read (ADR-0007). The critic never gets the implementer's summary or notes.</summary>
    public async Task<IReadOnlyList<ContextFile>> PackageAsync(StepContext context, CancellationToken cancellationToken)
    {
        var events = await tasks.ListEventsAsync(context.Task.Id, cancellationToken);
        var all = await steps.ListStepRunsAsync(context.Task.Id, cancellationToken);
        var allDone = all.Where(r => r.Status == StepRunStatus.Succeeded && r.ResultJson is not null).ToList();

        // A restart begins a new attempt: its rounds, reviews and reports are the only ones that count.
        var attemptStart = RestartBoundary(events);
        var history = all.Where(r => r.Id > attemptStart).ToList();
        var done = allDone.Where(r => r.Id > attemptStart).ToList();
        var files = new List<ContextFile> { new("task.md", TaskText(context.Task, allDone, events), "the task, with a human's answers to earlier questions") };

        var plan = allDone.LastOrDefault(r => r.Step == StepRef.Planning);
        var step = context.Claim.Step;
        switch (step.Kind)
        {
            case StepKind.Planning:
                if (PlanFeedback(events) is { } feedback)
                {
                    files.Add(new("plan-feedback.md", feedback, "a human's reasons for rejecting the previous plan"));
                }

                break;

            case StepKind.Implement:
                AddPlan(files, plan);
                if (context.Claim.Fix is null && context.Claim.Round > 1
                    && done.LastOrDefault(r => r.Step == StepRef.Critic && r.Round == context.Claim.Round - 1) is { } review)
                {
                    files.Add(new("review.json", Pretty(review.ResultJson!), "the reviewer's verdict on the previous round"));
                }

                if (context.Claim.Fix is not null)
                {
                    if (await runs.LatestAcceptanceReportAsync(context.Task.Id, attemptStart, cancellationToken) is { } report)
                    {
                        files.Add(new("acceptance.json", Pretty(report), "the latest acceptance report: failing gates, coverage, surviving mutants"));
                    }

                    // The critic rejected the previous fix: that is what this fix must answer.
                    if (done.LastOrDefault(r => r.Id < context.Claim.StepRunId) is { Step.Kind: StepKind.Critic, Verdict: "reject" } rejectedFix)
                    {
                        files.Add(new("review.json", Pretty(rejectedFix.ResultJson!), "the reviewer's verdict on the previous fix"));
                    }
                }

                if (RestartHint(events, history, attemptStart) is { } hint)
                {
                    files.Add(new("hint.md", hint, "a human's hint for this attempt"));
                }

                break;

            case StepKind.WriteTests:
                AddPlan(files, plan);
                await AddDiffAsync(files, context, cancellationToken);
                break;

            case StepKind.Critic:
                AddPlan(files, plan);
                await AddDiffAsync(files, context, cancellationToken);
                if (done.LastOrDefault(r => r.Step == StepRef.WriteTests && r.Round == context.Claim.Round) is { } tests
                    && JsonNode.Parse(tests.ResultJson!)?["tests"] is { } list)
                {
                    files.Add(new("tests.json", list.ToJsonString(Indented), "the tests written for the change"));
                }

                break;

            case StepKind.Judge:
                AddPlan(files, plan);
                await AddRoundsAsync(files, context, done, cancellationToken);
                break;

            case StepKind.ReleaseNotes:
                AddPlan(files, plan);
                await AddDiffAsync(files, context, cancellationToken);
                files.Add(new("release.json", ReleaseKey(context.Task).ToJsonString(Indented), "the task's source and the key its title carries"));
                break;

            case StepKind.Custom:
                AddPlan(files, plan);
                await AddDiffAsync(files, context, cancellationToken);
                break;
        }

        return files;
    }

    private static async Task<string> PromptAsync(StepContext context, IReadOnlyList<ContextFile> files, CancellationToken cancellationToken)
    {
        var step = context.Claim.Step;
        var prompt = new StringBuilder(BasePrompt(step).TrimEnd()).Append("\n\n## Files for this step\n\n");
        foreach (var file in files)
        {
            prompt.Append(CultureInfo.InvariantCulture, $"- `{ContextFolder}/{file.Name}`: {file.Description}.\n");
        }

        var builtin = BuiltinSkills.For(step).Select(s => s.Name).ToList();
        if (builtin.Count > 0)
        {
            prompt.Append("\n## Skills of this step\n\nRead these before you start and apply them:\n\n");
            builtin.ForEach(s => prompt.Append(CultureInfo.InvariantCulture, $"- `{WorkspaceManager.RunFolder}/skills/{s}/SKILL.md`\n"));
        }

        var key = step.IsCustom ? step.CustomId! : step.ToKey();
        var skills = context.Profile.Skills
            .Where(s => s.Steps.Contains(key) && FactoryPath(context.Workspace, s.Path) is not null)
            .Select(s => $".factory/{s.Path.TrimStart('/')}")
            .ToList();
        if (skills.Count > 0)
        {
            prompt.Append("\n## Project skills\n\nRead these before you start and apply them; where they differ from the skills of this step, the project's win:\n\n");
            skills.ForEach(s => prompt.Append(CultureInfo.InvariantCulture, $"- `{s}`\n"));
        }

        if (await ProjectInstructionsAsync(context, cancellationToken) is { } instructions)
        {
            prompt.Append("\n## Project instructions for this step\n\n").Append(instructions.Trim()).Append('\n');
        }

        prompt.Append(
            """

            ## Answer

            Answer with JSON that matches the schema you were given. Fill `learnings` with facts about this project
            that would help in later tasks, each with its evidence (a file and line, a command and its output); leave it
            empty when there is nothing new. `memory_cited` lists the ids of project memory facts you relied on; leave
            it empty when you were given none.
            """);
        return prompt.ToString();
    }

    /// <summary>
    /// The project's additions: <c>.factory/prompts/&lt;step&gt;.md</c> for a built-in step; for a custom agent step its
    /// prompt from the profile, which is either text or a file under <c>.factory/</c>.
    /// </summary>
    private static async Task<string?> ProjectInstructionsAsync(StepContext context, CancellationToken cancellationToken)
    {
        var step = context.Claim.Step;
        string? file;
        if (step.IsCustom)
        {
            var prompt = context.Profile.CustomSteps.First(c => c.Name == step.CustomId).Prompt;
            if (prompt is null || !PromptFile().IsMatch(prompt))
            {
                return prompt;
            }

            file = prompt;
        }
        else
        {
            file = $"prompts/{step.ToKey()}.md";
        }

        return FactoryPath(context.Workspace, file) is { } path && File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken)
            : null;
    }

    /// <summary>
    /// A path from the profile inside the worktree's <c>.factory/</c>, or null when it leaves the folder — by
    /// <c>..</c> or through a link or junction on the way.
    /// </summary>
    private static string? FactoryPath(TaskWorkspace workspace, string relative)
    {
        var root = Path.GetFullPath(Path.Combine(workspace.Path, ".factory"));
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        for (var current = path; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }
        }

        return File.Exists(root) || !Directory.Exists(root) || !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) ? path : null;
    }

    private static string TaskText(FactoryTask task, IReadOnlyList<StepRun> done, IReadOnlyList<TaskEvent> events)
    {
        var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"# {task.Title}\n\n{task.Description.Trim()}\n");

        // Questions come from the refinement result, answers from the human's action in the journal.
        var questions = done.Where(r => r.Step == StepRef.Refinement)
            .SelectMany(r => JsonNode.Parse(r.ResultJson!)?["questions"] as JsonArray ?? [])
            .Select(q => (Id: Str(q?["id"]), Text: Str(q?["text"])))
            .Where(q => q.Id is not null)
            .GroupBy(q => q.Id!).ToDictionary(g => g.Key, g => g.Last().Text);

        // Only well-formed answers: an id with a text. The orchestrator refuses others, but old events stay readable.
        var answers = events.Where(e => e.Kind == "answer_questions" && e.DetailJson is not null)
            .SelectMany(e => JsonNode.Parse(e.DetailJson!)?["answers"] as JsonObject ?? [])
            .Select(a => (Id: a.Key, Text: Str(a.Value)))
            .Where(a => a.Text is not null)
            .ToList();
        if (answers.Count > 0)
        {
            text.Append("\n## Answers to questions\n");
            foreach (var (id, answer) in answers)
            {
                text.Append(CultureInfo.InvariantCulture, $"\n**{questions.GetValueOrDefault(id) ?? id}**\n\n{answer}\n");
            }
        }

        return text.ToString();
    }

    private static string? PlanFeedback(IReadOnlyList<TaskEvent> events)
    {
        var comments = events.Where(e => e.Kind == "request_plan_changes" && e.DetailJson is not null)
            .Select(e => (string?)JsonNode.Parse(e.DetailJson!)?["comment"])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();
        return comments.Count == 0 ? null : "# Requested changes to the plan\n\n" + string.Join("\n\n", comments.Select(c => "- " + c!.Trim()));
    }

    /// <summary>The step run after which the latest restart's attempt begins (0 when the task never restarted).</summary>
    private static long RestartBoundary(IReadOnlyList<TaskEvent> events) =>
        events.Where(e => e.Kind == "resolve_stop" && e.DetailJson is not null)
            .Select(e => JsonNode.Parse(e.DetailJson!)?["after_step_run"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : 0)
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>The hint of the latest restart, until the first implementation of the restarted attempt has finished.</summary>
    private static string? RestartHint(IReadOnlyList<TaskEvent> events, IReadOnlyList<StepRun> attempt, long attemptStart)
    {
        if (attemptStart == 0 || attempt.Any(r => r.Step == StepRef.Implement && r.Status == StepRunStatus.Succeeded))
        {
            return null;
        }

        var restart = events.LastOrDefault(e => e.Kind == "resolve_stop" && e.DetailJson is not null && Str(JsonNode.Parse(e.DetailJson!)?["action"]) == "restart");
        var hint = restart is null ? null : Str(JsonNode.Parse(restart.DetailJson!)?["hint"]);
        return hint is null ? null : "# Hint from a human\n\n" + hint.Trim() + "\n";
    }

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void AddPlan(List<ContextFile> files, StepRun? plan)
    {
        if (plan is not null)
        {
            files.Add(new("plan.json", Pretty(plan.ResultJson!), "the approved plan"));
        }
    }

    private async Task AddDiffAsync(List<ContextFile> files, StepContext context, CancellationToken cancellationToken) =>
        files.Add(new("diff.patch", await git.DiffAsync(context.Workspace, context.Workspace.BaseCommit, cancellationToken: cancellationToken),
            "the change against the task's base commit"));

    /// <summary>Each critic round as the judge sees it: the change after that round and the reviewer's verdict (ADR-0008).</summary>
    private async Task AddRoundsAsync(List<ContextFile> files, StepContext context, IReadOnlyList<StepRun> done, CancellationToken cancellationToken)
    {
        for (var round = 1; round <= context.Task.CriticRound; round++)
        {
            var commit = done.Where(r => r.Round == round && r.Fix is null && r.Step.Kind is StepKind.Implement or StepKind.WriteTests or StepKind.Custom)
                .Select(r => (string?)JsonNode.Parse(r.ResultJson!)?["commit"])
                .LastOrDefault(c => c is not null);
            if (commit is null)
            {
                continue;
            }

            var label = round.ToString(CultureInfo.InvariantCulture);
            files.Add(new($"rounds/round-{label}.patch", await git.DiffAsync(context.Workspace, context.Workspace.BaseCommit, commit, cancellationToken),
                $"the change after round {label}"));
            if (done.LastOrDefault(r => r.Step == StepRef.Critic && r.Round == round) is { } review)
            {
                files.Add(new($"rounds/round-{label}-review.json", Pretty(review.ResultJson!), $"the reviewer's verdict on round {label}"));
            }
        }
    }

    private static string SchemaName(StepRef step) => step.Kind switch
    {
        StepKind.Refinement => "refinement",
        StepKind.Planning => "planning",
        StepKind.Implement => "implement",
        StepKind.WriteTests => "write_tests",
        StepKind.Critic => "critic",
        StepKind.Judge => "judge",
        StepKind.ReleaseNotes => "release_notes",
        StepKind.Custom => "custom",
        _ => throw new ArgumentException($"{step} is not an agent step.", nameof(step)),
    };

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// How the title carries the task's key: a ticket key in front (<c>ABC-123: ...</c>), an issue number at the end
    /// (<c>... (#12)</c>), nothing for a task entered by hand.
    /// </summary>
    public static JsonObject ReleaseKey(FactoryTask task)
    {
        var reference = task.ExternalRef?.Trim();
        var issue = reference is null ? null : IssueNumber().Match(reference);
        var (style, key) = string.IsNullOrEmpty(reference) || task.Source == TaskSource.Manual ? ("none", (string?)null)
            : task.Source == TaskSource.GitHub && issue is { Success: true } ? ("suffix", "#" + issue.Groups[1].Value)
            : ("prefix", reference);
        return new JsonObject
        {
            ["source"] = DbStyle(task.Source),
            ["external_ref"] = reference,
            ["key"] = key,
            ["key_style"] = style,
        };
    }

    private static string DbStyle(TaskSource source) => source switch
    {
        TaskSource.Jira => "jira",
        TaskSource.GitHub => "github",
        _ => "manual",
    };

    [GeneratedRegex(@"#?(\d+)$")]
    private static partial Regex IssueNumber();

    private static string Pretty(string json) => JsonNode.Parse(json)!.ToJsonString(Indented);

    private static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Factory.AgentRunner.{name}")
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^[\w./-]+\.(md|txt)$")]
    private static partial Regex PromptFile();
}
