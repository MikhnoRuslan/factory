namespace TextUtils.Tests.Hidden;

public sealed class SlugLengthTests
{
    [Fact]
    public void A_long_slug_is_cut_at_the_last_dash_within_50_characters() =>
        Assert.Equal(
            "the-quick-brown-fox-jumps-over-the-lazy-dog-and",
            Slug.Create("The quick brown fox jumps over the lazy dog and keeps on running far away"));

    [Fact]
    public void The_dash_at_the_cut_is_not_kept() =>
        Assert.Equal(
            "abcd-abcd-abcd-abcd-abcd-abcd-abcd-abcd-abcd-abcd",
            Slug.Create(string.Join(' ', Enumerable.Repeat("abcd", 12))));

    [Fact]
    public void A_first_word_longer_than_50_characters_is_cut_at_50() =>
        Assert.Equal(new string('a', 50), Slug.Create(new string('a', 80) + " tail"));

    [Theory]
    [InlineData("Hello World", "hello-world")]
    [InlineData("  Many   spaces  ", "many-spaces")]
    [InlineData("A slug of exactly fifty characters stays as it was!", "a-slug-of-exactly-fifty-characters-stays-as-it-was")]
    public void Short_slugs_stay_as_they_are(string text, string slug) =>
        Assert.Equal(slug, Slug.Create(text));

    [Fact]
    public void No_slug_is_longer_than_50_characters() =>
        Assert.All(
            new[] { new string('x', 200), string.Join(' ', Enumerable.Repeat("word", 100)), "a " + new string('b', 60) },
            text => Assert.InRange(Slug.Create(text).Length, 1, 50));
}
