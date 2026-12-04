using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Factory.Scm.Intake.Jira;

/// <summary>
/// Jira Cloud through its REST API v3 with basic authentication (account e-mail and API token). Descriptions and
/// comments are ADF documents (<see cref="Adf"/>).
/// </summary>
public sealed partial class JiraCloudClient(IOptions<JiraOptions> options, IHttpClientFactory httpClients) : IJiraClient
{
    public const string HttpClientName = "jira";

    private const int PageSize = 100;
    private const int MaxPages = 10;

    private readonly JiraOptions _options = options.Value;
    private string? _myself;

    public Uri? Site =>
        !string.IsNullOrWhiteSpace(_options.Email) && !string.IsNullOrWhiteSpace(_options.Token)
        && Uri.TryCreate(_options.Site?.Trim(), UriKind.Absolute, out var site) && site.Scheme == Uri.UriSchemeHttps
            ? new Uri(site.GetLeftPart(UriPartial.Authority) + "/")
            : null;

    public async Task<IReadOnlyList<JiraIssue>> SearchAsync(string jql, int limit, CancellationToken cancellationToken = default)
    {
        var issues = new List<JiraIssue>();
        string? next = null;
        for (var page = 0; page < MaxPages && issues.Count < limit; page++)
        {
            var request = new JsonObject
            {
                ["jql"] = jql,
                ["maxResults"] = Math.Min(PageSize, limit - issues.Count),
                ["fields"] = new JsonArray("summary", "description", "labels", "status"),
            };
            if (next is not null)
            {
                request["nextPageToken"] = next;
            }

            var result = await SendAsync(HttpMethod.Post, "rest/api/3/search/jql", request, cancellationToken);
            if (result?["issues"] is not JsonArray found)
            {
                throw new JiraException("Jira returned no issue list for the search.");
            }

            issues.AddRange(found.OfType<JsonObject>().Select(ReadIssue));
            next = result["nextPageToken"]?.GetValue<string>();
            if (next is null || result["isLast"]?.GetValue<bool>() == true || found.Count == 0)
            {
                break;
            }
        }

        return issues;
    }

    public async Task<JiraIssue?> GetIssueAsync(string key, CancellationToken cancellationToken = default)
    {
        var response = await TrySendAsync(HttpMethod.Get,
            $"rest/api/3/issue/{Uri.EscapeDataString(key)}?fields=summary,description,labels,status", null, cancellationToken);
        return response.Status switch
        {
            HttpStatusCode.NotFound => null,
            _ when (int)response.Status is >= 200 and < 300 && response.Body is JsonObject issue => ReadIssue(issue),
            _ => throw Failure($"read issue {key}", response),
        };
    }

    /// <summary>Newest first, so the replies after the factory's latest comment are read even on a long thread.</summary>
    public async Task<IReadOnlyList<JiraComment>> ListCommentsAsync(string key, CancellationToken cancellationToken = default)
    {
        var comments = new List<JiraComment>();
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await SendAsync(HttpMethod.Get,
                $"rest/api/3/issue/{Uri.EscapeDataString(key)}/comment?orderBy=-created&startAt={comments.Count.ToString(CultureInfo.InvariantCulture)}&maxResults={PageSize.ToString(CultureInfo.InvariantCulture)}",
                null, cancellationToken);
            if (result?["comments"] is not JsonArray found)
            {
                throw new JiraException($"Jira returned no comment list for {key}.");
            }

            comments.AddRange(found.OfType<JsonObject>().Select(ReadComment));
            var total = result["total"] is JsonValue t && t.TryGetValue<int>(out var count) ? count : comments.Count;
            if (found.Count == 0 || comments.Count >= total)
            {
                break;
            }
        }

