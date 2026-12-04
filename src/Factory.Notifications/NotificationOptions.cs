using Factory.Domain.Notifications;
using Microsoft.Extensions.Options;

namespace Factory.Notifications;

/// <summary>
/// The <c>Factory:Notifications</c> configuration section (T-014). Mail goes out through Microsoft Graph only when
/// <see cref="Graph"/> is complete; without it e-mail is off and the factory works as before.
/// </summary>
public sealed class NotificationOptions
{
    public const string Section = "Factory:Notifications";

    /// <summary>Runs the notification worker. Off, mails stay queued in the outbox.</summary>
    public bool Enabled { get; set; } = true;

    public GraphMailOptions Graph { get; set; } = new();

    /// <summary>Addresses that get the mail of a project that names nobody itself.</summary>
    public string[] Recipients { get; set; } = [];

    /// <summary>The person who created a manual task gets its mail too, when their sign-in name is an address.</summary>
    public bool NotifyTaskAuthor { get; set; } = true;

    /// <summary>The language of the mails: <c>en</c> or <c>ru</c>.</summary>
    public string Language { get; set; } = "en";

    /// <summary>How often the worker looks for mail to send.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Send attempts before a mail fails for good; the pause between them doubles from a minute up to an hour.</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>
    /// The factory's address as people open it (<c>Factory:Url</c>, set by the host): mails link to
    /// <c>{FactoryUrl}/tasks/{id}</c>. Without it a mail names the task without a link.
    /// </summary>
    public string? FactoryUrl { get; set; }

    /// <summary>The settings Microsoft Graph needs are all there.</summary>
    public bool IsConfigured => Graph.IsComplete;

    /// <summary>
    /// The first address of an <c>urls</c> setting (<c>http://127.0.0.1:5180;...</c>) a browser can open: a wildcard
    /// host (<c>*</c>, <c>+</c>, <c>0.0.0.0</c>, <c>[::]</c>) names no machine. The link of a local factory.
    /// </summary>
    public static string? ListeningUrl(string? urls) =>
        (urls ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(u => u.Replace("://*", "://wildcard", StringComparison.Ordinal).Replace("://+", "://wildcard", StringComparison.Ordinal))
            .Where(u => Uri.TryCreate(u, UriKind.Absolute, out var uri)
                && uri.Host is not ("wildcard" or "0.0.0.0" or "[::]")
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            .FirstOrDefault();

    /// <summary>The address of a task's screen, or null when <see cref="FactoryUrl"/> is not an http(s) address.</summary>
    public string? TaskUrl(long taskId) =>
        Uri.TryCreate(FactoryUrl, UriKind.Absolute, out var root) && (root.Scheme == Uri.UriSchemeHttps || root.Scheme == Uri.UriSchemeHttp)
            ? $"{root.GetLeftPart(UriPartial.Path).TrimEnd('/')}/tasks/{taskId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : null;

    public static readonly string[] Languages = ["en", "ru"];
}

/// <summary>
/// The app registration the factory sends mail with (<c>Factory:Notifications:Graph</c>): client credentials with the
/// application permission <c>Mail.Send</c>, from the mailbox <see cref="Sender"/>.
/// </summary>
public sealed class GraphMailOptions
{
    /// <summary>The token authority host; another cloud (e.g. a national one) has its own.</summary>
    public string Instance { get; set; } = "https://login.microsoftonline.com/";

    /// <summary>Microsoft Graph's root; the national clouds have their own.</summary>
    public string Endpoint { get; set; } = "https://graph.microsoft.com/";

    /// <summary>Directory (tenant) id; empty takes <c>Factory:Auth:TenantId</c>.</summary>
    public string? TenantId { get; set; }

    /// <summary>Application (client) id of the app registration that may send mail.</summary>
    public string? ClientId { get; set; }

    /// <summary>Its client secret; set it through an environment variable or a secret store, never in a committed file.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>The mailbox the mail is sent from, e.g. <c>factory@acme.example</c>.</summary>
    public string? Sender { get; set; }

    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret) && !string.IsNullOrWhiteSpace(Sender);

    /// <summary>True when some of the settings are there: the rest must be too.</summary>
    public bool IsStarted =>
        !string.IsNullOrWhiteSpace(ClientId) || !string.IsNullOrWhiteSpace(ClientSecret) || !string.IsNullOrWhiteSpace(Sender);
}

/// <summary>Rejects a notification configuration that cannot work, naming the key to fix.</summary>
public sealed class NotificationOptionsValidator : IValidateOptions<NotificationOptions>
{
    public ValidateOptionsResult Validate(string? name, NotificationOptions options)
    {
        var errors = new List<string>();
        var graph = options.Graph ?? new GraphMailOptions();

        // A half-done registration is a mistake, not a choice to keep e-mail off.
        if (graph.IsStarted)
        {
            foreach (var (key, value) in new[] { ("TenantId", graph.TenantId), ("ClientId", graph.ClientId), ("ClientSecret", graph.ClientSecret), ("Sender", graph.Sender) })
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    errors.Add($"{Section}:Graph:{key} is empty while other Graph settings are set (TenantId may come from Factory:Auth:TenantId).");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(graph.Sender) && !NotificationRecipients.IsAddress(graph.Sender.Trim()))
        {
            errors.Add($"{Section}:Graph:Sender '{graph.Sender}' is not a mail address.");
        }

        foreach (var (key, value) in new[] { ("Instance", graph.Instance), ("Endpoint", graph.Endpoint) })
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            {
                errors.Add($"{Section}:Graph:{key} '{value}' is not an https address.");
            }
        }

        if (NotificationRecipients.Normalize(options.Recipients ?? []).Error is { } problem)
        {
            errors.Add(problem.Address is null
                ? $"{Section}:Recipients has more than {NotificationRecipients.MaxCount} addresses."
                : $"{Section}:Recipients: '{problem.Address}' is not a mail address.");
        }

        if (!NotificationOptions.Languages.Contains(options.Language, StringComparer.Ordinal))
        {
            errors.Add($"{Section}:Language '{options.Language}' is not one of: {string.Join(", ", NotificationOptions.Languages)}.");
        }

        if (options.Interval <= TimeSpan.Zero || options.Interval > TimeSpan.FromHours(1))
        {
            errors.Add($"{Section}:Interval must be positive and at most an hour.");
        }

        if (options.MaxAttempts is < 1 or > 20)
        {
            errors.Add($"{Section}:MaxAttempts must be between 1 and 20.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private const string Section = NotificationOptions.Section;
}
