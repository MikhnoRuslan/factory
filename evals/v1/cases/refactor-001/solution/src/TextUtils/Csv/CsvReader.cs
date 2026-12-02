using System.Text;

namespace TextUtils.Csv;

/// <summary>Reads comma-separated text: one record per line, fields may be quoted.</summary>
public static class CsvReader
{
    public static IReadOnlyList<string[]> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Read(new StringReader(text)).ToList();
    }

    public static IReadOnlyList<string[]> ReadFile(string path)
    {
        using var reader = new StreamReader(path);
        return Read(reader).ToList();
    }

    /// <summary>The records, read only as far as they are enumerated. Lines end at LF; a CR before it is dropped.</summary>
    public static IEnumerable<string[]> Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return Records(reader);
    }

    private static IEnumerable<string[]> Records(TextReader reader)
    {
        var line = new StringBuilder();
        while (true)
        {
            var c = reader.Read();
            if (c != -1 && c != '\n')
            {
                line.Append((char)c);
                continue;
            }

            var trimmed = line.ToString().TrimEnd('\r');
            line.Clear();
            if (trimmed.Length > 0)
            {
                yield return trimmed.Split(',').Select(field => field.Trim('"')).ToArray();
            }

            if (c == -1)
            {
                yield break;
            }
        }
    }
}
