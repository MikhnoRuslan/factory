using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Domain.Profiles;

/// <summary>
/// A profile problem as a code with the path to the field (<c>custom_steps[0].after</c>), so the UI renders it in the
/// current language. <see cref="Line"/> points into <c>factory.yaml</c> (or into the file named by
/// <see cref="Path"/> for <see cref="ProfileErrorCodes.SecretFound"/>) when the profile came from a file.
/// </summary>
public sealed record ProfileError(string Path, string Code, IReadOnlyDictionary<string, object>? Params = null, int? Line = null)
{
    public override string ToString()
    {
        var at = Line is { } line ? $"{Path} (line {line})" : Path;
        var details = Params is { Count: > 0 } ? " " + string.Join(", ", Params.Select(p => $"{p.Key}={p.Value}")) : "";
        return $"{at}: {Code}{details}";
    }

    /// <summary>Errors as stored and sent to the UI: <c>[{"path", "code", "params", "line"}]</c>.</summary>
    public static string ToJson(IEnumerable<ProfileError> errors) => JsonSerializer.Serialize(errors, JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>Error codes; the ones shared with the settings screen match <c>ValidationCode</c> in the UI contract.</summary>
public static class ProfileErrorCodes
{
    // File and format.
    public const string YamlSyntax = "yaml_syntax";
    public const string DuplicateKey = "duplicate_key";
    public const string VersionUnsupported = "version_unsupported";

    // Schema.
    public const string UnknownKey = "unknown_key";
    public const string Type = "type";
    public const string Required = "required";
    public const string Enum = "enum";
    public const string Empty = "empty";
    public const string Format = "format";
    public const string Duplicate = "duplicate";

    // Rules (shared with the settings screen).
    public const string Range = "range";
    public const string FundamentalStep = "fundamental_step";
    public const string GateMandatory = "gate_mandatory";
    public const string ReviewerLogin = "reviewer_login";
    public const string SameModel = "same_model";
    public const string BranchTemplateKey = "branch_template_key";
    public const string BranchTemplateInvalid = "branch_template_invalid";
    public const string LabelInvalid = "label_invalid";
    public const string LabelDuplicate = "label_duplicate";

    /// <summary>
    /// A blank forbidden path from the settings screen: the schema's <c>empty</c> as the screen words it. Blank and
    /// repeated paths are not a rule of the loader, so stored profiles that have them still load (they match nothing).
    /// </summary>
    public const string ForbiddenPathEmpty = "forbidden_path_empty";
    public const string NameRequired = "name_required";
    public const string NameFormat = "name_format";
    public const string NameUnique = "name_unique";
    public const string UnknownStep = "unknown_step";
    public const string AfterOutsideStage = "after_outside_stage";
    public const string PromptRequired = "prompt_required";
    public const string CommandRequired = "command_required";

    /// <summary>Plan approval is a gate for a human: no hooks or skills attach to it.</summary>
    public const string HumanGate = "human_gate";

    // Import.
    public const string FileMissing = "file_missing";
    public const string SecretFound = "secret_found";
}
