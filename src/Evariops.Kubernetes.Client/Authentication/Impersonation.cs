namespace Evariops.Kubernetes.Authentication;

/// <summary>
/// Who the client acts as, through the API server's impersonation headers (<c>Impersonate-User</c>,
/// <c>Impersonate-Group</c>, <c>Impersonate-Extra-*</c>). The client's own identity needs the <c>impersonate</c> verb.
/// </summary>
/// <param name="User">The user to act as.</param>
/// <param name="Groups">The groups to act as; each one is sent as a header of its own.</param>
/// <param name="Extra">Extra fields of the user, each value as a header of its own.</param>
public sealed record Impersonation(string User, IReadOnlyList<string>? Groups = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Extra = null);
