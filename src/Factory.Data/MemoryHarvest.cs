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
public static class MemoryHarvest
{
    private static readonly HashSet<string> TestGates = new(StringComparer.Ordinal) { "unit", "integration", "property" };

    /// <summary>At most this many tests per kind from one report: a broken base branch is one problem, not fifty facts.</summary>
    private const int MaxTests = 5;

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
