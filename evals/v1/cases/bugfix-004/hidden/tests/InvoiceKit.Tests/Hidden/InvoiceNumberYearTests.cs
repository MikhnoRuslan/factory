namespace InvoiceKit.Tests.Hidden;

public sealed class InvoiceNumberYearTests
{
    [Fact]
    public void The_sequence_restarts_in_a_new_year()
    {
        var numbers = new InvoiceNumbers("2026-0042");

        Assert.Equal("2027-0001", numbers.Next(new DateOnly(2027, 1, 4)));
        Assert.Equal("2027-0002", numbers.Next(new DateOnly(2027, 1, 5)));
    }

    [Fact]
    public void A_fresh_generator_restarts_too()
    {
        var numbers = new InvoiceNumbers();

        Assert.Equal("2026-0001", numbers.Next(new DateOnly(2026, 12, 30)));
        Assert.Equal("2026-0002", numbers.Next(new DateOnly(2026, 12, 31)));
        Assert.Equal("2027-0001", numbers.Next(new DateOnly(2027, 1, 2)));
    }

    [Fact]
    public void Within_a_year_numbering_continues() =>
        Assert.Equal("2026-0043", new InvoiceNumbers("2026-0042").Next(new DateOnly(2026, 12, 31)));
}
