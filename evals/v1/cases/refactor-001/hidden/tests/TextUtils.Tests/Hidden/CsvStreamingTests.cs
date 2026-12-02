using TextUtils.Csv;

namespace TextUtils.Tests.Hidden;

public sealed class CsvStreamingTests
{
    [Fact]
    public void Records_are_read_only_as_far_as_they_are_enumerated()
    {
        using var endless = new EndlessReader();

        var first = CsvReader.Read(endless).Take(3).ToList();

        Assert.Equal(3, first.Count);
        Assert.Equal(["1", "row"], first[0]);
        Assert.True(endless.Lines <= 4, $"read {endless.Lines} lines for 3 records");
    }

    [Fact]
    public void Read_gives_the_same_records_as_before()
    {
        const string text = "id,name\r\n1,\"Anna\"\n\n2,Ben\n";

        Assert.Equal([["id", "name"], ["1", "Anna"], ["2", "Ben"]], CsvReader.Read(new StringReader(text)).ToList());
        Assert.Equal([["id", "name"], ["1", "Anna"], ["2", "Ben"]], CsvReader.Parse(text));
    }

    [Fact]
    public void A_lone_carriage_return_inside_a_line_stays_in_its_field()
    {
        const string text = "a\rb,c\nd,e\n";

        Assert.Equal([["a\rb", "c"], ["d", "e"]], CsvReader.Parse(text));
        Assert.Equal([["a\rb", "c"], ["d", "e"]], CsvReader.Read(new StringReader(text)).ToList());
    }

    [Fact]
    public void ReadFile_reads_a_file()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "a,b\nc,d\n");
            Assert.Equal([["a", "b"], ["c", "d"]], CsvReader.ReadFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A CSV without end that refuses to be read much further than three records: reading it whole fails fast.</summary>
    private sealed class EndlessReader : TextReader
    {
        private string _pending = "";

        public int Lines { get; private set; }

        public override string? ReadLine()
        {
            if (_pending.Length > 0)
            {
                var rest = _pending.TrimEnd('\n');
                _pending = "";
                return rest;
            }

            return Next().TrimEnd('\n');
        }

        public override int Peek()
        {
            Fill();
            return _pending[0];
        }

        public override int Read()
        {
            Fill();
            var c = _pending[0];
            _pending = _pending[1..];
            return c;
        }

        public override string ReadToEnd() => throw new InvalidOperationException("the CSV has no end");

        private void Fill()
        {
            if (_pending.Length == 0)
            {
                _pending = Next();
            }
        }

        private string Next()
        {
            Lines++;
            if (Lines > 100)
            {
                throw new InvalidOperationException("read far more than was enumerated");
            }

            return $"{Lines},row\n";
        }
    }
}
