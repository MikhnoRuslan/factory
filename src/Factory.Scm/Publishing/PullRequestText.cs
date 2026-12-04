using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Domain;
using Factory.Domain.Risk;

namespace Factory.Scm.Publishing;

/// <summary>The pull request a task opens: its title, its description and the message of the commit a merge creates.</summary>
public sealed record PullRequestText(string Title, string Body, MergeCommit Commit);

/// <summary>
/// How the change was made and checked, for the reviewer who merges it (T-041): its risk and why, what was tested,
/// and the decisions people took on the task.
/// </summary>
/// <param name="MergeHeld">The profile asked for auto-merge, but the change's risk leaves the merge to a person.</param>
/// <param name="ChosenRound">The critic round the judge or a person took after the critic rejected the last one.</param>
/// <param name="CriticRounds">Critic reviews of the rounds of the latest attempt; 0 when the critic did not review.</param>
/// <param name="PairedReviews">Critic reviews (rounds and fixes) made by two reviewers on different models (high risk).</param>
/// <param name="LeftToPerson">Security review findings left to a person (<c>needs_decision</c>): the reviewer decides on them.</param>
public sealed record PullRequestEvidence(
    RiskAssessment? Risk, bool MergeHeld, int CriticRounds, int Fixes, int? ChosenRound, int PairedReviews,
    IReadOnlyList<string> NewTests, IReadOnlyList<HumanDecision> Decisions, IReadOnlyList<DecisionFinding>? LeftToPerson = null);

/// <summary>A person's decision on the task, from its journal (T-025): who, when, and what.</summary>
/// <param name="Kind"><c>approve_plan</c>, <c>request_plan_changes</c>, <c>answer_questions</c>, <c>take_round</c> or <c>restart</c>.</param>
public sealed record HumanDecision(DateTimeOffset At, string Actor, string Kind, int? Round = null);

/// <summary>
/// Builds the pull request text (T-019): the agent's title, changes and notes (release notes step, built-in skill
/// <c>commit-and-pr</c>), and around them what the factory adds itself: the issue, the acceptance report, the
/// checklist of the project's pull request template, and where the pull request comes from.
/// </summary>
public static partial class PullRequestTextBuilder
{
    private static readonly string[] Sections = ["new", "update", "fix", "remove", "refactor"];

    private static readonly string[] TemplatePaths =
    [
        ".github/PULL_REQUEST_TEMPLATE.md", ".github/pull_request_template.md", "docs/PULL_REQUEST_TEMPLATE.md", "PULL_REQUEST_TEMPLATE.md",
    ];

