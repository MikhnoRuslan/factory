using System.Net;
using System.Text;
using Microsoft.Extensions.Options;

namespace Factory.Notifications.Tests;

/// <summary>
/// Entra ID's token endpoint and Graph's sendMail as scripted answers. Every request is recorded with its body; the
/// token endpoint answers with <see cref="Token"/>, sendMail with the queued answers and then 202.
/// </summary>
public sealed class FakeGraph : HttpMessageHandler, IHttpClientFactory
{
    public const string TokenPath = "/tenant-1/oauth2/v2.0/token";
    public const string SendPath = "/v1.0/users/factory@acme.example/sendMail";

    private readonly Queue<Func<HttpResponseMessage>> _sendAnswers = new();

    public List<(string Path, string Body, string? Authorization, string? ContentType)> Requests { get; } = [];

    /// <summary>An unsigned JWT with the application role <c>Mail.Send</c>.</summary>
    public string Token { get; set; } = Jwt("""{"aud":"https://graph.microsoft.com","roles":["Mail.Send"]}""");

    public HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;

    public static NotificationOptions Options() => new()
    {
        Graph = new GraphMailOptions
        {
            Instance = "https://login.example/",
            Endpoint = "https://graph.example/",
            TenantId = "tenant-1",
            ClientId = "client-1",
            ClientSecret = "very-secret",
            Sender = "factory@acme.example",
        },
        FactoryUrl = "https://factory.acme.example",
    };

    public GraphMailSender Sender(NotificationOptions? options = null, TimeProvider? time = null) =>
        new(Microsoft.Extensions.Options.Options.Create(options ?? Options()), this, time ?? TimeProvider.System);

    public FakeGraph AnswerSend(HttpStatusCode status, string body = "", TimeSpan? retryAfter = null)
    {
        _sendAnswers.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is { } delay)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delay);
            }

            return response;
        });
        return this;
    }

    public IEnumerable<(string Path, string Body, string? Authorization, string? ContentType)> To(string path) => Requests.Where(r => r.Path == path);

    public static string Jwt(string payload) =>
        "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((path, body, request.Headers.Authorization?.ToString(), request.Content?.Headers.ContentType?.MediaType));

        if (path == TokenPath)
        {
            var json = TokenStatus == HttpStatusCode.OK
                ? $$"""{"token_type":"Bearer","expires_in":3599,"access_token":"{{Token}}"}"""
                : """{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided.\r\nTrace ID: 1"}""";
            return new HttpResponseMessage(TokenStatus) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        if (path == SendPath)
        {
            return _sendAnswers.Count > 0 ? _sendAnswers.Dequeue()() : new HttpResponseMessage(HttpStatusCode.Accepted);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

/// <summary>A sender that records the mails and fails when told to.</summary>
public sealed class FakeMailSender : IMailSender
{
    public List<MailMessage> Sent { get; } = [];

    public MailException? Failure { get; set; }

    public MailAccess Access { get; set; } = new(true);

    public Task SendAsync(MailMessage message, CancellationToken cancellationToken = default)
    {
        if (Failure is { } failure)
        {
            throw failure;
        }

        Sent.Add(message);
        return Task.CompletedTask;
    }

    public Task<MailAccess> CheckAsync(CancellationToken cancellationToken = default) =>
        Failure is { } failure ? throw failure : Task.FromResult(Access);
}

internal static class OptionsOf
{
    public static IOptions<NotificationOptions> Create(NotificationOptions options) => Microsoft.Extensions.Options.Options.Create(options);
}
