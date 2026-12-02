namespace TextUtils.Tests;

public sealed class SlugTests
{
    [Theory]
    [InlineData("Hello World", "hello-world")]
    [InlineData("  Many   spaces  ", "many-spaces")]
    [InlineData("Already-a-slug", "already-a-slug")]
    [InlineData("Punctuation, too!", "punctuation-too")]
    public void Creates_lower_case_words_joined_by_dashes(string text, string slug) =>
        Assert.Equal(slug, Slug.Create(text));
}
