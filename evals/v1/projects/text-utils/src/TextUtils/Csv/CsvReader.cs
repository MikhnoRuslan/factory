namespace TextUtils.Csv;

/// <summary>Reads comma-separated text: one record per line, fields may be quoted.</summary>
public static class CsvReader
{
    public static IReadOnlyList<string[]> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var records = new List<string[]>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
            {
                continue;
            }

            records.Add(trimmed.Split(',').Select(field => field.Trim('"')).ToArray());
        }

        return records;
    }

    public static IReadOnlyList<string[]> ReadFile(string path) => Parse(File.ReadAllText(path));
}
