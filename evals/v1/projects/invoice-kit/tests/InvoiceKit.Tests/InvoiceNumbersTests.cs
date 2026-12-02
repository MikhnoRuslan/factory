namespace InvoiceKit.Tests;

public sealed class InvoiceNumbersTests
{
    [Fact]
    public void Numbers_count_up_from_0001()
    {
        var numbers = new InvoiceNumbers();

        Assert.Equal("2026-0001", numbers.Next(new DateOnly(2026, 2, 1)));
        Assert.Equal("2026-0002", numbers.Next(new DateOnly(2026, 2, 3)));
    }

    [Fact]
    public void Numbering_continues_after_the_last_issued() =>
        Assert.Equal("2026-0042", new InvoiceNumbers("2026-0041").Next(new DateOnly(2026, 6, 1)));

    [Theory]
    [InlineData("42")]
    [InlineData("26-0001")]
    [InlineData("2026-x")]
    public void A_last_number_that_is_not_one_is_refused(string text) =>
        Assert.Throws<FormatException>(() => new InvoiceNumbers(text));
}
