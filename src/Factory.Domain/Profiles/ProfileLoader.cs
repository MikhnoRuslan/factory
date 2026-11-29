using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Domain.Profiles;

/// <summary>
/// A loaded profile: the canonical document (defaults filled in, schema key order) to store and export, and the
/// typed view for the factory. Both are null when there are errors.
/// </summary>
public sealed record ProfileResult(JsonObject? Document, FactoryProfile? Profile, IReadOnlyList<ProfileError> Errors)
{
    public bool IsValid => Errors.Count == 0;

    /// <summary>Lines of the source file, for errors found after loading (missing files on import).</summary>
    internal SourceMap Map { get; init; } = SourceMap.Empty;

    internal static ProfileResult Failed(IReadOnlyList<ProfileError> errors) => new(null, null, errors);
}

/// <summary>
/// Turns <c>factory.yaml</c> text, a document saved in the UI, or a stored profile into a validated profile:
/// YAML → format migration → JSON Schema and secret scan → defaults → rules (ADR-0009).
/// </summary>
public static class ProfileLoader
{
    public static ProfileResult FromYaml(string yaml, ProfileFormat? format = null)
    {
        var (root, map, errors) = YamlJson.Parse(yaml);
        var result = errors.Count > 0 ? ProfileResult.Failed(errors) : Load(root, map, format ?? ProfileFormat.Default);
        return result with { Map = map };
    }

    /// <summary>A document in the <c>factory.yaml</c> shape as JSON: a profile saved in the UI or read from Factory DB.</summary>
    public static ProfileResult FromJson(string json, ProfileFormat? format = null)
    {
        JsonNode? root;
        try
        {
            // Same limits as YAML: a repeated key is an error, not "the last one wins".
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = YamlJson.MaxDepth,
            });
        }
        catch (System.Text.Json.JsonException e)
        {
            return ProfileResult.Failed([new ProfileError("", ProfileErrorCodes.YamlSyntax, new Dictionary<string, object> { ["message"] = e.Message })]);
        }

        return Load(root, SourceMap.Empty, format ?? ProfileFormat.Default);
    }

    /// <summary>The factory defaults, for a project without <c>.factory/</c>.</summary>
    public static ProfileResult Defaults() => Load(ProfileDocument.Defaults(), SourceMap.Empty, ProfileFormat.Default);

    /// <summary>A copy where whole numbers are integers: <c>2.0</c> from JSON gets the checks of <c>2</c>.</summary>
    private static JsonNode? NormalizeNumbers(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, NormalizeNumbers(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(NormalizeNumbers)]),
        JsonValue value when value.GetValueKind() == JsonValueKind.Number
            && !value.TryGetValue<long>(out _)
            && value.TryGetValue<double>(out var number)
            && number == Math.Floor(number)
            && Math.Abs(number) < 9e15 => JsonValue.Create((long)number),
        _ => node?.DeepClone(),
    };

    private static ProfileResult Load(JsonNode? root, SourceMap map, ProfileFormat format)
    {
        root = NormalizeNumbers(root);
        if (root is JsonObject document && format.Upgrade(document) is { } versionError)
        {
            return ProfileResult.Failed([versionError with { Line = map.LineOf(versionError.Path) }]);
        }

        // A secret is reported even when the shape is wrong: it must not get past a "fix the typo, retry" round.
        var errors = ProfileSchema.Validate(root, map).Concat(SecretScanner.ScanDocument(root, map)).ToList();
        if (errors.Count > 0)
        {
            return ProfileResult.Failed(errors);
        }

        var complete = ProfileDocument.Complete((JsonObject)root!);
        FactoryProfile profile;
        try
        {
            profile = FactoryProfile.FromDocument(complete);
        }
        catch (System.Text.Json.JsonException e)
        {
            // The schema checked the shape, so only a number too large for its field gets here.
            var path = (e.Path ?? "$").TrimStart('$').TrimStart('.');
            return ProfileResult.Failed([new ProfileError(path, ProfileErrorCodes.Range, null, map.LineOf(path))]);
        }

        var ruleErrors = ProfileRules.Validate(profile)
            .Select(e => e with { Line = map.LineOf(e.Path) })
            .ToList();
        return ruleErrors.Count > 0 ? ProfileResult.Failed(ruleErrors) : new ProfileResult(complete, profile, []);
    }
}
