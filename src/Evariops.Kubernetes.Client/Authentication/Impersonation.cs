namespace Evariops.Kubernetes.Authentication;

/// <summary>
/// Who the client acts as, through the API server's impersonation headers (<c>Impersonate-User</c>,
/// <c>Impersonate-Group</c>, <c>Impersonate-Extra-*</c>). The client's own identity needs the <c>impersonate</c> verb.
/// </summary>
/// <remarks>
/// One group at most, and one value per extra field: the API server reads each repeated header as one value, and
/// <c>HttpClient</c> folds the values of a header into one line, over HTTP/1.1 as over HTTP/2. Two groups <c>g1</c> and
/// <c>g2</c> would reach the server as the single group <c>"g1, g2"</c> (seen on 1.38), so the client refuses them when
/// it is built rather than act as a group that does not exist (PLAN SP-18).
/// </remarks>
/// <param name="User">The user to act as.</param>
/// <param name="Groups">The group to act as, at most one.</param>
/// <param name="Extra">Extra fields of the user, at most one value each; the key is percent-encoded in the header name.</param>
public sealed record Impersonation(string User, IReadOnlyList<string>? Groups = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Extra = null)
{
    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrEmpty(User);
        if (Groups is { Count: > 1 })
        {
            throw new NotSupportedException("Impersonating more than one group is not supported: HttpClient folds repeated headers into one, which the API server reads as a single group.");
        }
        if (Extra is not null)
        {
            foreach (KeyValuePair<string, IReadOnlyList<string>> field in Extra)
            {
                if (field.Value.Count > 1)
                {
                    throw new NotSupportedException($"Impersonating the extra field '{field.Key}' with more than one value is not supported: HttpClient folds repeated headers into one.");
                }
            }
        }
    }
}
