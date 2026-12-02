namespace TextUtils.Tests;

public sealed class WordWrapTests
{
    [Fact]
    public void Words_fill_a_line_up_to_the_width_exactly() =>
        Assert.Equal(["aaa bbb", "ccc"], WordWrap.Wrap("aaa bbb ccc", 7));

    [Fact]
    public void A_word_that_does_not_fit_starts_a_new_line() =>
        Assert.Equal(["aaa", "bbb"], WordWrap.Wrap("aaa bbb", 6));

    [Fact]
    public void Whitespace_runs_become_single_spaces() =>
        Assert.Equal(["a b c"], WordWrap.Wrap("  a \t b\n\nc  ", 10));

    [Fact]
    public void A_long_word_is_cut_into_pieces_of_the_width() =>
        Assert.Equal(["ab", "abcd", "abcd", "ab"], WordWrap.Wrap("ab abcdabcdab", 4));

    [Fact]
    public void Empty_text_gives_no_lines() =>
        Assert.Empty(WordWrap.Wrap("   ", 5));

    [Fact]
    public void A_width_below_one_is_refused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WordWrap.Wrap("a", 0));
}
