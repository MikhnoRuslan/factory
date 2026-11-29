using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Factory.Domain.Profiles;

/// <summary>Where each field of a YAML document starts, by profile path; used to put line numbers on errors.</summary>
public sealed class SourceMap
{
    private readonly Dictionary<string, int> _lines = new(StringComparer.Ordinal);

    public static SourceMap Empty { get; } = new();

    /// <summary>The last line read so far: where a parser that fails without a position stopped.</summary>
    internal int LastLine { get; private set; }

    internal void Add(string path, int line)
    {
        _lines.TryAdd(path, line);
        LastLine = Math.Max(LastLine, line);
    }

    /// <summary>The line of the field, or of its closest parent present in the file.</summary>
    public int? LineOf(string path)
    {
        for (var current = path; ; current = ProfilePath.Parent(current))
        {
            if (_lines.TryGetValue(current, out var line))
            {
                return line;
            }

            if (current.Length == 0)
            {
                return null;
            }
        }
    }
}

/// <summary>
/// Reads a single YAML document into JSON nodes with YAML 1.2 core schema typing: unquoted <c>true</c>, numbers and
/// <c>null</c> become JSON values, quoted scalars stay strings. Duplicate keys are errors (a later key silently
/// winning would hide a mistake), anchors and aliases are resolved.
/// </summary>
public static partial class YamlJson
{
    /// <summary>A profile is a few levels deep; the limits stop nesting and alias expansion bombs.</summary>
    internal const int MaxDepth = 32;
    private const int MaxNodes = 100_000;

    public static (JsonNode? Root, SourceMap Map, IReadOnlyList<ProfileError> Errors) Parse(string text)
    {
        var map = new SourceMap();
        var errors = new List<ProfileError>();
        try
        {
            var parser = new Parser(new StringReader(text));
            parser.Consume<StreamStart>();
            if (parser.TryConsume<StreamEnd>(out _))
            {
                return (null, map, errors);
            }

            parser.Consume<DocumentStart>();
            var context = new ReadContext(map, errors);
            var root = ReadNode(parser, "", context, depth: 0);
            parser.Consume<DocumentEnd>();
            if (!parser.TryConsume<StreamEnd>(out _))
            {
                var next = parser.Current;
                errors.Add(new ProfileError("", ProfileErrorCodes.YamlSyntax,
                    new Dictionary<string, object> { ["message"] = "Only one YAML document is allowed." },
                    next is null ? null : LineOf(next.Start)));
            }

            return (root, map, errors);
        }
        catch (YamlException e)
        {
            errors.Add(new ProfileError("", ProfileErrorCodes.YamlSyntax,
                new Dictionary<string, object> { ["message"] = e.Message }, LineOf(e.Start)));
            return (null, map, errors);
        }
        catch (InvalidOperationException)
        {
            // The scanner gives up on some malformed input without a position.
            errors.Add(new ProfileError("", ProfileErrorCodes.YamlSyntax,
                new Dictionary<string, object> { ["message"] = "The YAML is malformed." }, map.LastLine == 0 ? null : map.LastLine));
            return (null, map, errors);
        }
    }

