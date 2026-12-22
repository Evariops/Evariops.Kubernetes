namespace Evariops.Kubernetes.Authentication;

/// <summary>
/// Gives the bearer token of each request. The client asks before every request, so a source caches its token and
/// answers from memory: reading a file or running a plugin happens only when the token is about to expire or has
/// rotated (PLAN ALLOC-10).
/// </summary>
public interface IAccessTokenSource
{
    /// <summary>The token to send now.</summary>
    /// <param name="cancellationToken">Cancels the wait for a token that has to be fetched.</param>
    /// <returns>The token, which the client may reuse as long as the source returns the same instance.</returns>
    ValueTask<AccessToken> GetTokenAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Tells the source that the API server refused a token (401): the next call fetches a fresh one rather than answer
    /// from its cache, unless the cache already holds another. Several requests sent with one token are all refused, and
    /// the last refusal must not throw away the token the first one had renewed.
    /// </summary>
    /// <param name="refused">The token refused.</param>
    void Invalidate(AccessToken refused);
}

/// <summary>A bearer token, and when the source should be asked for another one.</summary>
/// <param name="Value">The token.</param>
/// <param name="ExpiresAt">When the token stops being valid; <see langword="null"/> when the source does not know.</param>
public readonly record struct AccessToken(string Value, DateTimeOffset? ExpiresAt)
{
    /// <summary>The token's expiry, never its value: a token printed in a log is a token given away.</summary>
    /// <returns>A description without the secret.</returns>
    public override string ToString() => $"AccessToken {{ Value = (redacted), ExpiresAt = {ExpiresAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"} }}";
}
