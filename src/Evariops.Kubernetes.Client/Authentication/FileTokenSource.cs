namespace Evariops.Kubernetes.Authentication;

/// <summary>
/// A token read from a file that something else rotates: the kubelet's projected service account token, a
/// kubeconfig's <c>tokenFile</c>. The file is read again at most once per interval, or after a 401; when a read fails
/// during a rotation, the previous token is kept (PLAN L1.1, POD-2).
/// </summary>
public sealed class FileTokenSource : IAccessTokenSource
{
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly Lock _lock = new();
    private AccessToken? _token;
    private long _readAt;
    private bool _invalidated;

    /// <summary>A source that reads the token from a file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="time">The clock of the re-read interval.</param>
    /// <param name="interval">How often the file is read again; one minute by default.</param>
    public FileTokenSource(string path, TimeProvider? time = null, TimeSpan? interval = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        _path = path;
        _time = time ?? TimeProvider.System;
        _interval = interval ?? TimeSpan.FromMinutes(1);
    }

    /// <summary>The file the token is read from.</summary>
    public string Path => _path;

    /// <inheritdoc/>
    public ValueTask<AccessToken> GetTokenAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            long now = _time.GetTimestamp();
            if (_token is { } cached && !_invalidated && _time.GetElapsedTime(_readAt, now) < _interval)
            {
                return new(cached);
            }
            string value;
            try
            {
                value = File.ReadAllText(_path).Trim();
            }
            catch (IOException) when (_token is not null)
            {
                return new(_token.Value); // a rotation in progress: the previous token is still valid
            }
            catch (UnauthorizedAccessException) when (_token is not null)
            {
                return new(_token.Value);
            }
            if (value.Length == 0)
            {
                if (_token is { } previous)
                {
                    return new(previous);
                }
                throw new InvalidOperationException($"The token file {_path} is empty.");
            }
            // The same instance while the value does not change, so that the client keeps its Authorization header.
            if (_token is not { } current || current.Value != value)
            {
                _token = new AccessToken(value, null);
            }
            _readAt = now;
            _invalidated = false;
            return new(_token.Value);
        }
    }

    /// <inheritdoc/>
    public void Invalidate(AccessToken refused)
    {
        lock (_lock)
        {
            _invalidated |= _token is { } held && held.Value == refused.Value;
        }
    }
}
