using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Factory.Domain;
using Factory.Domain.Memory;
using Factory.Workspace;

namespace Factory.AgentRunner.Memory;

/// <summary>
/// Checks an agent's evidence by code before the curator sees it (ADR-0018): a doc is in the step's commit and
/// contains the quote; <c>file:line</c> points at existing lines of the commit, and the quote (when given) is on them;
/// a ticket is the task's own and has the quote; a log quote is in what the step's tools returned. Evidence that does
/// not hold is left out; a candidate left with none is a guess.
/// </summary>
/// <param name="readFile">A repository file as the step's commit holds it, or null when there is none.</param>
/// <param name="task">The task, for its ticket.</param>
/// <param name="logs">The raw logs (<c>.jsonl.gz</c>) of the step's attempt.</param>
/// <param name="repoUrl">The project's repository, whose host a link to the task's GitHub issue must be on.</param>
public sealed partial class EvidenceVerifier(
    Func<string, CancellationToken, Task<string?>> readFile, FactoryTask task, IReadOnlyList<string> logs, string? repoUrl = null)
{
    /// <summary>Between two pieces of tool output: not whitespace, so a quote cannot run from one piece into the next.</summary>
    private const char Apart = '\0';

    private const int MaxFileChars = 2 * 1024 * 1024;
    private const int MaxLogChars = 64 * 1024 * 1024;
    private const int MaxLogLine = 8 * 1024 * 1024;
    private const int MinQuote = 4;

    private string? _log;

    /// <summary>Files read from git at the step's commit: what is ignored, outside the repository or behind a link is not there.</summary>
    public static EvidenceVerifier AtCommit(
        WorkspaceManager git, TaskWorkspace workspace, string commit, FactoryTask task, IReadOnlyList<string> logs, string? repoUrl) =>
        new((path, cancellationToken) => git.ReadAtAsync(workspace, commit, path, cancellationToken), task, logs, repoUrl);

    public async Task<IReadOnlyList<Evidence>> VerifyAsync(IEnumerable<Evidence> evidence, CancellationToken cancellationToken)
    {
        var held = new List<Evidence>();
        foreach (var item in evidence)
        {
            if (await HoldsAsync(item, cancellationToken))
            {
                held.Add(item);
            }
        }

        return held;
    }

    public async Task<bool> HoldsAsync(Evidence evidence, CancellationToken cancellationToken)
    {
        var quote = Normalize(evidence.Quote ?? "");
        return evidence.Kind switch
        {
            EvidenceKind.Doc => quote.Length >= MinQuote && await ReadFileAsync(evidence.Ref, cancellationToken) is { } text
                && Normalize(text).Contains(quote, StringComparison.Ordinal),
            EvidenceKind.Code => await CodeHoldsAsync(evidence.Ref, quote, cancellationToken),
            EvidenceKind.Ticket => quote.Length >= MinQuote && IsTasksTicket(evidence.Ref)
                && Normalize(task.Title + "\n" + task.Description).Contains(quote, StringComparison.Ordinal),
            EvidenceKind.Log => quote.Length >= MinQuote && Normalize(Log()).Contains(quote, StringComparison.Ordinal),

            // A human is evidence only where the factory itself recorded the human; a PR comment comes from the SCM.
            _ => false,
        };
    }

    private async Task<bool> CodeHoldsAsync(string reference, string quote, CancellationToken cancellationToken)
    {
        var match = CodeRef().Match(reference.Trim());
        if (!match.Success || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var first))
        {
            return false;
        }

        var last = first;
        if ((match.Groups["end"].Success && !int.TryParse(match.Groups["end"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out last))
            || first < 1 || last < first
            || await ReadFileAsync(match.Groups["path"].Value, cancellationToken) is not { } text)
        {
            return false;
        }

        // A last line break ends the last line; it does not start one more.
        var lines = text.EndsWith('\n') ? text[..^1].Split('\n') : text.Split('\n');
        if (last > lines.Length)
        {
            return false;
        }

        // The quote must be on the lines the reference names, not anywhere in the file.
        return quote.Length == 0 || Normalize(string.Join('\n', lines[(first - 1)..last])).Contains(quote, StringComparison.Ordinal);
    }

    /// <summary>A file of the repository by its relative path; nothing outside it, in <c>.git</c> or in the run folder.</summary>
    private async Task<string?> ReadFileAsync(string reference, CancellationToken cancellationToken)
    {
        if (RepositoryPath(reference) is not { } path)
        {
            return null;
        }

        var text = await readFile(path, cancellationToken);
        return text is null || text.Length > MaxFileChars ? null : text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>The reference as a path inside the repository, or null when it leaves it or names a place agents cannot cite.</summary>
    public static string? RepositoryPath(string reference)
    {
        var relative = reference.Trim().Replace('\\', '/');
        while (relative.StartsWith("./", StringComparison.Ordinal))
        {
            relative = relative[2..];
        }

        var parts = relative.Split('/');
        return relative.Length == 0 || relative[0] is '/' or '-' || relative.Contains(':', StringComparison.Ordinal)
            || parts.Any(p => p is "" or "." or ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase))
            || parts[0].Equals(WorkspaceManager.RunFolder, StringComparison.OrdinalIgnoreCase)
            ? null
            : relative;
    }

    /// <summary>
    /// The task's own ticket: its reference as stored, a link whose last segment is it, and for a GitHub issue
    /// <c>owner/repo#N</c> also <c>#N</c> and the issue's link. A task without a ticket has none to cite.
    /// </summary>
    private bool IsTasksTicket(string reference)
    {
        if (task.ExternalRef is not { Length: > 0 } external)
        {
            return false;
        }

        var value = reference.Trim();
        if (value.Equals(external, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var issue = GitHubIssue().Match(external);
        if (issue.Success && value == "#" + issue.Groups["number"].Value)
        {
            return true;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return false;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return issue.Success
            ? Uri.TryCreate(repoUrl, UriKind.Absolute, out var repository) && uri.Host.Equals(repository.Host, StringComparison.OrdinalIgnoreCase)
                && path.Equals($"/{issue.Groups["repo"].Value}/issues/{issue.Groups["number"].Value}", StringComparison.OrdinalIgnoreCase)
            : path[(path.LastIndexOf('/') + 1)..].Equals(external, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What the step's tools returned (Claude's <c>tool_result</c>, Codex's command and tool output), however the CLI
    /// escaped it. The agent's own messages are not evidence: an agent could quote itself.
    /// </summary>
    private string Log()
    {
        if (_log is not null)
        {
            return _log;
        }

        var text = new StringBuilder();
        foreach (var path in logs.Where(File.Exists))
        {
            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            while (text.Length < MaxLogChars && ReadLine(reader) is { } line)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                try
                {
                    using var json = JsonDocument.Parse(line);
                    ToolOutput(json.RootElement, text);
                }
                catch (JsonException)
                {
                    // A line the CLI printed outside its JSON stream is not a tool's output.
                }
            }
        }

        return _log = text.ToString();
    }

    /// <summary>One line, or an empty one in place of a line longer than <see cref="MaxLogLine"/>; null at the end.</summary>
    private static string? ReadLine(StreamReader reader)
    {
        var line = new StringBuilder();
        var tooLong = false;
        int next;
        while ((next = reader.Read()) >= 0 && next != '\n')
        {
            if (line.Length < MaxLogLine)
            {
                line.Append((char)next);
            }
            else
            {
                tooLong = true;
            }
        }

        return next < 0 && line.Length == 0 && !tooLong ? null : tooLong ? "" : line.ToString();
    }

    private static void ToolOutput(JsonElement root, StringBuilder text)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        // Claude: {"type":"user","message":{"content":[{"type":"tool_result","content":...}]}}
        if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "user"
            && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
                    && kind.GetString() == "tool_result" && item.TryGetProperty("content", out var result))
                {
                    Strings(result, text);
                }
            }
        }

        // Codex: {"type":"item.completed","item":{"type":"command_execution","aggregated_output":...}} and MCP tool calls.
        if (root.TryGetProperty("item", out var codex) && codex.ValueKind == JsonValueKind.Object
            && codex.TryGetProperty("type", out var itemType) && itemType.ValueKind == JsonValueKind.String)
        {
            switch (itemType.GetString())
            {
                case "command_execution" when codex.TryGetProperty("aggregated_output", out var output):
                    Strings(output, text);
                    break;
                case "mcp_tool_call" when codex.TryGetProperty("result", out var output):
                    Strings(output, text);
                    break;
            }
        }
    }

    private static void Strings(JsonElement element, StringBuilder text)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var value = element.GetString()!;
                // Tool results often carry JSON in a string: its strings count too.
                if (value.Length > 1 && value[0] is '{' or '[')
                {
                    try
                    {
                        using var inner = JsonDocument.Parse(value);
                        Strings(inner.RootElement, text);
                        break;
                    }
                    catch (JsonException)
                    {
                    }
                }

                text.Append(value).Append(Apart);
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Strings(property.Value, text);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Strings(item, text);
                }

                break;
        }
    }

    /// <summary>Whitespace runs as one space: a quote copied across a line break still matches.</summary>
    public static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(?<path>.+?):(?<line>\d{1,9})(?:-(?<end>\d{1,9}))?$")]
    private static partial Regex CodeRef();

    [GeneratedRegex(@"^(?<repo>[^/#\s]+/[^/#\s]+)#(?<number>\d+)$")]
    private static partial Regex GitHubIssue();
}
