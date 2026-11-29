using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Factory.Domain.Profiles;

/// <summary>
/// Writes a profile document as <c>factory.yaml</c> for export (ADR-0009): sections in block style, short leaf
/// objects and lists in flow style (<c>mutation: { enabled: true, min_score: 50 }</c>), a blank line between
/// sections. Strings that would read back as another type are quoted, so the file loads to the same document.
/// </summary>
public static class ProfileYaml
{
    private const int FlowLimit = 72;

    public static string Write(JsonObject document, string? header = null)
    {
        var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var emitter = new Emitter(text, bestIndent: 2, bestWidth: int.MaxValue);
        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart(null, null, isImplicit: true));
        WriteNode(emitter, document, depth: 0);
        emitter.Emit(new DocumentEnd(isImplicit: true));
        emitter.Emit(new StreamEnd());

        var output = new StringBuilder();
        if (header is not null)
        {
            foreach (var line in header.Split('\n'))
            {
                output.Append("# ").Append(line).Append('\n');
            }
        }

        var first = true;
        foreach (var line in text.ToString().ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }

            // A new top-level section: separate it from the previous one.
            if (!first && !char.IsWhiteSpace(line[0]) && line[0] != '-')
            {
                output.Append('\n');
            }

            output.Append(line).Append('\n');
            first = false;
        }

        return output.ToString();
    }

    private static void WriteNode(IEmitter emitter, JsonNode? node, int depth)
    {
        switch (node)
        {
            case JsonObject obj:
                var flowObject = depth >= 2 && IsShortLeaf(obj);
                emitter.Emit(new MappingStart(null, null, isImplicit: true, flowObject ? MappingStyle.Flow : MappingStyle.Block));
                foreach (var (key, value) in obj)
                {
                    WriteString(emitter, key);
                    WriteNode(emitter, value, depth + 1);
                }

                emitter.Emit(new MappingEnd());
                break;
            case JsonArray array:
                var flowArray = array.Count == 0 || IsShortLeaf(array);
                emitter.Emit(new SequenceStart(null, null, isImplicit: true, flowArray ? SequenceStyle.Flow : SequenceStyle.Block));
                foreach (var item in array)
                {
                    WriteNode(emitter, item, depth + 1);
                }

                emitter.Emit(new SequenceEnd());
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                WriteString(emitter, value.GetValue<string>());
                break;
            case null:
                emitter.Emit(new Scalar(null, null, "null", ScalarStyle.Plain, isPlainImplicit: true, isQuotedImplicit: false));
                break;
            default:
                emitter.Emit(new Scalar(null, null, node.ToJsonString(), ScalarStyle.Plain, isPlainImplicit: true, isQuotedImplicit: false));
                break;
        }
    }

    private static void WriteString(IEmitter emitter, string value)
    {
        // Line breaks go out as escapes in a quoted string: a literal block would lose blank lines and CRs.
        var style = value.AsSpan().ContainsAny('\n', '\r')
            ? ScalarStyle.DoubleQuoted
            : YamlJson.ResolvePlain(value) is JsonValue resolved
                && resolved.GetValueKind() == JsonValueKind.String
                && resolved.GetValue<string>() == value
                ? ScalarStyle.Any
                : ScalarStyle.DoubleQuoted;
        emitter.Emit(new Scalar(null, null, value, style, isPlainImplicit: true, isQuotedImplicit: true));
    }

    /// <summary>Only values or lists of values, and short enough for one line.</summary>
    private static bool IsShortLeaf(JsonNode node)
    {
        IEnumerable<JsonNode?> children = node is JsonObject obj ? obj.Select(p => p.Value) : node.AsArray();
        var leaf = children.All(c => c is JsonValue || (c is JsonArray a && a.All(i => i is JsonValue)));
        return leaf && node.ToJsonString().Length <= FlowLimit && !node.ToJsonString().Contains("\\n", StringComparison.Ordinal);
    }
}