    /// <param name="releaseNotesJson">The answer of the release notes step; null falls back to the task's title.</param>
    /// <param name="acceptanceMarkdown">The markdown of the passed acceptance report.</param>
    /// <param name="repository">The task's worktree, for the project's pull request template.</param>
    /// <param name="taskUrl">The task in the factory's UI, when the factory has an address people can open.</param>
    /// <param name="evidence">What the factory adds about the change's risk, testing and decisions (T-041); none: those sections are left out.</param>
    public static PullRequestText Build(
        FactoryTask task, string? releaseNotesJson, string? acceptanceMarkdown, string repository, string? taskUrl, PullRequestEvidence? evidence = null)
    {
        var notes = releaseNotesJson is null ? null : JsonNode.Parse(releaseNotesJson);
        var title = Line(notes?["title"]?.GetValue<string>()) ?? task.Title;

        var changes = new StringBuilder();
        foreach (var section in Sections)
        {
            var items = Items(notes?["changes"]?[section]);
            if (items.Count == 0)
            {
                continue;
            }

            changes.Append(char.ToUpperInvariant(section[0])).Append(section[1..]).Append(":\n");
            items.ForEach(i => changes.Append("- ").Append(i).Append('\n'));
            changes.Append('\n');
        }

        var noteItems = Items(notes?["notes"]);
        var body = new StringBuilder();
        if (changes.Length > 0)
        {
            body.Append("## Changes\n\n").Append(changes);
        }

        if (noteItems.Count > 0)
        {
            body.Append("Notes:\n");
            noteItems.ForEach(n => body.Append("- ").Append(n).Append('\n'));
            body.Append('\n');
        }

        if (Issue(task) is { } issue)
        {
            Separate(body).Append("## Issue\n\n").Append(issue).Append('\n');
        }

        if (evidence is not null)
        {
            Separate(body).Append(RiskSection(evidence));
            Separate(body).Append(TestingSection(evidence, !string.IsNullOrWhiteSpace(acceptanceMarkdown)));
        }

        if (!string.IsNullOrWhiteSpace(acceptanceMarkdown))
        {
            Separate(body).Append("## Acceptance\n\n").Append(acceptanceMarkdown.Trim().Replace("### Acceptance", "**Acceptance**", StringComparison.Ordinal)).Append('\n');
        }

        if (evidence is not null)
        {
            Separate(body).Append(RevertSection(evidence, Items(notes?["revert"])));
            Separate(body).Append(DecisionsSection(evidence));
        }

        if (Checklist(repository) is { } checklist)
        {
            Separate(body).Append(checklist.Trim()).Append('\n');
        }

        Separate(body).Append(taskUrl is null
            ? $"<sub>Opened by Dark Factory, task {task.Id}.</sub>\n"
            : $"<sub>Opened by Dark Factory: [task {task.Id}]({taskUrl}).</sub>\n");

        var message = new StringBuilder(changes.ToString().Trim());
        if (noteItems.Count > 0)
        {
            message.Append("\n\nNotes:\n").AppendJoin('\n', noteItems.Select(n => "- " + n));
        }

        return new PullRequestText(title, body.ToString(), new MergeCommit(title, message.ToString().Trim()));
    }

    /// <summary>Paths named per reason at most; the rest are counted.</summary>
    private const int PathsPerReason = 5;

    /// <summary>The level of the change, what set it, and who merges.</summary>
    public static string RiskSection(PullRequestEvidence evidence)
    {
        var text = new StringBuilder("## Risk\n\n");
        if (evidence.Risk is not { } risk)
        {
            return text.Append("Not assessed: no step changed code.\n").ToString();
        }

        text.Append(CultureInfo.InvariantCulture, $"**{Capitalized(RiskAssessment.ToKey(risk.Level))}**, size {RiskAssessment.ToKey(risk.Size)} ")
            .Append(CultureInfo.InvariantCulture, $"({risk.Lines} changed lines in {risk.Files} files, lock and generated files not counted).\n");
        if (risk.Level == RiskLevel.High)
        {
            text.Append(evidence.MergeHeld
                ? "\nA person merges this pull request: the project merges automatically, but not a high-risk change.\n"
                : "\nA high-risk change: the factory never merges it on its own.\n");
        }

        var reasons = risk.Reasons.GroupBy(r => (r.Code, r.Rule)).ToList();
        if (reasons.Count == 0)
        {
            return text.Append("\nNo path or kind of change raised it.\n").ToString();
        }

        AppendReasons(text, reasons, risk);
        if (evidence.LeftToPerson is { Count: > 0 } findings)
        {
            text.Append("\nLeft to you by the security review (the task asks for it; it does not block, you decide):\n");
            foreach (var finding in findings)
            {
                var where = finding.File is null ? "" : finding.Line is { } line ? $" in `{Line(finding.File)}:{line.ToString(CultureInfo.InvariantCulture)}`" : $" in `{Line(finding.File)}`";
                text.Append(CultureInfo.InvariantCulture, $"- {finding.Severity}, {Line(finding.Category)}{where}: {Line(finding.Text)}\n");
            }
        }

        return text.ToString();
    }

