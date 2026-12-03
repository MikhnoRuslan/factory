using System.Text.Json;
using System.Text.Json.Serialization;

namespace Factory.Domain.Readiness;

/// <summary>The items of a readiness check as they are stored (T-035).</summary>
public static class ReadinessJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string Write(IReadOnlyList<ReadinessItem> items) => JsonSerializer.Serialize(items, Options);

    public static string Write(ReadinessProgress progress) => JsonSerializer.Serialize(progress, Options);

    /// <summary>The stored progress of a running check; null when there is none or it is not readable.</summary>
    public static ReadinessProgress? ReadProgress(string? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ReadinessProgress>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The stored items; none when the JSON is missing or not readable (an older format).</summary>
    public static IReadOnlyList<ReadinessItem> Read(string? json)
    {
        if (json is null)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ReadinessItem>>(json, Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
