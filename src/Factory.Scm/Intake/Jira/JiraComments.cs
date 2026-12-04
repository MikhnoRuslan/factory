using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;

namespace Factory.Scm.Intake.Jira;

/// <summary>
/// The comments the factory writes on a Jira issue (T-013), as ADF documents. Each ends with a small code-marked tag
/// <c>dark-factory:&lt;kind&gt;:&lt;key&gt;</c>: ADF has no invisible comment like GitHub's HTML one, and the tag is how
/// the factory tells its own comments from people's replies and finds a question comment again after a restart.
/// </summary>
public static partial class JiraComments
{
    public const string TagPrefix = "dark-factory:";

    /// <summary>
    /// A comment the factory wrote: its last line is the tag alone. A person who quotes a factory comment quotes the tag
    /// after <c>&gt;</c>, or adds text after it, so the reply still counts.
    /// </summary>
    public static bool IsFactoryComment(string text) => TagLine().IsMatch(text.TrimEnd());

    /// <summary>The factory's comment with exactly this tag.</summary>
    public static bool HasTag(string text, string tag) => IsFactoryComment(text) && text.TrimEnd().EndsWith("`" + tag + "`", StringComparison.Ordinal);

    /// <summary>The tag of the question comment of one Refinement run: an opaque key, nothing of the factory's records.</summary>
    public static string QuestionsTag(long stepRunId) => Tag("questions", "questions:" + stepRunId.ToString(CultureInfo.InvariantCulture));

    public static JsonObject Questions(long stepRunId, IReadOnlyList<Question> questions, JiraIntakeNames names, string? taskUrl)
    {
        var blocks = new List<JsonObject>
        {
            Adf.Paragraph(questions.Count == 1
                ? "Before work on this issue starts, one question needs an answer:"
                : "Before work on this issue starts, a few questions need answers:"),
            Adf.OrderedList(questions.Select(q => q.Text.Trim())),
        };
        if (questions.Count == 1)
        {
            blocks.Add(Paragraph(
                Adf.Text("Reply with the answer in one comment, then add the label "), Adf.Code(names.Trigger),
                Adf.Text(" again to hand the issue back to the factory.")));
        }
        else
        {
            blocks.Add(Paragraph(
                Adf.Text("Reply in one comment as a numbered list, one item per question in the same order, then add the label "),
                Adf.Code(names.Trigger), Adf.Text(" again to hand the issue back to the factory.")));
        }

        return Document(blocks, taskUrl, QuestionsTag(stepRunId), "You can also answer in the factory: ");
    }

    public static JsonObject AnswersUnreadable(int questionCount, JiraIntakeNames names, string? taskUrl) => Document(
        [Paragraph(
            Adf.Text(questionCount == 1
                ? "The factory found no answer after its question. Reply with the answer in one comment, then add the label "
                : "The factory could not match a reply after its questions to them. Reply in one comment as a numbered list with exactly one item per question, then add the label "),
            Adf.Code(names.Trigger), Adf.Text(" again."))],
        taskUrl, Tag("notice", "answers"), "Or answer in the factory: ");

    public static JsonObject PlanApproval(JiraIntakeNames names, string? taskUrl) => Document(
        [Paragraph(
            Adf.Text("The plan for this issue waits for approval. To approve it, add the label "), Adf.Code(names.Trigger),
            Adf.Text(" again. To ask for changes, describe them in a comment first, then add "), Adf.Code(names.Trigger), Adf.Text(" again."))],
        taskUrl, Tag("plan", "plan"), "The plan is in the factory: ");

