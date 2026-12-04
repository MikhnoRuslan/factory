using System.Globalization;
using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Domain.Pipeline;

namespace Factory.Data;

/// <summary>
/// The candidates a finished task brings without a model (ADR-0018): the humans' answers to Refinement and their STOP
/// decisions (the human is the evidence), and from the last acceptance report the tests that failed on the base commit
/// already or passed only on a retry (the report is the evidence). The curator still words and files them.
/// </summary>
/// <remarks>
/// A STOP decision over rounds also calibrates the reviewer (T-038): a human who took round N overruled the high
/// remarks against it, each a candidate pitfall ("here this is not a defect, because ..."); a human who rejected every
/// round and restarted agreed with the high remarks on the last one, each a candidate convention. Both go to the critic
/// and the judge, whose memory is conventions and pitfalls (<see cref="MemoryPackages"/>).
/// </remarks>
public static class MemoryHarvest
{
    private static readonly HashSet<string> TestGates = new(StringComparer.Ordinal) { "unit", "integration", "property" };

    /// <summary>At most this many tests per kind from one report: a broken base branch is one problem, not fifty facts.</summary>
    private const int MaxTests = 5;

    /// <summary>At most this many remarks from one STOP decision.</summary>
    private const int MaxRemarks = 5;

    /// <summary>The area of the facts about the reviewer's remarks.</summary>
    public const string ReviewArea = "Review";

    public static IReadOnlyList<NewCandidate> Candidates(
        FactoryTask task, IReadOnlyList<TaskEvent> events, IReadOnlyList<StepRun> runs, IReadOnlyList<AcceptanceReportRow> reports)
    {
        var candidates = new List<NewCandidate>();
        foreach (var e in events)
        {
            var detail = e.DetailJson is null ? null : JsonNode.Parse(e.DetailJson) as JsonObject;
            if (detail is null)
            {
                continue;
            }

            switch (e.Kind)
            {
                case "answer_questions":
                    candidates.AddRange(Answers(task, e, detail, runs));
                    break;

                case "resolve_stop" when Str(detail, "action") == "restart" && Str(detail, "hint") is { Length: > 0 } hint:
                    candidates.Add(new NewCandidate(
                        new FactSource(FactSourceKind.HumanDecision, task.Id), FactType.Decision, "Decisions",
                        $"After the task \"{task.Title}\" stopped, a human restarted it with this direction: {hint}",
                        [], [new Evidence(EvidenceKind.Human, $"STOP decision in task {task.Id}", hint)]));
                    break;
            }

            if (RoundDecisions.Of(e, events, runs) is { } decided)
            {
                candidates.AddRange(Review(task, decided));
            }
        }

        if (reports.Count > 0)
        {
            candidates.AddRange(Acceptance(task, reports[^1]));
        }

        return candidates;
    }

