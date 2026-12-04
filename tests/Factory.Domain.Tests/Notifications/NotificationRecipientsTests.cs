using Factory.Domain.Notifications;

namespace Factory.Domain.Tests.Notifications;

public sealed class NotificationRecipientsTests
{
    [Theory]
    [InlineData("alice@acme.example", true)]
    [InlineData("first.last+factory@mail.acme.example", true)]
    [InlineData("alice@localhost", false)]
    [InlineData("Alice <alice@acme.example>", false)]
    [InlineData("alice@acme.example, bob@acme.example", false)]
    [InlineData("alice@acme.example\r\nBcc: x@evil.example", false)]
    [InlineData("алиса@acme.example", false)]
    [InlineData("local", false)]
    [InlineData("a..b@acme.example", false)]
    [InlineData(".alice@acme.example", false)]
    [InlineData("alice@-acme.example", false)]
    public void An_address_is_plain_ascii_without_separators(string value, bool valid) =>
        Assert.Equal(valid, NotificationRecipients.IsAddress(value));

    [Fact]
    public void Normalize_trims_drops_empty_entries_and_repeats()
    {
        var (addresses, error) = NotificationRecipients.Normalize([" a@acme.example ", "", null, "A@acme.example", "b@acme.example"]);

        Assert.Null(error);
        Assert.Equal(["a@acme.example", "b@acme.example"], addresses);
    }

    [Fact]
    public void Normalize_names_the_first_bad_address_and_refuses_too_many()
    {
        Assert.Equal(("recipient_invalid", "bob"), NotificationRecipients.Normalize(["a@acme.example", "bob"]).Error);
        var many = Enumerable.Range(0, NotificationRecipients.MaxCount + 1).Select(i => $"u{i}@acme.example");
        Assert.Equal(("recipients_too_many", (string?)null), NotificationRecipients.Normalize(many).Error);
    }

    [Fact]
    public void The_project_list_wins_over_the_fallback_and_the_author_is_added_when_an_address()
    {
        Assert.Equal(["lead@acme.example", "alice@acme.example"], NotificationRecipients.For(["lead@acme.example"], ["team@acme.example"], "alice@acme.example"));
        Assert.Equal(["team@acme.example"], NotificationRecipients.For([], ["team@acme.example"], "local"));
        Assert.Equal(["Lead@acme.example"], NotificationRecipients.For(["Lead@acme.example"], [], "lead@acme.example"));
        Assert.Empty(NotificationRecipients.For([], [], null));
    }
}
