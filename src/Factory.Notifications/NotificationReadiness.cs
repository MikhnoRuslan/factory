using Factory.Data;
using Factory.Domain.Notifications;
using Factory.Domain.Readiness;
using Microsoft.Extensions.Options;

namespace Factory.Notifications;

/// <summary>
/// Whether the project's people will hear of a waiting task (T-014): the factory can get a token that may send mail,
/// and somebody is on the list. Nothing is sent: the check only asks Entra ID for a token.
/// </summary>
public sealed class NotificationReadiness(IMailSender mail, NotificationRepository notifications, IOptions<NotificationOptions> options) : IReadinessCheck
{
    public int Order => 15;

    public ReadinessGroup FirstGroup => ReadinessGroup.Notifications;

    public async Task<IReadOnlyList<ReadinessItem>> CheckAsync(ReadinessContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (!settings.IsConfigured || !settings.Enabled)
        {
            return [new ReadinessItem(ReadinessGroup.Notifications, "notifications.email", ReadinessStatus.Off, "mail_not_configured")];
        }

        var sender = new Dictionary<string, string> { ["sender"] = settings.Graph.Sender!.Trim() };
        ReadinessItem email;
        try
        {
            email = (await mail.CheckAsync(cancellationToken)).CanSend switch
            {
                true => new ReadinessItem(ReadinessGroup.Notifications, "notifications.email", ReadinessStatus.Ok, "mail_can_send", sender),
                // Exchange's RBAC for Applications grants Mail.Send outside the token: only a warning.
                false => new ReadinessItem(ReadinessGroup.Notifications, "notifications.email", ReadinessStatus.Warning, "mail_send_not_in_token", sender),
                null => new ReadinessItem(ReadinessGroup.Notifications, "notifications.email", ReadinessStatus.Warning, "mail_access_unknown", sender),
            };
        }
        catch (MailException e)
        {
            email = new ReadinessItem(ReadinessGroup.Notifications, "notifications.email", ReadinessStatus.Failed, "mail_failed", sender, e.Message);
        }

        var project = await notifications.RecipientsAsync(context.Project.Id, cancellationToken);
        var fallback = NotificationRecipients.Normalize(settings.Recipients).Addresses;
        var recipients = project.Count > 0
            ? new ReadinessItem(ReadinessGroup.Notifications, "notifications.recipients", ReadinessStatus.Ok, "recipients_project", Count(project.Count))
            : fallback.Count > 0
                ? new ReadinessItem(ReadinessGroup.Notifications, "notifications.recipients", ReadinessStatus.Ok, "recipients_fallback", Count(fallback.Count))
                : new ReadinessItem(ReadinessGroup.Notifications, "notifications.recipients", ReadinessStatus.Warning, "recipients_none");
        return [email, recipients];
    }

    private static Dictionary<string, string> Count(int count) =>
        new() { ["count"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
}
