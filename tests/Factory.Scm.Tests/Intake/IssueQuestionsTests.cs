using Factory.Scm.Intake;

namespace Factory.Scm.Tests.Intake;

/// <summary>The question comment and the numbered reply format that maps answers to question ids.</summary>
public sealed class IssueQuestionsTests
{
    private static readonly Question[] Two = [new("q1", "Which API should the export use?"), new("q2", "CSV or JSON?")];

    [Fact]
    public void Comment_numbers_the_questions_and_shows_the_reply_format_behind_an_opaque_marker()
    {
        var comment = IssueQuestions.Comment(42, Two);

        Assert.StartsWith(IssueQuestions.Marker(42), comment, StringComparison.Ordinal);
        Assert.Contains("1. Which API should the export use?\n2. CSV or JSON?\n", comment, StringComparison.Ordinal);
        Assert.Contains("```text\n1. answer to question 1\n2. answer to question 2\n```", comment, StringComparison.Ordinal);
        Assert.Matches("^<!-- dark-factory:questions:[0-9a-f]{16} -->$", IssueQuestions.Marker(42));
        Assert.NotEqual(IssueQuestions.Marker(42), IssueQuestions.Marker(43));
    }

    [Fact]
    public void Numbered_reply_maps_to_the_question_ids_with_multi_line_answers()
    {
        var answers = IssueQuestions.ReadAnswers("Thanks, here you go:\r\n\r\n1. The public REST API\r\n   with paging\r\n2) CSV\r\n", Two);

        Assert.Equal(new Dictionary<string, string> { ["q1"] = "The public REST API\n   with paging", ["q2"] = "CSV" }, answers);
    }

    [Fact]
    public void Quotes_and_code_fences_are_ignored_and_indented_lists_stay_inside_an_answer()
    {
        const string reply = """
            > 1. Which API should the export use?
            > 2. CSV or JSON?

            ```
            1. REST, in this order:
               1. orders
               2. lines
            2. JSON
            ```
            """;

        var answers = IssueQuestions.ReadAnswers(reply, Two);

        Assert.Equal("REST, in this order:\n   1. orders\n   2. lines", answers!["q1"]);
        Assert.Equal("JSON", answers["q2"]);
    }

    [Theory]
    [InlineData("1. REST")]
    [InlineData("2. CSV\n1. REST")]
    [InlineData("1. REST\n2. CSV\n3. And more")]
    [InlineData("1. REST\n1. CSV")]
    [InlineData("1.\n2. CSV")]
    [InlineData("REST and CSV")]
    [InlineData("")]
    [InlineData("١. REST\n٢. CSV")]
    public void Reply_that_does_not_map_exactly_is_not_an_answer(string reply)
    {
        Assert.Null(IssueQuestions.ReadAnswers(reply, Two));
    }

    [Fact]
    public void Single_question_may_be_answered_without_a_number()
    {
        Question[] one = [new("q1", "CSV or JSON?")];

        Assert.Equal("CSV, please", IssueQuestions.ReadAnswers("CSV, please\n", one)!["q1"]);
        Assert.Equal("JSON", IssueQuestions.ReadAnswers("1. JSON", one)!["q1"]);
        Assert.DoesNotContain("```", IssueQuestions.Comment(1, one), StringComparison.Ordinal);
    }

    [Fact]
    public void Questions_sharing_an_id_are_never_answered()
    {
        Assert.Null(IssueQuestions.ReadAnswers("1. REST\n2. CSV", [new("q1", "Which API?"), new("q1", "CSV or JSON?")]));
    }

    [Fact]
    public void Factory_comment_is_never_an_answer()
    {
        Assert.Null(IssueQuestions.ReadAnswers(IssueQuestions.Comment(7, Two), Two));
    }
}
