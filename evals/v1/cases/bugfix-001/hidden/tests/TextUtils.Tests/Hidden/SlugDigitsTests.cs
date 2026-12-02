namespace TextUtils.Tests.Hidden;

public sealed class SlugDigitsTests
{
    [Theory]
    [InlineData("Release 2.0 notes", "release-2-0-notes")]
    [InlineData("Top 10", "top-10")]
    [InlineData("2024 review", "2024-review")]
    [InlineData("Hello World", "hello-world")]
    public void Digits_stay_in_the_slug(string text, string slug) =>
        Assert.Equal(slug, Slug.Create(text));
}
