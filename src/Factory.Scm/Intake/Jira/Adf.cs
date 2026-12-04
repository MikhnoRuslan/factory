using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Factory.Scm.Intake.Jira;

/// <summary>
/// Atlassian Document Format, the JSON Jira Cloud keeps descriptions and comments in (T-013): read as plain text with
/// light Markdown (headings, lists, code, quotes, links) for the agents and the answer reader, and written for the
/// factory's comments.
/// </summary>
public static class Adf
{
    /// <summary>
    /// The text of a document. Blocks are separated by a blank line; an ordered list renders as <c>1.</c>, <c>2.</c> at
    /// the start of a line, so a reply typed as a numbered list is read like a numbered reply on GitHub; nested lists and
    /// continuation lines are indented, so they never start an answer. Unknown nodes give their text content.
    /// </summary>
    public static string ToText(JsonNode? document)
    {
        if (document is JsonValue value && value.TryGetValue<string>(out var plain))
        {
            return plain; // Jira Server and the v2 API give wiki text as a string
        }

        var text = new StringBuilder();
        Blocks(text, Content(document), "");
        return text.ToString().Trim('\n');
    }

    /// <param name="compact">Inside a list item: no blank line between blocks, so a nested list stays with its item.</param>
    private static void Blocks(StringBuilder text, IEnumerable<JsonObject> blocks, string indent, bool compact = false)
    {
        var first = true;
        foreach (var block in blocks)
        {
            if (!first && !compact)
            {
                text.Append('\n');
            }

            first = false;
            Block(text, block, indent);
        }
    }

    private static void Block(StringBuilder text, JsonObject block, string indent)
    {
        switch (Type(block))
        {
            case "paragraph":
                Line(text, indent, Inline(block));
                break;
            case "heading":
                var level = block["attrs"]?["level"] is JsonValue l && l.TryGetValue<int>(out var n) ? Math.Clamp(n, 1, 6) : 1;
                Line(text, indent, new string('#', level) + " " + Inline(block));
                break;
            case "bulletList":
                List(text, block, indent, _ => "- ");
                break;
            case "orderedList":
                var start = block["attrs"]?["order"] is JsonValue o && o.TryGetValue<int>(out var order) ? order : 1;
                List(text, block, indent, i => (start + i).ToString(CultureInfo.InvariantCulture) + ". ");
                break;
            case "taskList":
                List(text, block, indent, _ => "- ");
                break;
            case "codeBlock":
                var language = block["attrs"]?["language"]?.GetValue<string>() ?? "";
                text.Append(indent).Append("```").Append(language).Append('\n');
                Line(text, indent, Inline(block));
                text.Append(indent).Append("```\n");
                break;
            case "blockquote":
                var quoted = new StringBuilder();
                Blocks(quoted, Content(block), "");
                foreach (var line in quoted.ToString().TrimEnd('\n').Split('\n'))
                {
                    text.Append(indent).Append("> ").Append(line).Append('\n');
                }

                break;
            case "rule":
                text.Append(indent).Append("---\n");
                break;
            case "table":
                foreach (var row in Content(block))
                {
                    var cells = Content(row).Select(cell =>
                    {
                        var inner = new StringBuilder();
                        Blocks(inner, Content(cell), "");
                        return inner.ToString().Trim('\n').Replace('\n', ' ');
                    });
                    text.Append(indent).Append("| ").Append(string.Join(" | ", cells)).Append(" |\n");
                }

                break;
            case "mediaSingle" or "mediaGroup" or "media":
                text.Append(indent).Append("[attachment]\n");
                break;
            case "panel" or "expand" or "nestedExpand" or "layoutSection" or "layoutColumn":
                Blocks(text, Content(block), indent);
                break;
            default:
                var inline = Inline(block);
                if (inline.Length > 0)
                {
                    Line(text, indent, inline);
                }
                else
                {
                    Blocks(text, Content(block), indent);
                }

                break;
        }
    }

    /// <summary>A list's items: the first line of each after its marker, the rest indented under it.</summary>
    private static void List(StringBuilder text, JsonObject list, string indent, Func<int, string> marker)
    {
        var index = 0;
        foreach (var item in Content(list))
        {
            var prefix = marker(index++);
            var inner = new StringBuilder();
            if (Type(item) == "taskItem")
            {
                Line(inner, "", (item["attrs"]?["state"]?.GetValue<string>() == "DONE" ? "[x] " : "[ ] ") + Inline(item));
            }
            else
            {
                Blocks(inner, Content(item), "", compact: true);
            }

            var lines = inner.ToString().TrimEnd('\n').Split('\n');
            var pad = new string(' ', prefix.Length);
            for (var i = 0; i < lines.Length; i++)
            {
                text.Append(indent).Append(i == 0 ? prefix : lines[i].Length == 0 ? "" : pad).Append(lines[i]).Append('\n');
            }
        }
    }

