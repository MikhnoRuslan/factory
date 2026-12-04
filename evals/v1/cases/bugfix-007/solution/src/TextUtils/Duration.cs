using System.Globalization;

namespace TextUtils;

/// <summary>Human durations like <c>1h 30m</c>.</summary>
public static class Duration
{
    /// <summary>Hours (<c>h</c>) and minutes (<c>m</c>), separated by spaces.</summary>
    public static TimeSpan Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var total = TimeSpan.Zero;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new FormatException("A duration needs at least one part.");
        }

        foreach (var part in parts)
        {
            if (part.Length < 2 || !int.TryParse(part[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                throw new FormatException($"'{part}' is not a duration part.");
            }

            total += char.ToLowerInvariant(part[^1]) switch
            {
                'h' => TimeSpan.FromHours(value),
                'm' => TimeSpan.FromMinutes(value),
                _ => throw new FormatException($"'{part[^1]}' is not a duration unit."),
            };
        }

        return total;
    }

    /// <summary>The shortest text <see cref="Parse"/> reads back: <c>1h 30m</c>, <c>45m</c>, <c>0m</c>.</summary>
    public static string Format(TimeSpan duration)
    {
        var hours = (int)duration.TotalHours;
        var minutes = duration.Minutes;
        if (hours == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{minutes}m");
        }

        return minutes == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}h")
            : string.Create(CultureInfo.InvariantCulture, $"{hours}h {minutes}m");
    }
}
