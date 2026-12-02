using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Factory.Scm.Intake;

/// <summary>A question of Refinement as <c>waiting_json</c> holds it.</summary>
public sealed record Question(string Id, string Text);

/// <summary>
/// The factory's question comment on an issue and the reading of the reply (ADR-0012, T-012).
/// <para>
/// The comment lists the questions numbered 1..N and asks for one reply that numbers its answers the same way: a line
/// that starts (without indentation) with <c>2.</c> or <c>2)</c> begins the answer to question 2, the lines after it
/// up to the next such line continue it. Quoted lines (<c>&gt;</c>) and code fence lines are ignored, text before the
/// first answer is ignored, and a single question may be answered without a number. A reply whose numbers are not
/// exactly 1..N in order, or that leaves an answer empty, is not an answer: the task keeps waiting.
/// </para>
/// </summary>
public static partial class IssueQuestions
{
    /// <summary>Every comment the factory writes starts with this, so its own comments are never read as answers.</summary>
    public const string MarkerPrefix = "<!-- dark-factory:";

    /// <summary>
    /// The invisible marker of the question comment for one Refinement run: an opaque key, so the comment shows nothing
    /// of the factory's own records, yet a restart finds the comment it already posted.
    /// </summary>
    public static string Marker(long stepRunId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("questions:" + stepRunId.ToString(CultureInfo.InvariantCulture)));
        return $"{MarkerPrefix}questions:{Convert.ToHexStringLower(hash)[..16]} -->";
    }

    public static string Comment(long stepRunId, IReadOnlyList<Question> questions)
    {
        var text = new StringBuilder();
        text.Append(Marker(stepRunId)).Append('\n');
        text.Append(questions.Count == 1
            ? "Before work on this issue starts, one question needs an answer:\n\n"
            : "Before work on this issue starts, a few questions need answers:\n\n");
        for (var i = 0; i < questions.Count; i++)
        {
            // A question spanning lines stays inside its list item.
            var lines = questions[i].Text.Trim().ReplaceLineEndings("\n").Split('\n');
            text.Append(CultureInfo.InvariantCulture, $"{i + 1}. {lines[0]}\n");
            foreach (var line in lines.Skip(1))
            {
                text.Append("   ").Append(line).Append('\n');
            }
        }

        text.Append('\n');
        if (questions.Count == 1)
        {
            text.Append("Please reply to this issue with the answer in one comment.\n");
        }
        else
        {
            text.Append("Please reply in one comment and number the answers like the questions, each number at the start of a line:\n\n```text\n");
            for (var i = 1; i <= questions.Count; i++)
            {
                text.Append(CultureInfo.InvariantCulture, $"{i}. answer to question {i}\n");
            }

            text.Append("```\n\nAn answer may continue on the following lines; indent a numbered list inside an answer.\n");
        }

        return text.ToString();
    }

    /// <summary>The answers of a reply by question id, or null when the reply cannot be mapped to the questions.</summary>
    public static IReadOnlyDictionary<string, string>? ReadAnswers(string reply, IReadOnlyList<Question> questions)
    {
        // Two questions under one id could not both be answered.
        if (questions.Count == 0 || questions.DistinctBy(q => q.Id).Count() != questions.Count || reply.Contains(MarkerPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var lines = reply.ReplaceLineEndings("\n").Split('\n')
            .Where(l => !l.TrimStart().StartsWith('>') && !FenceLine().IsMatch(l))
            .ToList();

        var answers = new List<StringBuilder>();
        foreach (var line in lines)
        {
            var start = AnswerStart().Match(line);
            if (start.Success)
            {
                if (int.Parse(start.Groups["n"].Value, CultureInfo.InvariantCulture) != answers.Count + 1)
                {
                    return null;
                }

                answers.Add(new StringBuilder(start.Groups["text"].Value));
            }
            else if (answers.Count > 0)
            {
                answers[^1].Append('\n').Append(line);
            }
        }

        if (answers.Count == 0 && questions.Count == 1)
        {
            var whole = string.Join('\n', lines).Trim();
            return whole.Length == 0 ? null : new Dictionary<string, string> { [questions[0].Id] = whole };
        }

        if (answers.Count != questions.Count)
        {
            return null;
        }

        var result = new Dictionary<string, string>();
        for (var i = 0; i < questions.Count; i++)
        {
            var answer = answers[i].ToString().Trim();
            if (answer.Length == 0)
            {
                return null;
            }

            result[questions[i].Id] = answer;
        }

        return result;
    }

    /// <summary>An unindented <c>N.</c> or <c>N)</c> followed by a space or the end of the line.</summary>
    [GeneratedRegex(@"^(?<n>[0-9]{1,2})[.)](?:[ \t]+(?<text>.*))?$")]
    private static partial Regex AnswerStart();

    [GeneratedRegex(@"^\s*(```|~~~)")]
    private static partial Regex FenceLine();
}