    private static void Line(StringBuilder text, string indent, string inline)
    {
        foreach (var line in inline.Split('\n'))
        {
            text.Append(line.Length == 0 ? "" : indent).Append(line).Append('\n');
        }
    }

    private static string Inline(JsonObject parent)
    {
        var text = new StringBuilder();
        foreach (var node in Content(parent))
        {
            text.Append(Type(node) switch
            {
                "text" => Marked(node),
                "hardBreak" => "\n",
                "mention" => Attr(node, "text") is { } mention ? (mention.StartsWith('@') ? mention : "@" + mention) : "@someone",
                "emoji" => Attr(node, "text") ?? Attr(node, "shortName") ?? "",
                "inlineCard" or "blockCard" => Attr(node, "url") ?? "",
                "status" => "[" + (Attr(node, "text") ?? "") + "]",
                "date" => Date(Attr(node, "timestamp")),
                _ => Inline(node),
            });
        }

        return text.ToString();
    }

    private static string Marked(JsonObject node)
    {
        var text = node["text"]?.GetValue<string>() ?? "";
        if (node["marks"] is not JsonArray marks)
        {
            return text;
        }

        string? href = null;
        foreach (var mark in marks.OfType<JsonObject>())
        {
            switch (Type(mark))
            {
                case "code":
                    text = "`" + text + "`";
                    break;
                case "strong":
                    text = "**" + text + "**";
                    break;
                case "em":
                    text = "*" + text + "*";
                    break;
                case "strike":
                    text = "~~" + text + "~~";
                    break;
                case "link":
                    href = mark["attrs"]?["href"]?.GetValue<string>();
                    break;
            }
        }

        return href is null || href == text ? text : $"[{text}]({href})";
    }

    private static string Date(string? timestamp) =>
        long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : "";

    private static string? Attr(JsonObject node, string name) =>
        node["attrs"]?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Type(JsonObject node) => node["type"] is JsonValue value && value.TryGetValue<string>(out var type) ? type : null;

    private static IEnumerable<JsonObject> Content(JsonNode? node) => node?["content"] is JsonArray content ? content.OfType<JsonObject>() : [];

    // ---- writing ----

    public static JsonObject Doc(params JsonObject[] blocks) => new()
    {
        ["type"] = "doc",
        ["version"] = 1,
        ["content"] = new JsonArray([.. blocks]),
    };

    public static JsonObject Paragraph(params JsonObject[] inline) => new()
    {
        ["type"] = "paragraph",
        ["content"] = new JsonArray([.. inline]),
    };

    /// <summary>A paragraph of plain text; its line breaks stay line breaks.</summary>
    public static JsonObject Paragraph(string text) => Paragraph(Lines(text));

    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    public static JsonObject Code(string text) => new()
    {
        ["type"] = "text",
        ["text"] = text,
        ["marks"] = new JsonArray(new JsonObject { ["type"] = "code" }),
    };

    public static JsonObject Link(string text, string href) => new()
    {
        ["type"] = "text",
        ["text"] = text,
        ["marks"] = new JsonArray(new JsonObject { ["type"] = "link", ["attrs"] = new JsonObject { ["href"] = href } }),
    };

    /// <summary>An ordered list, one paragraph of plain text per item.</summary>
    public static JsonObject OrderedList(IEnumerable<string> items) => new()
    {
        ["type"] = "orderedList",
        ["content"] = new JsonArray([.. items.Select(item => (JsonNode)new JsonObject
        {
            ["type"] = "listItem",
            ["content"] = new JsonArray(Paragraph(item)),
        })]),
    };

    /// <summary>A code block of plain text.</summary>
    public static JsonObject CodeBlock(string text) => new()
    {
        ["type"] = "codeBlock",
        ["content"] = new JsonArray(Text(text)),
    };

    private static JsonObject[] Lines(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var nodes = new List<JsonObject>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                nodes.Add(new JsonObject { ["type"] = "hardBreak" });
            }

            if (lines[i].Length > 0)
            {
                nodes.Add(Text(lines[i]));
            }
        }

        return [.. nodes];
    }
}
