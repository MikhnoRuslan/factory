using Factory.Data;
using Factory.Domain;
using Factory.Domain.Pipeline;
using Factory.Domain.Profiles;

namespace Factory.Scm.Intake;

/// <summary>What one pass of an intake did: tasks created, issues whose labels it changed.</summary>
public sealed record IntakePass(int Created, int Labelled)
{
    public static IntakePass None { get; } = new(0, 0);

    public static IntakePass operator +(IntakePass a, IntakePass b) => new(a.Created + b.Created, a.Labelled + b.Labelled);
}

/// <summary>
/// What an issue shows of its task, Jira and GitHub alike (T-012, T-013): a state and the one result label that goes
/// with it. The labels are all the factory writes into an issue; what a person has to answer is in the Inbox.
/// </summary>
public sealed record IssueShown(string State, string? Label)
{
    public const string Running = "running";
    public const string Question = "question";
    public const string Blocked = "blocked";
    public const string Failed = "failed";
    public const string Done = "done";
    public const string Cancelled = "cancelled";

    /// <summary>
    /// <c>question</c> while the task waits for answers or a plan approval, <c>blocked</c> on a STOP a person can
    /// resolve by saying more (the critic or the judge found nothing to take), <c>failed</c> on any other STOP or a
    /// stopped task, <c>done</c> once the pull request or the branch is out; no result label while it runs or after it
    /// was cancelled.
    /// </summary>
    public static IssueShown Of(FactoryTask task, IssueLabelNames names) => task switch
    {
        { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Answers or WaitingKind.PlanApproval } => new(Question, names.Question),
        { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Stop, StopCode: StopCode.CriticRejected or StopCode.JudgeUndecided } =>
            new(Blocked, names.Blocked),
        { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.Stop } => new(Failed, names.Failed),
        { Status: FactoryTaskStatus.Done } or { Status: FactoryTaskStatus.WaitingHuman, WaitingKind: WaitingKind.PrReview } => new(Done, names.Done),
        { Status: FactoryTaskStatus.Stopped } => new(Failed, names.Failed),
        { Status: FactoryTaskStatus.Cancelled } => new(Cancelled, null),
        _ => new(Running, null),
    };

    /// <summary>Whether the issue already shows this.</summary>
    public bool IsShownBy(IssueLabelState? before) => before is not null && before.State == State && before.Label == Label;

    /// <summary>
    /// Whether the labels must change: the issue never got a record, or another label goes on it. A state that changes
    /// without its label (a running task that was cancelled) only updates the record.
    /// </summary>
    public bool NeedsLabelEdit(IssueLabelState? before) => before is null || before.Label != Label;

    /// <summary>
    /// The label edit that brings an issue to this: the result labels of the profile come off, and the one the issue
    /// got last time too, should the profile have renamed it since.
    /// </summary>
    public (IReadOnlyCollection<string> Add, IReadOnlyCollection<string> Remove) LabelEdit(IssueLabelState? before, IssueLabelNames names) =>
        (Label is null ? [] : [Label], before?.Label is { } old ? [.. names.ResultLabels, old] : [.. names.ResultLabels]);

    public IssueLabelState Record(FactoryTask task) => new(State, Label, task.UpdatedAt);
}
