using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Factory.Data;
using Factory.Domain;

namespace Factory.Notifications;

/// <summary>
/// The mail about a waiting task: the subject names the project, the task and what is needed; the body says what the
/// factory asks and links to the task screen. Everything from the task (its title, questions, plan, stop reason) may
/// come from an issue or an agent: it is HTML-encoded and cut to a readable length.
/// </summary>
public static class NotificationMail
{
    private const int MaxTitle = 120;
    private const int MaxQuestions = 10;
    private const int MaxText = 1000;

    public static MailMessage Compose(PendingNotification notification, IReadOnlyList<string> to, string? taskUrl, string language)
    {
        var words = language == "ru" ? Words.Ru : Words.En;
        var title = Cut(Flat(notification.TaskTitle), MaxTitle);
        var project = Cut(Flat(notification.ProjectName), MaxTitle);
        var need = words.Need(notification.Kind);
        var taskId = notification.TaskId.ToString(CultureInfo.InvariantCulture);
        var subject = $"[{project}] {title}: {need}";

        var details = Details(notification, words);
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html><body style=\"font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#1f2328\">");
        html.Append("<p>").Append(E(string.Format(CultureInfo.InvariantCulture, words.Intro, taskId, project))).Append(" <b>").Append(E(need)).Append("</b></p>");
        html.Append("<p style=\"font-size:16px\"><b>").Append(E(title)).Append("</b></p>");
        var text = new StringBuilder();
        text.Append(string.Format(CultureInfo.InvariantCulture, words.Intro, taskId, project)).Append(' ').Append(need).Append("\r\n\r\n");
        text.Append(title).Append("\r\n\r\n");

        if (details is { } d)
        {
            html.Append("<p>").Append(E(d.Heading)).Append("</p>");
            text.Append(d.Heading).Append("\r\n");
            if (d.Items.Count > 1 || notification.Kind == WaitingKind.Answers)
            {
                html.Append("<ol>");
                for (var i = 0; i < d.Items.Count; i++)
                {
                    html.Append("<li>").Append(E(d.Items[i])).Append("</li>");
                    text.Append(i + 1).Append(". ").Append(d.Items[i]).Append("\r\n");
                }

                html.Append("</ol>");
            }
            else
            {
                html.Append("<blockquote style=\"margin:0 0 12px;padding-left:12px;border-left:3px solid #d0d7de;white-space:pre-wrap\">")
                    .Append(E(d.Items[0])).Append("</blockquote>");
                text.Append(d.Items[0]).Append("\r\n");
            }

            text.Append("\r\n");
        }

        if (notification.Kind == WaitingKind.Answers && notification.Source != TaskSource.Manual && notification.ExternalRef is { } issue)
        {
            var note = string.Format(CultureInfo.InvariantCulture, words.AnswerInIssue, issue);
            html.Append("<p>").Append(E(note)).Append("</p>");
            text.Append(note).Append("\r\n\r\n");
        }

        if (taskUrl is not null)
        {
            html.Append("<p><a href=\"").Append(E(taskUrl)).Append("\" style=\"display:inline-block;padding:8px 14px;background:#0969da;color:#ffffff;text-decoration:none;border-radius:6px\">")
                .Append(E(words.Open)).Append("</a></p>");
            html.Append("<p style=\"color:#57606a;font-size:12px\">").Append(E(taskUrl)).Append("</p>");
            text.Append(words.Open).Append(": ").Append(taskUrl).Append("\r\n\r\n");
        }
        else
        {
            var open = string.Format(CultureInfo.InvariantCulture, words.OpenWithoutLink, taskId);
            html.Append("<p>").Append(E(open)).Append("</p>");
            text.Append(open).Append("\r\n\r\n");
        }

        var footer = string.Format(CultureInfo.InvariantCulture, words.Footer, project);
        html.Append("<p style=\"color:#57606a;font-size:12px\">").Append(E(footer)).Append("</p></body></html>");
        text.Append("--\r\n").Append(footer).Append("\r\n");

