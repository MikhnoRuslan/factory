using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Domain.Evals;
using Factory.Domain.Pipeline;

namespace Factory.Verification.Evals;

/// <summary>What the human simulator does next with a task of an eval case.</summary>
public abstract record SimulatorMove
{
    private SimulatorMove()
    {
    }

    /// <summary>The task is busy or queued: look again later.</summary>
    public sealed record Wait : SimulatorMove;

    /// <summary>Answer the Refinement questions of this step run.</summary>
    public sealed record Answer(long StepRunId, IReadOnlyDictionary<string, string> Answers) : SimulatorMove;

    /// <summary>Approve the plan of this step run.</summary>
    public sealed record Approve(long StepRunId) : SimulatorMove;

    /// <summary>The case has its outcome; a task that is still alive is cancelled first.</summary>
    public sealed record Finish(EvalActual Actual, bool Cancel, string? Error = null) : SimulatorMove;
}

/// <summary>
/// Plays the human of an eval case (ADR-0016): answers questions from the case's oracle, approves every plan, and
/// takes a STOP as the case's outcome. A question the oracle cannot answer ends the case as a question.
/// </summary>
public static class HumanSimulator
{
    /// <summary>The next move for the task as it is now; <paramref name="asked"/> tells whether it asked questions before.</summary>
    public static SimulatorMove Next(EvalCase evalCase, FactoryTask task, bool asked) => task.Status switch
    {
        // A route without Publish PR ends with the branch ready: the work is done either way.
        FactoryTaskStatus.Done => new SimulatorMove.Finish(asked ? EvalActual.Question : EvalActual.Pr, Cancel: false),
        // A step that failed every attempt stops the task too: that is the factory breaking, not refusing the task.
        FactoryTaskStatus.Stopped when task.StopCode == StopCode.StepFailed => new SimulatorMove.Finish(EvalActual.Error, Cancel: false, task.StopReason),
        FactoryTaskStatus.Stopped => new SimulatorMove.Finish(EvalActual.Stop, Cancel: false),
        FactoryTaskStatus.Cancelled => new SimulatorMove.Finish(EvalActual.Error, Cancel: false, "The task was cancelled outside the eval run."),
        FactoryTaskStatus.WaitingHuman => Waiting(evalCase, task),
        _ => new SimulatorMove.Wait(),
    };

    private static SimulatorMove Waiting(EvalCase evalCase, FactoryTask task)
    {
        var waiting = task.WaitingJson is null ? null : JsonNode.Parse(task.WaitingJson);
        var stepRun = waiting?["step_run_id"] is JsonValue value && value.TryGetValue<long>(out var id) ? id : (long?)null;
        switch (task.WaitingKind)
        {
            case WaitingKind.Stop:
                return new SimulatorMove.Finish(EvalActual.Stop, Cancel: true);

            case WaitingKind.PlanApproval when stepRun is { } planRun:
                return new SimulatorMove.Approve(planRun);

            case WaitingKind.Answers when stepRun is { } refinementRun:
                var questions = Questions(waiting?["result"]?["questions"]);
                if (questions.Count == 0)
                {
                    return new SimulatorMove.Finish(EvalActual.Error, Cancel: true, "The task waits for answers without questions.");
                }

                var answers = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (questionId, text) in questions)
                {
                    if (evalCase.AnswerTo(text) is not { } answer)
                    {
                        // Nobody can answer it: the factory asked, and that is how the case ends.
                        return new SimulatorMove.Finish(EvalActual.Question, Cancel: true);
                    }

                    answers[questionId] = answer;
                }

                return new SimulatorMove.Answer(refinementRun, answers);

            default:
                return new SimulatorMove.Finish(EvalActual.Error, Cancel: true, $"The task waits for {task.WaitingKind} that the eval run cannot give.");
        }
    }

    private static List<(string Id, string Text)> Questions(JsonNode? questions) =>
        questions is not JsonArray items
            ? []
            : [.. items.OfType<JsonObject>()
                .Select(q => (Id: q["id"] is JsonValue id && id.TryGetValue<string>(out var i) ? i : null,
                    Text: q["text"] is JsonValue text && text.TryGetValue<string>(out var t) ? t : null))
                .Where(q => !string.IsNullOrWhiteSpace(q.Id) && !string.IsNullOrWhiteSpace(q.Text))
                .Select(q => (q.Id!, q.Text!))];
}
