using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MpgLogix.Server.Sessions;

/// <summary>
/// Two-call confirmation for actions that change a controller. The first call describes what would happen and gets a
/// token; the action runs only when the same request comes back with that token within its lifetime. A token is bound
/// to the exact request, works once, and expires.
/// </summary>
public sealed class Confirmations(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, (string Request, DateTimeOffset Expires)> _tokens = new();

    public Confirmations() : this(TimeProvider.System) { }

    /// <summary>A new token for <paramref name="request"/> (a canonical description of exactly what would be done).</summary>
    public string Issue(string request)
    {
        foreach (var (key, value) in _tokens)
            if (value.Expires < clock.GetUtcNow()) _tokens.TryRemove(key, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
        _tokens[token] = (Hash(request), clock.GetUtcNow() + Lifetime);
        return token;
    }

    /// <summary>Uses up <paramref name="token"/>; returns the problem, or null when it confirms <paramref name="request"/>.</summary>
    public string? Redeem(string token, string request)
    {
        if (!_tokens.TryRemove(token.Trim().ToUpperInvariant(), out var entry))
            return "That confirmation token is unknown or already used. Call again without a token to get a new one.";
        if (entry.Expires < clock.GetUtcNow())
            return "That confirmation token has expired (they last 2 minutes). Call again without a token to get a new one.";
        if (entry.Request != Hash(request))
            return "That confirmation token was issued for a different request. Call again without a token to get one for this request.";
        return null;
    }

    private static string Hash(string request) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request)));
}
