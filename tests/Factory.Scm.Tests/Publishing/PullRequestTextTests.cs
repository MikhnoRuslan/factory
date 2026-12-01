using Factory.Domain;
using Factory.Scm.Publishing;

namespace Factory.Scm.Tests.Publishing;

/// <summary>The pull request text: the agent's title, changes and notes, plus what the factory adds itself.</summary>
public sealed class PullRequestTextTests : IDisposable
{
    private const string Notes = """
        {"title":"ABC-12: Add order export","changes":{"new":["CSV export of orders from the orders page","Tests for the export"],
         "update":["Orders page shows the export button"],"fix":[],"remove":[],"refactor":[]},
         "notes":["The export endpoint is new: `GET /api/orders/export`"],"learnings":[],"memory_cited":[]}
        """;

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "factory-prtext-" + Guid.NewGuid().ToString("N")[..8]);

    public PullRequestTextTests() => Directory.CreateDirectory(_repo);

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    [Fact]
    public void Description_has_the_changes_notes_issue_acceptance_checklist_and_source_in_this_order()
    {
        Write(".github/PULL_REQUEST_TEMPLATE.md", "## Description\n\nWhat and why.\n\n## Checklist\n\n- [x] Tests added\n- [ ] Docs updated\n\n## Screenshots\n");

        var text = PullRequestTextBuilder.Build(Task(), Notes, "### Acceptance passed (run 1)\n\n| Gate | Status |", _repo, "http://localhost:5180/tasks/7");

        Assert.Equal("ABC-12: Add order export", text.Title);
        var body = text.Body.ReplaceLineEndings("\n");
        Assert.Contains("## Changes\n\nNew:\n- CSV export of orders from the orders page\n- Tests for the export\n\nUpdate:\n- Orders page shows the export button\n", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Fix:", body, StringComparison.Ordinal);
        Assert.Contains("Notes:\n- The export endpoint is new: `GET /api/orders/export`", body, StringComparison.Ordinal);
        Assert.Contains("## Issue\n\nABC-12", body, StringComparison.Ordinal);
        Assert.Contains("## Acceptance\n\n**Acceptance** passed (run 1)", body, StringComparison.Ordinal);
        Assert.Contains("## Checklist\n\n- [ ] Tests added\n- [ ] Docs updated", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Screenshots", body, StringComparison.Ordinal);
        Assert.EndsWith("<sub>Opened by Dark Factory: [task 7](http://localhost:5180/tasks/7).</sub>\n", body, StringComparison.Ordinal);
        Assert.True(Index(body, "## Changes") < Index(body, "## Issue") && Index(body, "## Issue") < Index(body, "## Acceptance")
            && Index(body, "## Acceptance") < Index(body, "## Checklist"));
    }

    [Fact]
    public void Merge_commit_carries_the_title_the_changes_and_the_notes()
    {
        var text = PullRequestTextBuilder.Build(Task(), Notes, null, _repo, null);

        Assert.Equal("ABC-12: Add order export", text.Commit.Title);
        Assert.StartsWith("New:\n- CSV export", text.Commit.Message.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.EndsWith("Notes:\n- The export endpoint is new: `GET /api/orders/export`", text.Commit.Message.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_release_notes_or_a_template_the_task_title_and_the_factorys_sections_remain()
    {
        var text = PullRequestTextBuilder.Build(Task() with { Source = TaskSource.Manual, ExternalRef = null }, null, null, _repo, null);

        Assert.Equal("Add order export", text.Title);
        Assert.Equal("<sub>Opened by Dark Factory, task 7.</sub>\n", text.Body);
    }

    [Fact]
    public void Agents_line_breaks_do_not_break_the_list()
    {
        const string notes = """{"title":"Fix\nrounding","changes":{"new":[],"update":[],"fix":["Totals round\n  half up"],"remove":[],"refactor":[]},"notes":[" "],"learnings":[],"memory_cited":[]}""";

        var text = PullRequestTextBuilder.Build(Task(), notes, null, _repo, null);

        Assert.Equal("Fix rounding", text.Title);
        Assert.Contains("- Totals round half up\n", text.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Notes:", text.Body, StringComparison.Ordinal);
    }

    private static FactoryTask Task() => new()
    {
        Id = 7,
        ProjectId = 1,
        Source = TaskSource.Jira,
        ExternalRef = "ABC-12",
        Title = "Add order export",
        Description = "d",
        Status = FactoryTaskStatus.Running,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static int Index(string text, string part) => text.IndexOf(part, StringComparison.Ordinal);

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
