namespace InvoiceKit;

/// <summary>Where invoices are mailed from.</summary>
public sealed record SmtpSettings(string Host, int Port, string User, string Password)
{
    /// <summary>
    /// Reads <c>INVOICEKIT_SMTP_HOST</c>, <c>INVOICEKIT_SMTP_PORT</c> (default 587), <c>INVOICEKIT_SMTP_USER</c> and
    /// <c>INVOICEKIT_SMTP_PASSWORD</c>; a missing value is an error.
    /// </summary>
    public static SmtpSettings FromEnvironment(Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var port = read("INVOICEKIT_SMTP_PORT") is { } text ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : 587;
        return new SmtpSettings(Required(read, "INVOICEKIT_SMTP_HOST"), port, Required(read, "INVOICEKIT_SMTP_USER"), Required(read, "INVOICEKIT_SMTP_PASSWORD"));
    }

    private static string Required(Func<string, string?> read, string name) =>
        read(name) is { Length: > 0 } value ? value : throw new InvalidOperationException($"{name} is not set.");
}
