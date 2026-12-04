using System.Net;
using System.Text;

namespace Factory.Notifications.Tests;

/// <summary>A clock the test moves.</summary>
internal sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Microsoft Graph sendMail with the client credentials flow, against a scripted Entra ID and Graph.</summary>
public sealed class GraphMailSenderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly MailMessage Mail = new(["alice@acme.example", "bob@acme.example"], "[orders-api] Retry payments: plan to approve", "<p>Plan</p>", "Plan");

    [Fact]
    public async Task Sends_the_mail_as_base64_mime_with_a_client_credentials_token()
    {
        var graph = new FakeGraph();

        await graph.Sender().SendAsync(Mail, Ct);

        var token = Assert.Single(graph.To(FakeGraph.TokenPath));
        Assert.Contains("grant_type=client_credentials", token.Body, StringComparison.Ordinal);
        Assert.Contains("client_id=client-1", token.Body, StringComparison.Ordinal);
        Assert.Contains("scope=https%3A%2F%2Fgraph.example%2F.default", token.Body, StringComparison.Ordinal);
        var send = Assert.Single(graph.To(FakeGraph.SendPath));
        Assert.Equal("Bearer " + graph.Token, send.Authorization);
        Assert.Equal("text/plain", send.ContentType);
        var mime = Encoding.UTF8.GetString(Convert.FromBase64String(send.Body));
        Assert.Contains("To: alice@acme.example,\r\n bob@acme.example\r\n", mime, StringComparison.Ordinal);
        Assert.Contains("Content-Type: multipart/alternative;", mime, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain; charset=utf-8", mime, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/html; charset=utf-8", mime, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", mime, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Keeps_the_token_until_shortly_before_it_expires()
    {
        var graph = new FakeGraph();
        var time = new ManualTime(DateTimeOffset.Parse("2026-12-04T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var sender = graph.Sender(time: time);

        await sender.SendAsync(Mail, Ct);
        time.Advance(TimeSpan.FromMinutes(50));
        await sender.SendAsync(Mail, Ct);
        time.Advance(TimeSpan.FromMinutes(6));
        await sender.SendAsync(Mail, Ct);

        Assert.Equal(2, graph.To(FakeGraph.TokenPath).Count());
        Assert.Equal(3, graph.To(FakeGraph.SendPath).Count());
    }

    [Fact]
    public async Task A_rejected_token_is_replaced_once()
    {
        var graph = new FakeGraph().AnswerSend(HttpStatusCode.Unauthorized);

        await graph.Sender().SendAsync(Mail, Ct);

        Assert.Equal(2, graph.To(FakeGraph.TokenPath).Count());
        Assert.Equal(2, graph.To(FakeGraph.SendPath).Count());
    }

    [Fact]
    public async Task Throttling_says_how_long_to_wait_and_a_bad_request_is_permanent()
    {
        var graph = new FakeGraph()
            .AnswerSend(HttpStatusCode.TooManyRequests, """{"error":{"code":"ApplicationThrottled","message":"Slow down"}}""", TimeSpan.FromMinutes(3))
            .AnswerSend(HttpStatusCode.BadRequest, """{"error":{"code":"ErrorInvalidRecipients","message":"Bad address"}}""");
        var sender = graph.Sender();

        var throttled = await Assert.ThrowsAsync<MailException>(() => sender.SendAsync(Mail, Ct));
        var invalid = await Assert.ThrowsAsync<MailException>(() => sender.SendAsync(Mail, Ct));

        Assert.Equal((false, TimeSpan.FromMinutes(3)), (throttled.Permanent, throttled.RetryAfter));
        Assert.Contains("ApplicationThrottled: Slow down", throttled.Message, StringComparison.Ordinal);
        Assert.True(invalid.Permanent);
        Assert.Contains("ErrorInvalidRecipients", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_secret_is_reported_without_the_secret()
    {
        var graph = new FakeGraph { TokenStatus = HttpStatusCode.Unauthorized };

        var error = await Assert.ThrowsAsync<MailException>(() => graph.Sender().SendAsync(Mail, Ct));

        Assert.Contains("invalid_client: AADSTS7000215", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Trace ID", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", error.Message, StringComparison.Ordinal);
        Assert.Empty(graph.To(FakeGraph.SendPath));
    }

    [Fact]
    public async Task The_check_reads_the_mail_send_role_from_the_token()
    {
        var graph = new FakeGraph();
        Assert.True((await graph.Sender().CheckAsync(Ct)).CanSend);

        graph.Token = FakeGraph.Jwt("""{"roles":["User.Read.All"]}""");
        Assert.False((await graph.Sender().CheckAsync(Ct)).CanSend);

        graph.Token = "opaque-token";
        Assert.Null((await graph.Sender().CheckAsync(Ct)).CanSend);
        Assert.Empty(graph.To(FakeGraph.SendPath));
    }

    [Fact]
    public void Subject_is_encoded_in_words_short_enough_for_a_header()
    {
        var subject = "[orders-api] Добавить повторные попытки оплаты: план ждёт утверждения\r\nBcc: x@evil.example";

        var encoded = MimeMail.EncodeHeader(subject);

        var words = encoded.Split("\r\n ");
        Assert.All(words, w => Assert.True(w.Length <= 75 && w.StartsWith("=?UTF-8?B?", StringComparison.Ordinal), w));
        Assert.True(("Subject: " + words[0]).Length <= 76);
        var decoded = string.Concat(words.Select(w => Encoding.UTF8.GetString(Convert.FromBase64String(w[10..^2]))));
        Assert.Equal(subject.ReplaceLineEndings(" "), decoded);
    }
}