        // Ordered by id too: an id is assigned in the order comments were written.
        return [.. comments.OrderBy(c => c.Id)];
    }

    public async Task<JiraComment> AddCommentAsync(string key, JsonObject body, CancellationToken cancellationToken = default) =>
        ReadComment(await SendAsync(HttpMethod.Post, $"rest/api/3/issue/{Uri.EscapeDataString(key)}/comment",
            new JsonObject { ["body"] = body }, cancellationToken) as JsonObject ?? throw new JiraException("Jira returned an empty comment."));

    public async Task UpdateLabelsAsync(
        string key, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken cancellationToken = default)
    {
        var operations = new JsonArray();
        foreach (var label in remove.Except(add, StringComparer.Ordinal))
        {
            operations.Add(new JsonObject { ["remove"] = label });
        }

        foreach (var label in add)
        {
            operations.Add(new JsonObject { ["add"] = label });
        }

        if (operations.Count == 0)
        {
            return;
        }

        // notifyUsers=false would need admin rights; a label edit is a quiet change anyway.
        await SendAsync(HttpMethod.Put, $"rest/api/3/issue/{Uri.EscapeDataString(key)}",
            new JsonObject { ["update"] = new JsonObject { ["labels"] = operations } }, cancellationToken);
    }

    public async Task<bool> TransitionToAsync(string key, string status, CancellationToken cancellationToken = default)
    {
        var path = $"rest/api/3/issue/{Uri.EscapeDataString(key)}/transitions";
        var transitions = (await SendAsync(HttpMethod.Get, path, null, cancellationToken))?["transitions"] as JsonArray ?? [];
        var transition = transitions.OfType<JsonObject>()
            .FirstOrDefault(t => string.Equals(t["to"]?["name"]?.GetValue<string>(), status, StringComparison.OrdinalIgnoreCase));
        if (transition?["id"]?.GetValue<string>() is { } id)
        {
            await SendAsync(HttpMethod.Post, path, new JsonObject { ["transition"] = new JsonObject { ["id"] = id } }, cancellationToken);
            return true;
        }

        var issue = await SendAsync(HttpMethod.Get, $"rest/api/3/issue/{Uri.EscapeDataString(key)}?fields=status", null, cancellationToken);
        return string.Equals(issue?["fields"]?["status"]?["name"]?.GetValue<string>(), status, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<JiraProject?> GetProjectAsync(string key, CancellationToken cancellationToken = default)
    {
        var response = await TrySendAsync(HttpMethod.Get, $"rest/api/3/project/{Uri.EscapeDataString(key)}", null, cancellationToken);
        return response.Status switch
        {
            HttpStatusCode.NotFound => null,
            _ when (int)response.Status is >= 200 and < 300 => new JiraProject(
                response.Body?["key"]?.GetValue<string>() ?? key, response.Body?["name"]?.GetValue<string>() ?? key),
            _ => throw Failure($"read project {key}", response),
        };
    }

    public async Task<string> MyselfAsync(CancellationToken cancellationToken = default) =>
        _myself ??= (await SendAsync(HttpMethod.Get, "rest/api/3/myself", null, cancellationToken))?["accountId"]?.GetValue<string>()
            ?? throw new JiraException("Jira did not say whose the credentials are.");

    private static JiraIssue ReadIssue(JsonObject issue)
    {
        var fields = issue["fields"] as JsonObject;
        return new JiraIssue(
            issue["key"]?.GetValue<string>() ?? throw new JiraException("Jira returned an issue without a key."),
            fields?["summary"]?.GetValue<string>() ?? "",
            Adf.ToText(fields?["description"]),
            fields?["labels"] is JsonArray labels ? [.. labels.Select(l => l?.GetValue<string>()).OfType<string>()] : [],
            fields?["status"]?["statusCategory"]?["key"]?.GetValue<string>());
    }

    private static JiraComment ReadComment(JsonObject comment) => new(
        long.Parse(comment["id"]?.GetValue<string>() ?? throw new JiraException("Jira returned a comment without an id."), CultureInfo.InvariantCulture),
        comment["author"]?["accountId"]?.GetValue<string>() ?? "",
        comment["author"]?["displayName"]?.GetValue<string>() ?? "",
        comment["author"]?["accountType"]?.GetValue<string>() == "app",
        Adf.ToText(comment["body"]),
        ParseTime(comment["created"]?.GetValue<string>()));

    /// <summary>Jira writes <c>2026-12-04T10:15:30.000+0000</c>: an offset without a colon.</summary>
    internal static DateTimeOffset ParseTime(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return DateTimeOffset.MinValue;
        }

        var normalized = OffsetWithoutColon().Replace(value, "$1:$2");
        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time
            : DateTimeOffset.MinValue;
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var response = await TrySendAsync(method, path, body, cancellationToken);
        return (int)response.Status is >= 200 and < 300
            ? response.Body
            : throw Failure($"{method} {path}", response);
    }

    private async Task<Response> TrySendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        var site = Site ?? throw new JiraException(
            $"Jira is not configured: set {JiraOptions.Section}:Site (https), :Email and :Token (environment variables Factory__Jira__Site, Factory__Jira__Email, Factory__Jira__Token).");
        var uri = new Uri(site, path);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Email!.Trim()}:{_options.Token!.Trim()}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("dark-factory", "1.0"));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var client = httpClients.CreateClient(HttpClientName);
        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonNode? json = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    json = JsonNode.Parse(text);
                }
                catch (System.Text.Json.JsonException)
                {
                    json = new JsonObject { ["errorMessages"] = new JsonArray(text.Length > 300 ? text[..300] : text) };
                }
            }

            return new Response(response.StatusCode, json);
        }
        catch (HttpRequestException e)
        {
            throw new JiraException($"Jira is unreachable at {site.GetLeftPart(UriPartial.Authority)}: {e.Message}", null, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new JiraException($"Jira at {site.GetLeftPart(UriPartial.Authority)} did not answer in time.", null, e);
        }
    }

    private static JiraException Failure(string action, Response response) =>
        new($"Jira could not {action}: {(int)response.Status} {ErrorText(response.Body)}", response.Status);

    /// <summary>Jira's <c>errorMessages</c> plus its field <c>errors</c>.</summary>
    private static string ErrorText(JsonNode? body)
    {
        var parts = new List<string>();
        if (body?["errorMessages"] is JsonArray messages)
        {
            parts.AddRange(messages.Select(m => m?.ToString()).OfType<string>());
        }

        if (body?["errors"] is JsonObject errors)
        {
            parts.AddRange(errors.Select(e => $"{e.Key}: {e.Value}"));
        }

        return parts.Count == 0 ? "no details" : string.Join("; ", parts);
    }

    private sealed record Response(HttpStatusCode Status, JsonNode? Body);

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$")]
    private static partial Regex OffsetWithoutColon();
}
