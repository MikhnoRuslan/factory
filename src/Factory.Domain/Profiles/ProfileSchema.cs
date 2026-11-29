using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Factory.Domain.Profiles;

/// <summary>
/// The JSON Schema of <c>factory.yaml</c> (embedded <c>factory.schema.json</c>) and the mapping of its results to
/// profile error codes. Schema results carry the failed keyword and the instance location; the parameters an error
/// needs (the expected type, the allowed values) are read from the schema node at that location.
/// </summary>
public static class ProfileSchema
{
    private static readonly Lazy<(JsonSchema Schema, JsonObject Node)> Loaded = new(Load);

    /// <summary>The schema text, e.g. to publish it for editors.</summary>
    public static string Text { get; } = ReadResource("factory.schema.json");

    internal static JsonObject Node => Loaded.Value.Node;

    public static IReadOnlyList<ProfileError> Validate(JsonNode? document, SourceMap? map = null)
    {
        map ??= SourceMap.Empty;
        using var json = JsonDocument.Parse(document?.ToJsonString() ?? "null");
        var results = Loaded.Value.Schema.Evaluate(
            json.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (results.IsValid)
        {
            return [];
        }

        var errors = new List<ProfileError>();
        foreach (var detail in results.Details ?? [])
        {
            if (detail.Errors is not { Count: > 0 })
            {
                continue;
            }

            var pointer = detail.InstanceLocation.ToString();
            foreach (var keyword in detail.Errors.Keys)
            {
                errors.AddRange(Map(keyword, pointer, document));
            }
        }

        return errors
            .DistinctBy(e => (e.Path, e.Code))
            .Select(e => e with { Line = map.LineOf(e.Path) })
            .ToList();
    }

    private static IEnumerable<ProfileError> Map(string keyword, string pointer, JsonNode? document)
    {
        var path = ProfilePath.FromPointer(pointer, document);
        var schema = SchemaAt(pointer);
        switch (keyword)
        {
            // A `false` subschema: additionalProperties rejected this key.
            case "":
                yield return new ProfileError(path, ProfileErrorCodes.UnknownKey);
                break;
            case "type":
                yield return new ProfileError(path, ProfileErrorCodes.Type, Params("expected", schema?["type"]));
                break;
            case "enum":
                yield return new ProfileError(path, ProfileErrorCodes.Enum, Params("allowed", schema?["enum"]));
                break;
            case "required":
                var present = Resolve(document, pointer) as JsonObject;
                foreach (var name in schema?["required"]?.AsArray() ?? [])
                {
                    var key = name!.GetValue<string>();
                    if (present is null || !present.ContainsKey(key))
                    {
                        yield return new ProfileError(ProfilePath.Property(path, key), ProfileErrorCodes.Required);
                    }
                }

                break;
            case "minLength" or "minItems":
                yield return new ProfileError(path, ProfileErrorCodes.Empty);
                break;
            case "pattern":
                yield return new ProfileError(path, ProfileErrorCodes.Format);
                break;
            case "uniqueItems":
                yield return new ProfileError(path, ProfileErrorCodes.Duplicate);
                break;
            case "minimum":
                yield return new ProfileError(path, ProfileErrorCodes.Range, Params("min", schema?["minimum"]));
                break;

            // Applicators only summarize the errors of their subschemas, which are reported on their own.
            default:
                break;
        }
    }

    /// <summary>The schema node that applies at an instance location; the schema has no anyOf/oneOf, so it is unique.</summary>
    private static JsonObject? SchemaAt(string pointer)
    {
        JsonObject? node = Deref(Node);
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            if (node is null)
            {
                return null;
            }

            var segment = Unescape(raw);
            JsonNode? next = null;
            if (node["properties"] is JsonObject properties && properties.ContainsKey(segment))
            {
                next = properties[segment];
            }
            else if (node["items"] is JsonObject items && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                next = items;
            }
            else if (node["additionalProperties"] is JsonObject additional)
            {
                next = additional;
            }

            node = Deref(next as JsonObject);
        }

        return node;
    }

    private static JsonObject? Deref(JsonObject? node)
    {
        while (node?["$ref"] is JsonValue reference)
        {
            var target = reference.GetValue<string>();
            node = Resolve(Node, target.TrimStart('#')) as JsonObject;
        }

        return node;
    }

    private static JsonNode? Resolve(JsonNode? root, string pointer)
    {
        var node = root;
        foreach (var raw in pointer.Split('/').Skip(1))
        {
            var segment = Unescape(raw);
            node = node switch
            {
                JsonObject obj => obj[segment],
                JsonArray array when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                    && i < array.Count => array[i],
                _ => null,
            };
        }

        return node;
    }

    private static string Unescape(string segment) =>
        segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);

    private static Dictionary<string, object>? Params(string name, JsonNode? value) => value switch
    {
        null => null,
        JsonArray array => new() { [name] = string.Join(", ", array.Select(v => v?.ToString())) },
        JsonValue scalar when scalar.TryGetValue<long>(out var number) => new() { [name] = number },
        _ => new() { [name] = value.ToString() },
    };

    private static (JsonSchema, JsonObject) Load() =>
        (JsonSchema.FromText(Text), JsonNode.Parse(Text)!.AsObject());

    internal static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Factory.Domain.Profiles.{name}")
            ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
