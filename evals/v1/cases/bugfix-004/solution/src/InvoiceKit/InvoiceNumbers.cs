using System.Globalization;

namespace InvoiceKit;

/// <summary>
/// Invoice numbers <c>YYYY-NNNN</c>: the year of the issue date and a sequence that starts at 0001 every year.
/// </summary>
public sealed class InvoiceNumbers
{
    private int _year;
    private int _sequence;

    /// <param name="lastIssued">The last number issued, to continue after it; null when no invoice was issued yet.</param>
    public InvoiceNumbers(string? lastIssued = null)
    {
        if (lastIssued is null)
        {
            return;
        }

        var parts = lastIssued.Split('-');
        if (parts.Length != 2
            || parts[0].Length != 4
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out _year)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _sequence))
        {
            throw new FormatException($"'{lastIssued}' is not an invoice number like 2026-0001.");
        }
    }

    /// <summary>The next number, for an invoice issued on the given date.</summary>
    public string Next(DateOnly issueDate)
    {
        if (issueDate.Year != _year)
        {
            _year = issueDate.Year;
            _sequence = 0;
        }

        _sequence++;
        return string.Create(CultureInfo.InvariantCulture, $"{_year}-{_sequence:D4}");
    }
}
