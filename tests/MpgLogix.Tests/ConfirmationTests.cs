using MpgLogix.Server.Sessions;

namespace MpgLogix.Tests;

public class ConfirmationTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_token_confirms_its_own_request_once()
    {
        var c = new Confirmations(new Clock());
        var token = c.Issue("finalize rung 3");
        Assert.Null(c.Redeem(token, "finalize rung 3"));
        Assert.Contains("unknown or already used", c.Redeem(token, "finalize rung 3"));
    }

    [Fact]
    public void A_token_does_not_confirm_a_different_request()
    {
        var c = new Confirmations(new Clock());
        var token = c.Issue("finalize rung 3");
        Assert.Contains("different request", c.Redeem(token, "finalize rung 4"));
        Assert.Contains("unknown or already used", c.Redeem(token, "finalize rung 3")); // a mismatch uses it up
    }

    [Fact]
    public void Tokens_expire_after_two_minutes()
    {
        var clock = new Clock();
        var c = new Confirmations(clock);
        var token = c.Issue("download");
        clock.Now += TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1);
        Assert.Contains("expired", c.Redeem(token, "download"));
    }

    [Fact]
    public void Tokens_are_case_insensitive_and_unguessable()
    {
        var c = new Confirmations(new Clock());
        var token = c.Issue("x");
        Assert.Equal(12, token.Length);
        Assert.Null(c.Redeem(token.ToLowerInvariant(), "x"));
        Assert.NotEqual(c.Issue("x"), c.Issue("x"));
    }
}