    /// <summary>What an unquoted scalar resolves to; also tells the writer which strings need quotes.</summary>
    public static JsonNode? ResolvePlain(string value)
    {
        if (value is "" or "~" or "null" or "Null" or "NULL")
        {
            return null;
        }

        if (value is "true" or "True" or "TRUE")
        {
            return JsonValue.Create(true);
        }

        if (value is "false" or "False" or "FALSE")
        {
            return JsonValue.Create(false);
        }

        if (IntegerPattern().IsMatch(value)
            && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            return JsonValue.Create(integer);
        }

        if (FloatPattern().IsMatch(value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
        {
            // 2.0 is the integer 2, so `version: 2.0` gets the same checks as `version: 2`.
            return number == Math.Floor(number) && Math.Abs(number) < 9e15
                ? JsonValue.Create((long)number)
                : JsonValue.Create(number);
        }

        return JsonValue.Create(value);
    }

    private sealed record ReadContext(SourceMap Map, List<ProfileError> Errors)
    {
        public Dictionary<string, (JsonNode? Node, int Size)> Anchors { get; } = new(StringComparer.Ordinal);
        public int Nodes { get; set; }
    }

    private static JsonNode? ReadNode(IParser parser, string path, ReadContext context, int depth)
    {
        var start = parser.Current!;
        if (depth > MaxDepth)
        {
            throw new YamlException(start.Start, start.End, $"The document is nested deeper than {MaxDepth} levels.");
        }

        if (++context.Nodes > MaxNodes)
        {
            throw new YamlException(start.Start, start.End, "The document is too large.");
        }

        var map = context.Map;
        if (parser.TryConsume<AnchorAlias>(out var alias))
        {
            if (!context.Anchors.TryGetValue(alias.Value.Value, out var anchored))
            {
                throw new YamlException(alias.Start, alias.End, $"Unknown alias '{alias.Value.Value}'.");
            }

            context.Nodes += anchored.Size;
            if (context.Nodes > MaxNodes)
            {
                throw new YamlException(alias.Start, alias.End, "The document is too large.");
            }

            return anchored.Node?.DeepClone();
        }

        var nodesBefore = context.Nodes;

        JsonNode? node;
        string? anchor;
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            anchor = scalar.Anchor.IsEmpty ? null : scalar.Anchor.Value;
            node = scalar.IsPlainImplicit && scalar.Style == ScalarStyle.Plain
                ? ResolvePlain(scalar.Value)
                : JsonValue.Create(scalar.Value);
        }
        else if (parser.TryConsume<SequenceStart>(out var sequenceStart))
        {
            anchor = sequenceStart.Anchor.IsEmpty ? null : sequenceStart.Anchor.Value;
            var array = new JsonArray();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                var itemPath = ProfilePath.Index(path, array.Count);
                map.Add(itemPath, LineOf(parser.Current!.Start));
                array.Add(ReadNode(parser, itemPath, context, depth + 1));
            }

            node = array;
        }
        else
        {
            var mappingStart = parser.Consume<MappingStart>();
            anchor = mappingStart.Anchor.IsEmpty ? null : mappingStart.Anchor.Value;
            var obj = new JsonObject();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var keyEvent = parser.Current!;
                var key = ReadNode(parser, path, context, depth + 1);
                var name = key is JsonValue value ? value.ToString() : key?.ToJsonString() ?? "null";
                var keyPath = ProfilePath.Property(path, name);
                var line = LineOf(keyEvent.Start);
                var item = ReadNode(parser, keyPath, context, depth + 1);
                if (obj.ContainsKey(name))
                {
                    context.Errors.Add(new ProfileError(keyPath, ProfileErrorCodes.DuplicateKey, null, line));
                    continue;
                }

                map.Add(keyPath, line);
                obj[name] = item;
            }

            node = obj;
        }

        if (anchor is not null)
        {
            context.Anchors[anchor] = (node?.DeepClone(), context.Nodes - nodesBefore);
        }

        return node;
    }

    private static int LineOf(Mark mark) => (int)mark.Line;

    [GeneratedRegex(@"^[-+]?[0-9]+$")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex FloatPattern();
}

/// <summary>Profile paths in the form the UI shows them: <c>acceptance.tests.mutation.min_score</c>, <c>hooks[0].run</c>.</summary>
public static partial class ProfilePath
{
    public static string Property(string parent, string name)
    {
        if (!SimpleName().IsMatch(name))
        {
            return $"{parent}[\"{name.Replace("\"", "\\\"", StringComparison.Ordinal)}\"]";
        }

        return parent.Length == 0 ? name : $"{parent}.{name}";
    }

    public static string Index(string parent, int index) => $"{parent}[{index}]";

    /// <summary>The path one level up; the root's parent is the root.</summary>
    public static string Parent(string path)
    {
        if (path.EndsWith(']'))
        {
            return path[..path.LastIndexOf('[')];
        }

        var dot = path.LastIndexOf('.');
        return dot < 0 ? "" : path[..dot];
    }

    /// <summary>
    /// A JSON pointer from a schema result (<c>/custom_steps/0/after</c>) as a profile path. A numeric segment is an
    /// index only where the document has an array: <c>env/123</c> stays a key.
    /// </summary>
    public static string FromPointer(string jsonPointer, JsonNode? document)
    {
        var path = "";
        var node = document;
        foreach (var raw in jsonPointer.Split('/').Skip(1))
        {
            var segment = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (node is JsonArray array && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                path = Index(path, index);
                node = index < array.Count ? array[index] : null;
            }
            else
            {
                path = Property(path, segment);
                node = node is JsonObject obj ? obj[segment] : null;
            }
        }

        return path;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex SimpleName();
}
