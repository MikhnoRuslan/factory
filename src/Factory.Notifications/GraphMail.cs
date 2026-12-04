using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Factory.Notifications;

/// <summary>A mail with an HTML body and a plain-text one for clients that do not show HTML.</summary>
public sealed record MailMessage(IReadOnlyList<string> To, string Subject, string Html, string Text);

/// <summary>
/// A mail could not be sent. <see cref="Permanent"/>: the request itself is wrong, another attempt would fail the same
/// way. <see cref="RetryAfter"/>: how long the service asked to wait.
/// </summary>
public sealed class MailException(string message, bool permanent = false, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public bool Permanent { get; } = permanent;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>What the app registration may do, read from its token: null when the token does not say.</summary>
public sealed record MailAccess(bool? CanSend);

/// <summary>Sends the factory's mail.</summary>
public interface IMailSender
{
    Task SendAsync(MailMessage message, CancellationToken cancellationToken = default);

    /// <summary>Gets a token without sending anything and reads whether it carries the permission to send.</summary>
    Task<MailAccess> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Microsoft Graph <c>sendMail</c> with the client credentials flow: a token for <c>https://graph.microsoft.com/.default</c>
/// from the app registration's secret (application permission <c>Mail.Send</c>), then
/// <c>POST /v1.0/users/{sender}/sendMail</c> with the mail in MIME, so it carries both an HTML and a text body. The token
/// is kept until shortly before it expires.
/// </summary>
public sealed class GraphMailSender(IOptions<NotificationOptions> options, IHttpClientFactory httpClients, TimeProvider time) : IMailSender, IDisposable
{
    public const string HttpClientName = "graph";

    /// <summary>A token this close to its expiry is not used again.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private (string Token, DateTimeOffset Until)? _token;

    private GraphMailOptions Graph => options.Value.Graph;

    public void Dispose() => _tokenLock.Dispose();

    public async Task SendAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        if (!options.Value.IsConfigured)
        {
            throw new MailException("Microsoft Graph is not configured: set Factory:Notifications:Graph.", permanent: true);
        }

        var sender = Graph.Sender!.Trim();
        var mime = MimeMail.Build(sender, message, Guid.NewGuid());
        var uri = new Uri(new Uri(EndpointRoot, "v1.0/"), $"users/{Uri.EscapeDataString(sender)}/sendMail");

        for (var attempt = 0; ; attempt++)
        {
            var token = await TokenAsync(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            // Graph takes a MIME mail as base64 text.
            request.Content = new StringContent(Convert.ToBase64String(Encoding.UTF8.GetBytes(mime)), Encoding.ASCII, "text/plain");

            using var response = await SendRawAsync(request, "Microsoft Graph", cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            // A token revoked before its time: get a new one once.
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                await ForgetAsync(token, cancellationToken);
                continue;
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new MailException(
                $"Microsoft Graph refused the mail from {sender}: {(int)response.StatusCode} {GraphError(text)}",
                permanent: response.StatusCode == HttpStatusCode.BadRequest,
                retryAfter: RetryAfter(response));
        }
    }

    public async Task<MailAccess> CheckAsync(CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        return new MailAccess(Roles(token) is { } roles ? roles.Contains("Mail.Send", StringComparer.Ordinal) : null);
    }

    private Uri EndpointRoot => new(Graph.Endpoint.TrimEnd('/') + "/");

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_token is { } cached && cached.Until > time.GetUtcNow())
            {
                return cached.Token;
            }

            var tenant = Uri.EscapeDataString(Graph.TenantId!.Trim());
            var uri = new Uri($"{Graph.Instance.TrimEnd('/')}/{tenant}/oauth2/v2.0/token");
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = Graph.ClientId!.Trim(),
                    ["client_secret"] = Graph.ClientSecret!,
                    ["scope"] = EndpointRoot + ".default",
                    ["grant_type"] = "client_credentials",
                }),
            };

            using var response = await SendRawAsync(request, "Entra ID", cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new MailException(
                    $"Entra ID gave no token to the app {Graph.ClientId}: {(int)response.StatusCode} {TokenError(text)}",
                    retryAfter: RetryAfter(response));
            }

            var json = Parse(text) as JsonObject;
            if (json?["access_token"] is not JsonValue value || !value.TryGetValue<string>(out var token) || token.Length == 0)
            {
                throw new MailException("Entra ID answered without an access token.");
            }

            var lifetime = json["expires_in"] is JsonValue expires && expires.TryGetValue<int>(out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(10);
            _token = (token, time.GetUtcNow() + lifetime - Margin);
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>Drops the cached token, unless another request already replaced the one that was refused.</summary>
    private async Task ForgetAsync(string refused, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_token?.Token == refused)
            {
                _token = null;
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, string service, CancellationToken cancellationToken)
    {
        var client = httpClients.CreateClient(HttpClientName);
        try
        {
            return await client.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new MailException($"{service} is unreachable at {request.RequestUri!.GetLeftPart(UriPartial.Authority)}: {e.Message}", inner: e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MailException($"{service} at {request.RequestUri!.GetLeftPart(UriPartial.Authority)} did not answer in time.", inner: e);
        }
    }

    /// <summary>The pause the service asked for, as seconds or as a date.</summary>
    private TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } when date > time.GetUtcNow() => date - time.GetUtcNow(),
        _ => null,
    };

    private static JsonNode? Parse(string text)
    {
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Graph's <c>{"error":{"code","message"}}</c>. A body of another shape (a proxy's page, an echo of the request) is
    /// not repeated: it could carry the mail or a token into the logs.
    /// </summary>
    private static string GraphError(string text) =>
        Parse(text) is JsonObject { } body && body["error"] is JsonObject error
            ? Short($"{error["code"]}: {error["message"]}")
            : "no details";

    /// <summary>The token endpoint's <c>{"error","error_description"}</c>; the description's first line is enough.</summary>
    private static string TokenError(string text) =>
        Parse(text) is JsonObject error && error["error"] is JsonValue code
            ? Short($"{code}: {error["error_description"]?.ToString().Split('\n')[0].Trim()}")
            : "no details";

    private static string Short(string text) => text.Length > 300 ? text[..300] : text;

    /// <summary>The application roles in the token's claims; null when the token is not a readable JWT.</summary>
    internal static IReadOnlyList<string>? Roles(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
            var claims = JsonNode.Parse(Convert.FromBase64String(payload)) as JsonObject;
            return claims?["roles"] is JsonArray roles ? [.. roles.Select(r => r?.ToString()).OfType<string>()] : [];
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>A mail in MIME (RFC 5322/2045): multipart/alternative with a text and an HTML part, both UTF-8 in base64.</summary>
public static class MimeMail
{
    public static string Build(string from, MailMessage message, Guid boundaryId)
    {
        var boundary = "factory-" + boundaryId.ToString("N", CultureInfo.InvariantCulture);
        var mime = new StringBuilder();
        mime.Append("From: ").Append(from).Append("\r\n");
        // One address per line: a long list stays under the header line limit.
        mime.Append("To: ").Append(string.Join(",\r\n ", message.To)).Append("\r\n");
        mime.Append("Subject: ").Append(EncodeHeader(message.Subject)).Append("\r\n");
        mime.Append("MIME-Version: 1.0\r\n");
        mime.Append("Content-Type: multipart/alternative; boundary=\"").Append(boundary).Append("\"\r\n");
        mime.Append("\r\n");
        Part(mime, boundary, "text/plain", message.Text);
        Part(mime, boundary, "text/html", message.Html);
        mime.Append("--").Append(boundary).Append("--\r\n");
        return mime.ToString();
    }

    /// <summary>
    /// A header value as UTF-8 encoded words (RFC 2047), each under the 75 characters a word may have, folded onto
    /// lines of their own. Line breaks in the value become spaces first.
    /// </summary>
    public static string EncodeHeader(string value)
    {
        var flat = value.ReplaceLineEndings(" ");
        var words = new List<string>();
        var chunk = new StringBuilder();
        var bytes = 0;
        foreach (var rune in flat.EnumerateRunes())
        {
            // 45 bytes are 60 base64 characters: with "=?UTF-8?B?" and "?=" a word stays within 75. The first word shares
            // its line with "Subject: ", so it takes 39 bytes (52 characters) and the line stays within 76.
            if (bytes + rune.Utf8SequenceLength > (words.Count == 0 ? 39 : 45))
            {
                words.Add(Word(chunk.ToString()));
                chunk.Clear();
                bytes = 0;
            }

            chunk.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }

        if (chunk.Length > 0 || words.Count == 0)
        {
            words.Add(Word(chunk.ToString()));
        }

        return string.Join("\r\n ", words);
    }

    private static string Word(string text) => "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";

    private static void Part(StringBuilder mime, string boundary, string type, string body)
    {
        mime.Append("--").Append(boundary).Append("\r\n");
        mime.Append("Content-Type: ").Append(type).Append("; charset=utf-8\r\n");
        mime.Append("Content-Transfer-Encoding: base64\r\n");
        mime.Append("\r\n");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(body));
        for (var i = 0; i < encoded.Length; i += 76)
        {
            mime.Append(encoded, i, Math.Min(76, encoded.Length - i)).Append("\r\n");
        }
    }
}
