using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Domain;

namespace Factory.Scm.Publishing;

/// <summary>The pull request a task opens: its title, its description and the message of the commit a merge creates.</summary>
public sealed record PullRequestText(string Title, string Body, MergeCommit Commit);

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
    public static PullRequestText Build(FactoryTask task, string? releaseNotesJson, string? acceptanceMarkdown, string repository, string? taskUrl)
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

        if (!string.IsNullOrWhiteSpace(acceptanceMarkdown))
        {
            Separate(body).Append("## Acceptance\n\n").Append(acceptanceMarkdown.Trim().Replace("### Acceptance", "**Acceptance**", StringComparison.Ordinal)).Append('\n');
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
