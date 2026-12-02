using TextUtils.Csv;

namespace TextUtils.Tests.Hidden;

public sealed class CsvQuotingTests
{
    [Fact]
    public void A_quoted_field_keeps_its_commas() =>
        Assert.Equal(["1", "Smith, Anna", "Zurich"], CsvReader.Parse("1,\"Smith, Anna\",Zurich")[0]);

    [Fact]
    public void A_doubled_quote_is_one_quote() =>
        Assert.Equal(["say \"hi\"", "x"], CsvReader.Parse("\"say \"\"hi\"\"\",x")[0]);

    [Fact]
    public void Empty_fields_stay() =>
        Assert.Equal(["a", "", "c", ""], CsvReader.Parse("a,,c,")[0]);

    [Fact]
    public void Plain_records_still_read_one_per_line()
    {
        var records = CsvReader.Parse("id,name\r\n1,Anna\n");

        Assert.Equal(2, records.Count);
        Assert.Equal(["1", "Anna"], records[1]);
    }
}
