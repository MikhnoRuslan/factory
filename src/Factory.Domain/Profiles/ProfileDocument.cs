using System.Text.Json.Nodes;
using Factory.Domain.Pipeline;

namespace Factory.Domain.Profiles;

/// <summary>Defaults, merging and the canonical shape of a profile document (snake_case JSON, as in <c>factory.yaml</c>).</summary>
public static class ProfileDocument
{
    private static readonly Lazy<JsonObject> DefaultsDocument = new(() =>
        (JsonObject)YamlJson.Parse(ProfileSchema.ReadResource("defaults.yaml")).Root!);

    /// <summary>The factory defaults as a commented YAML file (embedded <c>defaults.yaml</c>).</summary>
    public static string DefaultsYaml => ProfileSchema.ReadResource("defaults.yaml");

    /// <summary>A fresh copy of the defaults.</summary>
    public static JsonObject Defaults() => (JsonObject)DefaultsDocument.Value.DeepClone();

    /// <summary>
    /// Fills what the project left out from the defaults: objects merge key by key, arrays and values replace. Then
    /// puts the document in canonical form: custom steps get their stage and switch, keys follow the schema order.
    /// </summary>
    public static JsonObject Complete(JsonObject document)
    {
        var merged = Defaults();
        Merge(merged, document);
        FillCustomSteps(merged);
        return (JsonObject)Order(merged, ProfileSchema.Node)!;
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (value is JsonObject sourceObject && target[key] is JsonObject targetObject)
            {
                Merge(targetObject, sourceObject);
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }

    private static void FillCustomSteps(JsonObject document)
    {
        foreach (var step in document["custom_steps"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if (!step.ContainsKey("stage")
                && step["after"]?.GetValue<string>() is { } after
                && BuiltinStep.TryParse(after, out var kind))
            {
                step["stage"] = Stages.Of(kind).ToString().ToLowerInvariant();
            }

            if (!step.ContainsKey("enabled"))
            {
                step["enabled"] = true;
            }
        }
    }

    /// <summary>A copy with object keys in schema order (unknown ones, like env names, keep their order after them).</summary>
    private static JsonNode? Order(JsonNode? node, JsonObject? schema)
    {
        schema = Deref(schema);
        switch (node)
        {
            case JsonObject obj:
                var ordered = new JsonObject();
                var properties = schema?["properties"] as JsonObject;
                var known = properties?.Select(p => p.Key).Where(obj.ContainsKey) ?? [];
                foreach (var key in known.Concat(obj.Select(p => p.Key).Where(k => properties?.ContainsKey(k) != true)))
                {
                    var child = properties?[key] as JsonObject ?? schema?["additionalProperties"] as JsonObject;
                    ordered[key] = Order(obj[key], child);
                }

                return ordered;
            case JsonArray array:
                return new JsonArray([.. array.Select(item => Order(item, schema?["items"] as JsonObject))]);
            default:
                return node?.DeepClone();
        }
    }

    private static JsonObject? Deref(JsonObject? schema)
    {
        while (schema?["$ref"] is JsonValue reference)
        {
            var name = reference.GetValue<string>().Split('/')[^1];
            schema = ProfileSchema.Node["$defs"]?[name] as JsonObject;
        }

        return schema;
    }
}