    private static void AppendReasons(StringBuilder text, List<IGrouping<(string Code, string? Rule), RiskReason>> reasons, RiskAssessment risk)
    {
        text.Append("\nWhat set it:\n");
        foreach (var group in reasons)
        {
            var paths = group.Select(r => r.Path).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            text.Append(CultureInfo.InvariantCulture, $"- {ReasonText(group.Key.Code, group.Key.Rule, risk)} ({RiskAssessment.ToKey(group.Max(r => r.Level))})");
            if (paths.Count > 0)
            {
                text.Append(": ").AppendJoin(", ", paths.Take(PathsPerReason).Select(p => $"`{Line(p)}`"));
                if (paths.Count > PathsPerReason)
                {
                    text.Append(CultureInfo.InvariantCulture, $" and {paths.Count - PathsPerReason} more");
                }
            }

            text.Append('\n');
        }
    }

    private static string ReasonText(string code, string? rule, RiskAssessment risk) => code switch
    {
        RiskReasons.Migration => "Schema migration or data script",
        RiskReasons.DeletedFile => "Deleted file",
        RiskReasons.Ci => "CI workflow",
        RiskReasons.Auth => "Authentication or permissions",
        RiskReasons.Money => "Payments or billing",
        RiskReasons.Installer => "Installer or update",
        RiskReasons.Dependencies => "Dependencies",
        RiskReasons.Config => "Configuration",
        RiskReasons.PublicApi => "Public API",
        RiskReasons.ProjectRule => $"Project rule `{Line(rule)}`",
        RiskReasons.ManyFiles => string.Create(CultureInfo.InvariantCulture, $"Many files ({risk.Files})"),
        RiskReasons.ManyLines => string.Create(CultureInfo.InvariantCulture, $"Many changed lines ({risk.Lines})"),
        RiskReasons.SecurityDecision => rule is null ? "Security finding left to a person" : $"Security finding left to a person ({Line(rule)})",
        RiskReasons.EarlierAttempt => "An earlier, discarded attempt of the task was this risky; the level does not go down within a task",
        _ => code,
    };

    /// <summary>What was checked besides the gates: critic rounds, fixes, the judge's or a person's pick, the new tests.</summary>
    public static string TestingSection(PullRequestEvidence evidence, bool hasAcceptance)
    {
        var text = new StringBuilder("## Testing\n\n");
        text.Append(evidence.CriticRounds == 0 ? "- Critic: did not review this change" : string.Create(CultureInfo.InvariantCulture, $"- Critic rounds: {evidence.CriticRounds}"))
            .Append(evidence.PairedReviews > 0
                ? string.Create(CultureInfo.InvariantCulture, $", {evidence.PairedReviews} {(evidence.PairedReviews == 1 ? "review" : "reviews")} by two reviewers on different models (high risk)")
                : "")
            .Append(evidence.ChosenRound is { } round ? string.Create(CultureInfo.InvariantCulture, $"; round {round} taken after the last was rejected") : "")
            .Append('\n')
            .Append(CultureInfo.InvariantCulture, $"- Fixes after acceptance or security review: {evidence.Fixes}\n");
        if (evidence.NewTests.Count > 0)
        {
            text.Append("- New tests:\n");
            foreach (var test in evidence.NewTests.Select(Line).OfType<string>().Take(15))
            {
                text.Append("  - ").Append(test).Append('\n');
            }

            if (evidence.NewTests.Count > 15)
            {
                text.Append(CultureInfo.InvariantCulture, $"  - and {evidence.NewTests.Count - 15} more\n");
            }
        }

        if (hasAcceptance)
        {
            text.Append("- Gates: see Acceptance below.\n");
        }

        return text.ToString();
    }

