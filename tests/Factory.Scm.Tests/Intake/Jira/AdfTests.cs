using System.Text.Json.Nodes;
using Factory.Domain;
using Factory.Scm.Intake;
using Factory.Scm.Intake.Jira;

namespace Factory.Scm.Tests.Intake.Jira;

/// <summary>ADF to text for the agents and the answer reader, text to ADF for the factory's comments (T-013).</summary>
public sealed class AdfTests
{
    [Fact]
    public void Description_reads_as_text_with_light_markdown()
    {
        var doc = JsonNode.Parse("""
            {"type":"doc","version":1,"content":[
              {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Goal"}]},
              {"type":"paragraph","content":[{"type":"text","text":"Export "},{"type":"text","text":"orders","marks":[{"type":"strong"}]},
                {"type":"text","text":" via "},{"type":"text","text":"the API","marks":[{"type":"link","attrs":{"href":"https://example.com/api"}}]},
                {"type":"hardBreak"},{"type":"text","text":"as "},{"type":"text","text":"csv","marks":[{"type":"code"}]}]},
              {"type":"bulletList","content":[
                {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"one"}]},
                  {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"nested"}]}]}]}]},
                {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"mention","attrs":{"id":"x","text":"@Dana"}}]}]}]},
              {"type":"codeBlock","attrs":{"language":"sql"},"content":[{"type":"text","text":"SELECT 1"}]},
              {"type":"blockquote","content":[{"type":"paragraph","content":[{"type":"text","text":"quoted"}]}]}
            ]}
            """);

        Assert.Equal(
            "## Goal\n\nExport **orders** via [the API](https://example.com/api)\nas `csv`\n\n- one\n  - nested\n- @Dana\n\n```sql\nSELECT 1\n```\n\n> quoted",
            Adf.ToText(doc));
    }

    [Fact]
    public void Reply_typed_as_a_numbered_list_answers_like_a_numbered_reply()
    {
        var reply = JsonNode.Parse("""
            {"type":"doc","version":1,"content":[
              {"type":"paragraph","content":[{"type":"text","text":"Here you go:"}]},
              {"type":"orderedList","attrs":{"order":1},"content":[
                {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"REST"}]},
                  {"type":"orderedList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"v2 only"}]}]}]}]},
                {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"CSV"}]}]}]}
            ]}
            """);

        var answers = IssueQuestions.ReadAnswers(Adf.ToText(reply), [new("q1", "Which API?"), new("q2", "CSV or JSON?")]);

        Assert.Equal("REST\n   1. v2 only", answers!["q1"]);
        Assert.Equal("CSV", answers["q2"]);
    }

    [Fact]
    public void Questions_comment_round_trips_its_list_and_tag()
    {
        var names = Domain.Profiles.JiraIntakeNames.Of(null);

        var text = Adf.ToText(JiraComments.Questions(42, [new("q1", "Which API?"), new("q2", "CSV\nor JSON?")], names, null));

        Assert.Contains("1. Which API?\n2. CSV\n   or JSON?", text, StringComparison.Ordinal);
        Assert.Contains("`agent`", text, StringComparison.Ordinal);
        Assert.EndsWith("`" + JiraComments.QuestionsTag(42) + "`", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Done.\n`dark-factory:done:0123456789ab`", true)]
    [InlineData("> Done.\n> `dark-factory:done:0123456789ab`\n\nNot yet: also JSON.", false)]
    [InlineData("`dark-factory:done:0123456789ab` is what it said", false)]
    [InlineData("mentions dark-factory:done:0123456789ab", false)]
    public void Factory_comment_is_told_by_its_tag_line_alone(string text, bool factory) =>
        Assert.Equal(factory, JiraComments.IsFactoryComment(text));

    [Fact]
    public void Plain_string_is_kept_as_is() => Assert.Equal("wiki *text*", Adf.ToText(JsonValue.Create("wiki *text*")));

    [Theory]
    [InlineData("https://acme.atlassian.net/browse/ORD-123", "ORD-123")]
    [InlineData("ORD-7", "ORD-7")]
    [InlineData("https://acme.atlassian.net/browse/ord-7", null)]
    [InlineData("acme/orders-api#12", null)]
    public void Key_is_read_back_from_a_browse_url(string reference, string? key) => Assert.Equal(key, JiraReference.KeyOf(reference));

    [Fact]
    public void Browse_url_is_built_from_the_site_root() =>
        Assert.Equal("https://acme.atlassian.net/browse/ORD-7", JiraReference.BrowseUrl(new Uri("https://acme.atlassian.net/"), "ORD-7"));
}
