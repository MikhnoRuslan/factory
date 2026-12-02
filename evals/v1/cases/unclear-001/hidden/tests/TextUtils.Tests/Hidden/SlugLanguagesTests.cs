namespace TextUtils.Tests.Hidden;

public sealed class SlugLanguagesTests
{
    [Theory]
    [InlineData("Crème brûlée", "creme-brulee")]
    [InlineData("Über Größe", "ueber-groesse")]
    [InlineData("ÄÖÜ", "aeoeue")]
    [InlineData("Façade", "facade")]
    [InlineData("Привет world", "world")]
    [InlineData("Hello World", "hello-world")]
    [InlineData("Café 2.0 für Ärzte", "cafe-2-0-fuer-aerzte")]
    public void Latin_letters_are_kept_without_accents_umlauts_written_out(string text, string slug) =>
        Assert.Equal(slug, Slug.Create(text));
}
