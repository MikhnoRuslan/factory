using System.Text.Json.Nodes;

namespace Factory.Api.Api;

// The Factory API contract (T-021): the shapes of src/Factory.Web/src/api/types.ts. Ids are strings on the wire (the
// database ids), times are Unix milliseconds, enum values are snake_case.

public sealed record ProjectDto(
    string Id, string Name, string Color, string Scm, string MergePolicy, int MaxParallel, string RepoUrl, string DefaultBranch);

public sealed record RepositoryInfoDto(
    string RepoUrl, string Scm, string Name, string DefaultBranch, IReadOnlyList<string> Branches, bool HasFactoryProfile, bool HasAgentsMd);

public sealed record NewProjectInput(
    string RepoUrl, string Name, string Color, string DefaultBranch, string ProfileSource, string MergePolicy, int MaxParallel);

public sealed record QueueReasonDto(string Code, int? Running = null, int? Capacity = null);

/// <summary><c>FilesVersion</c>: the version of the project's stored files the step worked with (T-036); absent for the repository's.</summary>
public sealed record StepRunDto(
    string Id, string Kind, string Name, string Executor, string? Model, string State, int? Round, int? Fix,
    long? StartedAt, long? FinishedAt, long Tokens, string? Verdict, int? FilesVersion = null);

public sealed record QuestionDto(string Id, string Text, string? Answer = null);

public sealed record RemarkDto(string Severity, string Text, string? File = null, int? Line = null);

public sealed record CriticVerdictDto(string Verdict, IReadOnlyList<RemarkDto> Remarks);

public sealed record RoundSummaryDto(int Round, string Commit, int Added, int Removed, string Diff, CriticVerdictDto Critic);

public sealed record JudgeDto(string Verdict, string Rationale, int? PreferredRound);

public sealed record DecisionContextDto(string Reason, IReadOnlyList<RoundSummaryDto> Rounds, JudgeDto Judge);

/// <summary>
/// <c>plan</c> is the planning step's result as the UI reads it (summary, steps, files, risks, rationale, sources,
/// drafts). <c>stepId</c> is the step run that asked: answers and plan decisions send it back.
/// </summary>
public sealed record WaitingInfoDto(
    string Kind, long Since, string Summary, IReadOnlyList<QuestionDto>? Questions = null, JsonObject? Plan = null, DecisionContextDto? Decision = null,
    string? StepId = null);

public sealed record TaskDto(
    string Id, string Title, string Description, string ProjectId, string Source, string Status, long CreatedAt, long UpdatedAt,
    int CriticRound, int FixCount, IReadOnlyList<StepRunDto> Steps, WaitingInfoDto? Waiting, QueueReasonDto? QueueReason,
    string? Outcome, string? StopReason, string? PrUrl, string? ExternalRef, string? StopCode = null, string? Branch = null, RiskDto? Risk = null);

/// <summary>The risk of a task's change (T-041): its level, size tier, counts and what set it; null before code was written.</summary>
public sealed record RiskDto(string Level, string Size, int Lines, int Files, IReadOnlyList<RiskReasonDto> Reasons);

/// <param name="Code">migration, deleted_file, ci, auth, money, installer, dependencies, config, public_api, project_rule, many_files, many_lines, security_decision.</param>
/// <param name="Rule">The project's glob of a project_rule; the finding's category of a security_decision.</param>
public sealed record RiskReasonDto(string Code, string Level, string? Path, string? Rule);

public sealed record LogLineDto(long Id, long At, string StepId, string Kind, string Text);

public sealed record GateDto(
    string Kind, string Name, string Group, string Status, double DurationSec, string Detail, IReadOnlyList<FindingDto>? Findings = null);

/// <summary>
/// A security finding; <c>Known</c> ones were there before the change and do not block. <c>NeedsDecision</c>: the
/// security review left it to a person (T-037); it does not block, and the pull request waits for a person (T-041).
/// </summary>
public sealed record FindingDto(
    string Rule, string Severity, string Message, string? File, int? Line, string? Package, bool Blocking, bool Known, bool NeedsDecision = false);

public sealed record EscapedMutantDto(string File, int Line, string Mutator, string Replacement);

public sealed record AcceptanceReportDto(
    string TaskId, int Iteration, IReadOnlyList<GateDto> Gates, double NewLineCoverage, double MutationScore, IReadOnlyList<EscapedMutantDto> EscapedMutants);

public sealed record ClaudeLimitsDto(double FiveHour, double SevenDay, string Status);

/// <param name="FiveHour">Null (left out of the JSON) until a Codex session has reported its windows (read from its session file).</param>
public sealed record CodexLimitsDto(double? FiveHour, double? SevenDay, string Status, long TokensToday);

public sealed record LimitsDto(ClaudeLimitsDto Claude, CodexLimitsDto Codex);

/// <param name="Branch">The name of a new branch for the task (T-047); none gives it <c>factory/&lt;task&gt;</c>.</param>
public sealed record NewTaskInput(string ProjectId, string Title, string Description, string? Branch = null);

public sealed record AnswersInput(IReadOnlyDictionary<string, string>? Answers, string? StepId = null);

public sealed record CommentInput(string? Comment, string? StepId = null);

/// <summary>The step whose result the human decided on (<c>WaitingInfo.stepId</c>); optional.</summary>
public sealed record SeenStepInput(string? StepId);

/// <summary>
/// <c>take_round</c> with <c>round</c>, <c>restart</c> with <c>hint</c>, or <c>cancel</c>. <c>reason</c> is why a round
/// was taken over the reviewer, optional and one line (T-038): project memory learns from it.
/// </summary>
public sealed record StopActionInput(string Action, int? Round = null, string? Hint = null, string? Reason = null);

/// <summary>
/// The reviewer over the last <c>Days</c> (T-038, UI: <c>ReviewMetrics</c>): tasks the critic reviewed, those that stopped
/// or went back to Planning over rounds, high remarks humans decided on in STOPs over rounds and how many of them they
/// overruled, critic rounds per task and until the first accept (null without data).
/// </summary>
public sealed record ReviewMetricsDto(
    int Days, int Tasks, int RoundStops, int Replanned, int HighDecided, int HighOverruled, double? RoundsPerTask, double? RoundsToAccept);

public sealed record ValidationErrorDto(string Path, string Code, IReadOnlyDictionary<string, object>? Params = null);

/// <summary>What the live hub sends: the <see cref="Type"/> of the UI's <c>LiveEvent</c> and its fields.</summary>
public sealed record LiveEventDto(string Type, string? TaskId = null, LogLineDto? Line = null, string? ProjectId = null, string? RunId = null);