    private static IEnumerable<NewCandidate> Answers(FactoryTask task, TaskEvent e, JsonObject detail, IReadOnlyList<StepRun> runs)
    {
        if (detail["answers"] is not JsonObject answers)
        {
            yield break;
        }

        // The questions are the ones of the Refinement run the human answered: named by the action, or the last one before it.
        var refinement = detail["step_run_id"] is JsonValue seen && seen.TryGetValue<long>(out var runId)
            ? runs.FirstOrDefault(r => r.Id == runId)
            : runs.LastOrDefault(r => r.Step == StepRef.Refinement && r.ResultJson is not null && r.CreatedAt <= e.At);
        // An id the agent repeated keeps its first question.
        var questions = ((refinement?.ResultJson is { } result ? JsonNode.Parse(result) : null)?["questions"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(q => Str(q, "id") is not null && Str(q, "text") is not null)
            .DistinctBy(q => Str(q, "id")!, StringComparer.Ordinal)
            .ToDictionary(q => Str(q, "id")!, q => Str(q, "text")!, StringComparer.Ordinal);

        foreach (var (id, value) in answers)
        {
            if (value is not JsonValue answerValue || !answerValue.TryGetValue<string>(out var answer) || string.IsNullOrWhiteSpace(answer))
            {
                continue;
            }

            answer = answer.Trim();
            var question = questions.GetValueOrDefault(id)?.Trim().TrimEnd('?');
            yield return new NewCandidate(
                new FactSource(FactSourceKind.HumanAnswer, task.Id), FactType.Decision, "Answers",
                question is null ? answer : $"{question}: {answer}",
                [], [new Evidence(EvidenceKind.Human, $"answer in task {task.Id}", answer)]);
        }
    }

    /// <summary>
    /// A human's decision over rounds calibrates the reviewer (T-038). Each high remark against a round the human took
    /// did not hold here: a pitfall. Each high remark on the last round, when the human rejected every round, held: a
    /// convention. The candidate is narrow: the remark with its file, which becomes the fact's scope, and the human's
    /// reason when given.
    /// </summary>
    private static IEnumerable<NewCandidate> Review(FactoryTask task, RoundDecision decided)
    {
        var round = decided.Round.ToString(CultureInfo.InvariantCulture);
        var source = new FactSource(FactSourceKind.HumanDecision, task.Id, StepKind.Critic);
        foreach (var remark in RoundDecisions.HighRemarks(decided.Review).Take(MaxRemarks))
        {
            if (decided.Overruled)
            {
                var text = $"The reviewer rejected round {round} of the task \"{task.Title}\" with a high remark, and a human took that round anyway, so in this project it was not a defect: {Quoted(remark)}."
                    + (decided.Reason is null ? " The human gave no reason." : $" The human's reason: {decided.Reason}");
                yield return new NewCandidate(source, FactType.Pitfall, ReviewArea, text, Scope(remark),
                    [new Evidence(EvidenceKind.Human, $"STOP decision in task {task.Id}: took round {round}", decided.Reason ?? Str(remark, "text"))]);
            }
            else
            {
                var text = $"A human rejected every round of the task \"{task.Title}\" and restarted it, agreeing with the reviewer's high remark on round {round}: {Quoted(remark)}.";
                yield return new NewCandidate(source, FactType.Convention, ReviewArea, text, Scope(remark),
                    [new Evidence(EvidenceKind.Human, $"STOP decision in task {task.Id}: restart", decided.Reason ?? Str(remark, "text"))]);
            }
        }
    }

    private static string Quoted(JsonObject remark)
    {
        var where = Str(remark, "file") is { } file
            ? remark["line"] is JsonValue line && line.TryGetValue<int>(out var number) ? $" (`{file}:{number}`)" : $" (`{file}`)"
            : "";
        return $"\"{Str(remark, "text")}\"{where}";
    }

    /// <summary>The remark's file as the fact's scope: the fact is given to reviews of changes to that file.</summary>
    private static IReadOnlyList<string> Scope(JsonObject remark) =>
        Str(remark, "file") is { } file && ScopeGlob.Normalize(file) is { Length: > 0 } path ? [path] : [];

    private static IEnumerable<NewCandidate> Acceptance(FactoryTask task, AcceptanceReportRow report)
    {
        var gates = (JsonNode.Parse(report.ReportJson)?["gates"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(g => Str(g, "kind") is { } kind && TestGates.Contains(kind));
        foreach (var gate in gates)
        {
            var kind = Str(gate, "kind")!;
            var where = string.Create(CultureInfo.InvariantCulture, $"acceptance report of task {task.Id}, iteration {report.Iteration}, {kind} tests");
            foreach (var test in Tests(gate, "known_failures").Where(IsTestName))
            {
                yield return new NewCandidate(
                    new FactSource(FactSourceKind.Acceptance, task.Id), FactType.Pitfall, "Tests",
                    $"The {kind} test `{test}` already fails on the base branch, without any change of a task.",
                    [], [new Evidence(EvidenceKind.Log, where, test)]);
            }

            foreach (var test in Tests(gate, "flaky").Where(IsTestName))
            {
                yield return new NewCandidate(
                    new FactSource(FactSourceKind.Acceptance, task.Id), FactType.FlakyTest, "Tests",
                    $"The {kind} test `{test}` is flaky: it failed and then passed on a retry of the same commit.",
                    [], [new Evidence(EvidenceKind.Log, where, test)]);
            }
        }
    }

    /// <summary>A marker such as "(command failed)" stands for no test in particular.</summary>
    private static bool IsTestName(string test) => !(test.StartsWith('(') && test.EndsWith(')'));

    private static IEnumerable<string> Tests(JsonObject gate, string name) =>
        (gate[name] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : null)
            .OfType<string>()
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxTests);

    private static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
