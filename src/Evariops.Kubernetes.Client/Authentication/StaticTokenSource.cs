namespace Evariops.Kubernetes.Authentication;

/// <summary>A token that never changes: a kubeconfig's <c>token</c>, a test's.</summary>
public sealed class StaticTokenSource : IAccessTokenSource
{
    private readonly AccessToken _token;

    /// <summary>A source that always gives the same token.</summary>
    /// <param name="token">The token.</param>
    public StaticTokenSource(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        _token = new AccessToken(token, null);
    }

    /// <inheritdoc/>
    public ValueTask<AccessToken> GetTokenAsync(CancellationToken cancellationToken) => new(_token);

    /// <inheritdoc/>
    public void Invalidate(AccessToken refused)
    {
    }
}