    /// <summary>
    /// How to undo the change: a revert of the merge commit, the release notes' manual steps, and the factory's own
    /// warning for migrations and deleted files, which a revert does not undo; it says so when the notes give no steps.
    /// </summary>
    public static string RevertSection(PullRequestEvidence evidence, IReadOnlyList<string> steps)
    {
        var text = new StringBuilder("## How to revert\n\n- Revert the merge commit of this pull request.\n");
        steps.ToList().ForEach(s => text.Append("- ").Append(s).Append('\n'));

        var reasons = evidence.Risk?.Reasons ?? [];
        var migrations = reasons.Where(r => r.Code == RiskReasons.Migration).Select(r => r.Path).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var deleted = reasons.Where(r => r.Code == RiskReasons.DeletedFile).Select(r => r.Path).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (migrations.Count > 0)
        {
            text.Append("\n**Warning:** the change has a schema migration or data script (")
                .AppendJoin(", ", migrations.Take(PathsPerReason).Select(p => $"`{Line(p)}`"))
                .Append("). Reverting the commit does not undo one that already ran: the schema and the data must be restored by hand or by a new migration.\n");
        }

        if (deleted.Count > 0)
        {
            text.Append("\n**Warning:** the change deletes files (")
                .AppendJoin(", ", deleted.Take(PathsPerReason).Select(p => $"`{Line(p)}`"))
                .Append("). A revert brings the files back, not data or state that went with them.\n");
        }

        if ((migrations.Count > 0 || deleted.Count > 0) && steps.Count == 0)
        {
            text.Append("\nThe release notes give no manual steps for this: work them out before merging.\n");
        }

        return text.ToString();
    }

    /// <summary>Who decided what on the task and when: the human side of the change's accountability.</summary>
    public static string DecisionsSection(PullRequestEvidence evidence)
    {
        var text = new StringBuilder("## Decisions\n\n");
        if (evidence.Decisions.Count == 0)
        {
            return text.Append("No person decided anything on this task: the factory ran it on its own.\n").ToString();
        }

        foreach (var decision in evidence.Decisions.OrderBy(d => d.At))
        {
            var what = decision.Kind switch
            {
                "approve_plan" => "approved the plan",
                "request_plan_changes" => "asked for changes to the plan",
                "answer_questions" => "answered the questions",
                "take_round" => decision.Round is { } round
                    ? string.Create(CultureInfo.InvariantCulture, $"took round {round} after the critic rejected the last one")
                    : "took a critic round",
                "restart" => "restarted the task with a hint",
                _ => decision.Kind,
            };
            text.Append(CultureInfo.InvariantCulture, $"- {decision.At.UtcDateTime:yyyy-MM-dd HH:mm} UTC: {Line(decision.Actor) ?? "someone"} {what}\n");
        }

        return text.ToString();
    }

    private static string Capitalized(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// The <c>## Checklist</c> section of the project's pull request template, verbatim and unticked: it is the
    /// reviewer's sign-off, not the factory's.
    /// </summary>
    public static string? Checklist(string repository)
    {
        foreach (var relative in TemplatePaths)
        {
            var path = Path.Combine(repository, relative);
            if (!File.Exists(path))
            {
                continue;
            }

            var lines = File.ReadAllLines(path);
            var start = Array.FindIndex(lines, l => ChecklistHeading().IsMatch(l));
            if (start < 0)
            {
                return null;
            }

            var end = Array.FindIndex(lines, start + 1, l => l.StartsWith("## ", StringComparison.Ordinal) || l.StartsWith("# ", StringComparison.Ordinal));
            var section = lines[start..(end < 0 ? lines.Length : end)].Select(l => Unticked().Replace(l, "- [ ]"));
            return string.Join('\n', section).Trim();
        }

        return null;
    }

    /// <summary>The task's ticket or issue as its source names it (a URL becomes a link on its own); nothing for a task entered by hand.</summary>
    private static string? Issue(FactoryTask task) =>
        string.IsNullOrWhiteSpace(task.ExternalRef) ? null : task.ExternalRef.Trim();

    private static List<string> Items(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(i => Line(i?.GetValue<string>())).OfType<string>()] : [];

    /// <summary>One line of text; an agent's line breaks would break the markdown list.</summary>
    private static string? Line(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : Whitespace().Replace(text.Trim(), " ");

    private static StringBuilder Separate(StringBuilder body) => body.Length == 0 ? body : body.Append("\n---\n\n");

    [GeneratedRegex(@"^#{2,3}\s+Checklist", RegexOptions.IgnoreCase)]
    private static partial Regex ChecklistHeading();

    [GeneratedRegex(@"^- \[[xX]\]")]
    private static partial Regex Unticked();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
