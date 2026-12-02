using TextUtils.Csv;

namespace TextUtils.Tests;

public sealed class CsvReaderTests
{
    [Fact]
    public void Reads_one_record_per_line()
    {
        var records = CsvReader.Parse("id,name\r\n1,Anna\n2,Ben\n");

        Assert.Equal(3, records.Count);
        Assert.Equal(["2", "Ben"], records[2]);
    }

    [Fact]
    public void Quotes_around_a_field_are_removed() =>
        Assert.Equal(["1", "Anna"], CsvReader.Parse("1,\"Anna\"")[0]);
}