        return new MailMessage(to, subject, html.ToString(), text.ToString());
    }

    private sealed record Section(string Heading, IReadOnlyList<string> Items);

    /// <summary>What the human is asked, from the task's waiting info.</summary>
    private static Section? Details(PendingNotification notification, Words words)
    {
        var waiting = Parse(notification.WaitingJson);
        var result = waiting?["result"] as JsonObject;
        switch (notification.Kind)
        {
            case WaitingKind.Answers:
                var questions = result?["questions"] is JsonArray list
                    ? list.OfType<JsonObject>().Select(q => Text(q, "text")).OfType<string>().Where(q => q.Length > 0).ToList()
                    : [];
                if (questions.Count == 0)
                {
                    return null;
                }

                var shown = questions.Take(MaxQuestions).Select(q => Cut(q.Trim(), MaxText)).ToList();
                if (questions.Count > MaxQuestions)
                {
                    shown.Add(string.Format(CultureInfo.InvariantCulture, words.More, questions.Count - MaxQuestions));
                }

                return new Section(words.Questions, shown);

            case WaitingKind.PlanApproval:
                return Text(result, "summary") is { Length: > 0 } summary ? new Section(words.Plan, [Cut(summary.Trim(), MaxText)]) : null;

            case WaitingKind.Stop:
                var reason = notification.StopReason ?? Text(waiting?["stop"] as JsonObject, "message");
                return string.IsNullOrWhiteSpace(reason) ? null : new Section(words.Stop, [Cut(reason.Trim(), MaxText)]);

            default:
                return string.IsNullOrWhiteSpace(notification.PrUrl) ? null : new Section(words.PullRequest, [notification.PrUrl]);
        }
    }

    private static JsonObject? Parse(string? json)
    {
        try
        {
            return json is null ? null : JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject? json, string field) =>
        json?[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string E(string text) => WebUtility.HtmlEncode(text);

    /// <summary>One line: a title with line breaks or tabs would break the subject.</summary>
    private static string Flat(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        // Do not cut a surrogate pair in half.
        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end].TrimEnd() + "…";
    }

    private sealed record Words(
        string Answers, string PlanApproval, string StopNeed, string PrReview,
        string Intro, string Questions, string Plan, string Stop, string PullRequest, string More,
        string AnswerInIssue, string Open, string OpenWithoutLink, string Footer)
    {
        public string Need(WaitingKind kind) => kind switch
        {
            WaitingKind.Answers => Answers,
            WaitingKind.PlanApproval => PlanApproval,
            WaitingKind.Stop => StopNeed,
            _ => PrReview,
        };

        public static readonly Words En = new(
            Answers: "questions to answer",
            PlanApproval: "plan to approve",
            StopNeed: "STOP, a decision is needed",
            PrReview: "pull request to review",
            Intro: "Task #{0} of {1} waits for you:",
            Questions: "The factory asks:",
            Plan: "The plan in short:",
            Stop: "Why it stopped:",
            PullRequest: "Pull request:",
            More: "and {0} more on the task screen",
            AnswerInIssue: "You can also answer in the issue {0}.",
            Open: "Open the task",
            OpenWithoutLink: "Open task #{0} in the factory.",
            Footer: "You get this mail because you are on the notification list of {0} in Dark Factory.");

        public static readonly Words Ru = new(
            Answers: "нужны ответы на вопросы",
            PlanApproval: "план ждёт утверждения",
            StopNeed: "STOP, нужно решение",
            PrReview: "pull request ждёт ревью",
            Intro: "Задача #{0} проекта {1} ждёт вас:",
            Questions: "Фабрика спрашивает:",
            Plan: "План вкратце:",
            Stop: "Почему остановилась:",
            PullRequest: "Pull request:",
            More: "и ещё {0} на экране задачи",
            AnswerInIssue: "Ответить можно и в тикете {0}.",
            Open: "Открыть задачу",
            OpenWithoutLink: "Откройте задачу #{0} в фабрике.",
            Footer: "Это письмо пришло, потому что вы в списке уведомлений проекта {0} в Dark Factory.");
    }
}
