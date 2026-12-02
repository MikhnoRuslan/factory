using System.Globalization;
using System.Text;

namespace TextUtils;

/// <summary>Human durations like <c>1d 2h 30m 15s</c>.</summary>
public static class Duration
{
    /// <summary>Days (<c>d</c>), hours (<c>h</c>), minutes (<c>m</c>) and seconds (<c>s</c>), each at most once, in any order.</summary>
    public static TimeSpan Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var total = TimeSpan.Zero;
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new FormatException("A duration needs at least one part.");
        }

        var seen = new HashSet<char>();
        foreach (var part in parts)
        {
            if (part.Length < 2 || !int.TryParse(part[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                throw new FormatException($"'{part}' is not a duration part.");
            }

            var unit = part[^1];
            if (!seen.Add(unit))
            {
                throw new FormatException($"'{unit}' is given twice.");
            }

            total += unit switch
            {
                'd' => TimeSpan.FromDays(value),
                'h' => TimeSpan.FromHours(value),
                'm' => TimeSpan.FromMinutes(value),
                's' => TimeSpan.FromSeconds(value),
                _ => throw new FormatException($"'{unit}' is not a duration unit."),
            };
        }

        return total;
    }

    /// <summary>The shortest text <see cref="Parse"/> reads back: <c>1d 2h</c>, <c>45s</c>, <c>0m</c>.</summary>
    public static string Format(TimeSpan duration)
    {
        var parts = new List<string>();
        Add(parts, (int)duration.TotalDays, 'd');
        Add(parts, duration.Hours, 'h');
        Add(parts, duration.Minutes, 'm');
        Add(parts, duration.Seconds, 's');
        return parts.Count == 0 ? "0m" : string.Join(' ', parts);
    }

    private static void Add(List<string> parts, int value, char unit)
    {
        if (value != 0)
        {
            parts.Add(new StringBuilder().Append(value.ToString(CultureInfo.InvariantCulture)).Append(unit).ToString());
        }
    }
}
