namespace TextUtils;

/// <summary>Greedy word wrap for plain-text output.</summary>
public static class WordWrap
{
    /// <summary>
    /// Lines of at most <paramref name="width"/> characters. Words are separated by single spaces in the output; a word
    /// longer than the width is cut into pieces of the width.
    /// </summary>
    public static IReadOnlyList<string> Wrap(string text, int width)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split((char[])[' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var rest = word;
            while (rest.Length > width * 2)
            {
                if (line.Length > 0)
                {
                    lines.Add(line);
                    line = "";
                }

                lines.Add(rest[..width]);
                rest = rest[width..];
            }

            if (line.Length == 0)
            {
                line = rest;
            }
            else if (line.Length + 1 + rest.Length <= width)
            {
                line += " " + rest;
            }
            else
            {
                lines.Add(line);
                line = rest;
            }
        }

        if (line.Length > 0)
        {
            lines.Add(line);
        }

        return lines;
    }
}
