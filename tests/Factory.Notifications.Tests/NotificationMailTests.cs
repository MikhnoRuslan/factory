using Factory.Data;
using Factory.Domain;

namespace Factory.Notifications.Tests;

/// <summary>The mail about a waiting task: what it says, the link, and that nothing from the task reaches it as markup.</summary>
public sealed class NotificationMailTests
{
    private static PendingNotification Waiting(
        WaitingKind kind, string title = "Retry failed payments", string? waitingJson = null, TaskSource source = TaskSource.Manual,
        string? externalRef = null, string? stopReason = null) =>
        new(7, 42, kind, 0, 3, "orders-api", title, source, externalRef, true, stopReason, null, waitingJson, "alice@acme.example");

    [Fact]
    public void Questions_are_listed_and_the_mail_links_to_the_task_screen()
    {
        var waiting = """{"result":{"questions":[{"id":"q1","text":"REST or gRPC?"},{"id":"q2","text":"Which retry limit?"}]}}""";

        var mail = NotificationMail.Compose(Waiting(WaitingKind.Answers, waitingJson: waiting), ["bob@acme.example"], "https://factory.acme.example/tasks/42", "en");

        Assert.Equal("[orders-api] Retry failed payments: questions to answer", mail.Subject);
        Assert.Equal(["bob@acme.example"], mail.To);
        Assert.Contains("<li>REST or gRPC?</li><li>Which retry limit?</li>", mail.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://factory.acme.example/tasks/42\"", mail.Html, StringComparison.Ordinal);
        Assert.Contains("1. REST or gRPC?\r\n2. Which retry limit?", mail.Text, StringComparison.Ordinal);
        Assert.Contains("Open the task: https://factory.acme.example/tasks/42", mail.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_from_an_issue_or_an_agent_is_encoded()
    {
        var waiting = """{"result":{"summary":"<img src=x onerror=alert(1)> & co"}}""";

        var mail = NotificationMail.Compose(
            Waiting(WaitingKind.PlanApproval, title: "<script>alert('x')</script>\r\nBcc: x@evil.example", waitingJson: waiting),
            ["bob@acme.example"], null, "en");

        Assert.DoesNotContain("<script>", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", mail.Html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", mail.Html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt; &amp; co", mail.Html, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', mail.Subject);
        Assert.Contains("Open task #42 in the factory.", mail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", mail.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stop_says_why_and_a_task_from_an_issue_points_to_it_too()
    {
        var stop = NotificationMail.Compose(Waiting(WaitingKind.Stop, stopReason: "The critic rejected 3 rounds"), ["bob@acme.example"], null, "en");
        var issue = NotificationMail.Compose(
            Waiting(WaitingKind.Answers, waitingJson: """{"result":{"questions":[{"id":"q1","text":"Which API?"}]}}""", source: TaskSource.GitHub, externalRef: "acme/orders-api#12"),
            ["bob@acme.example"], null, "en");

        Assert.Equal("[orders-api] Retry failed payments: STOP, a decision is needed", stop.Subject);
        Assert.Contains("The critic rejected 3 rounds", stop.Html, StringComparison.Ordinal);
        Assert.Contains("You can also answer in the issue acme/orders-api#12.", issue.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Russian_mail_and_a_long_title_is_cut()
    {
        var mail = NotificationMail.Compose(Waiting(WaitingKind.PlanApproval, title: new string('x', 300)), ["bob@acme.example"], null, "ru");

        Assert.EndsWith(": план ждёт утверждения", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("Задача #42 проекта orders-api ждёт вас:", mail.Text, StringComparison.Ordinal);
        Assert.Contains(new string('x', 120) + "…", mail.Subject, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', 121), mail.Subject, StringComparison.Ordinal);
    }
}