    /// <summary>A STOP the task waits on: the person comments what to change, or rewrites the issue, and hands it back.</summary>
    public static JsonObject Stopped(StopCode? code, bool blocked, JiraIntakeNames names, string? taskUrl) => Document(
        [
            Adf.Paragraph((blocked ? "The factory cannot go on with this issue as written: " : "The task failed: ") + Reason(code) + "."),
            Paragraph(
                Adf.Text("To continue the same task, say in a comment what to change, or rewrite or split the issue, then add the label "),
                Adf.Code(names.Trigger), Adf.Text(" again.")),
        ],
        taskUrl, Tag(blocked ? "blocked" : "failed", "stop"), "Details in the factory: ");

    /// <summary>A task that ended without a result: adding the trigger label again starts a new attempt.</summary>
    public static JsonObject Ended(StopCode? code, bool cancelled, JiraIntakeNames names, string? taskUrl) => Document(
        [
            Adf.Paragraph(cancelled ? "The task was cancelled in the factory." : "The task failed: " + Reason(code) + "."),
            Paragraph(Adf.Text("Adding the label "), Adf.Code(names.Trigger), Adf.Text(" again starts a new attempt.")),
        ],
        taskUrl, Tag(cancelled ? "cancelled" : "failed", "ended"), "Details in the factory: ");

    public static JsonObject Done(string? pullRequestUrl, string? branch, bool merged, string? taskUrl) => Document(
        [pullRequestUrl is not null
            ? Paragraph(Adf.Text(merged ? "The work on this issue is merged: " : "The work on this issue is ready for review: "), Adf.Link(pullRequestUrl, pullRequestUrl))
            : Paragraph(Adf.Text("The work on this issue is ready on the branch "), Adf.Code(branch ?? "(unknown)"), Adf.Text("."))],
        taskUrl, Tag("done", "done"), "Task in the factory: ");

    /// <summary>The trigger label came back on an issue whose task is done.</summary>
    public static JsonObject AlreadyDone(string? pullRequestUrl, string? branch, string? taskUrl) => Document(
        [pullRequestUrl is not null
            ? Paragraph(Adf.Text("The task of this issue is already done: "), Adf.Link(pullRequestUrl, pullRequestUrl))
            : Paragraph(Adf.Text("The task of this issue is already done on the branch "), Adf.Code(branch ?? "(unknown)"), Adf.Text("."))],
        taskUrl, Tag("notice", "done"), "Task in the factory: ");

    /// <summary>The trigger label came back on a stopped task with nothing new to go on.</summary>
    public static JsonObject NeedsHint(JiraIntakeNames names, string? taskUrl) => Document(
        [Paragraph(
            Adf.Text("The factory needs to know what to change before it tries again: say it in a comment, or rewrite the issue, then add the label "),
            Adf.Code(names.Trigger), Adf.Text(" again."))],
        taskUrl, Tag("notice", "hint"), "Or decide in the factory: ");

    private static string Reason(StopCode? code) => code switch
    {
        StopCode.CriticRejected => "the reviewing agent rejected every attempt",
        StopCode.JudgeUndecided => "no attempt was good enough to choose",
        StopCode.FixesExhausted => "the acceptance checks still fail after the last fix attempt",
        StopCode.CustomStepFailed => "a step of the project's pipeline failed",
        StopCode.StepFailed => "a step failed more times than allowed",
        _ => "the factory stopped it",
    };

    private static JsonObject Document(IEnumerable<JsonObject> blocks, string? taskUrl, string tag, string linkLead)
    {
        var all = blocks.ToList();
        if (taskUrl is not null)
        {
            all.Add(Paragraph(Adf.Text(linkLead), Adf.Link(taskUrl, taskUrl)));
        }

        all.Add(Paragraph(Adf.Code(tag)));
        return Adf.Doc([.. all]);
    }

    private static JsonObject Paragraph(params JsonObject[] inline) => Adf.Paragraph(inline);

    [GeneratedRegex(@"(?:^|\n)`dark-factory:[a-z]+:[0-9a-f]{12}`$")]
    private static partial Regex TagLine();

    private static string Tag(string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return $"{TagPrefix}{kind}:{Convert.ToHexStringLower(hash)[..12]}";
    }
}
