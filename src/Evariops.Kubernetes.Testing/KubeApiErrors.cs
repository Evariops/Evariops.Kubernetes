using System.Net;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// The errors of the API server, as <see cref="KubernetesApiException"/>s carrying the <c>Status</c> a real server
/// sends (reason, code, details, the same messages as the fake): for a test of code that handles them without a
/// server, a stub of an application's own interface for one.
/// </summary>
public static class KubeApiErrors
{
    /// <summary>404 NotFound.</summary>
    /// <param name="descriptor">The resource.</param>
    /// <param name="name">The object's name.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException NotFound(ResourceDescriptor descriptor, string name)
        => Error(HttpStatusCode.NotFound, "NotFound", $"{Describe(descriptor)} \"{name}\" not found", descriptor, name);

    /// <summary>409 AlreadyExists.</summary>
    /// <param name="descriptor">The resource.</param>
    /// <param name="name">The object's name.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException AlreadyExists(ResourceDescriptor descriptor, string name)
        => Error(HttpStatusCode.Conflict, "AlreadyExists", $"{Describe(descriptor)} \"{name}\" already exists", descriptor, name);

    /// <summary>409 Conflict: the object changed since the version the write was based on.</summary>
    /// <param name="descriptor">The resource.</param>
    /// <param name="name">The object's name.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException Conflict(ResourceDescriptor descriptor, string name)
        => Error(HttpStatusCode.Conflict, "Conflict",
            $"Operation cannot be fulfilled on {Describe(descriptor)} \"{name}\": the object has been modified; please apply your changes to the latest version and try again",
            descriptor, name);

    /// <summary>422 Invalid, with the fields at fault.</summary>
    /// <param name="descriptor">The resource.</param>
    /// <param name="name">The object's name.</param>
    /// <param name="causes">Each field and what is wrong with it.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException Invalid(ResourceDescriptor descriptor, string name, params ReadOnlySpan<(string Field, string Message)> causes)
    {
        var list = new List<V1StatusCause>(causes.Length);
        var detail = new System.Text.StringBuilder();
        foreach ((string field, string message) in causes)
        {
            list.Add(new V1StatusCause { Field = field, Message = message, Reason = "FieldValueInvalid" });
            detail.Append(detail.Length == 0 ? "" : ", ").Append(field).Append(": ").Append(message);
        }
        KubernetesApiException error = Error(HttpStatusCode.UnprocessableEntity, "Invalid", $"{descriptor.Kind} \"{name}\" is invalid: {detail}", descriptor, name);
        error.Status!.Details!.Causes = list;
        return error;
    }

    /// <summary>422 with no cause: a JSON patch whose <c>test</c> failed, or whose path is missing.</summary>
    /// <returns>The exception.</returns>
    public static KubernetesApiException PatchNotApplicable()
    {
        KubernetesApiException error = Error(HttpStatusCode.UnprocessableEntity, "Invalid", "the server rejected our request due to an error in our request", null, null);
        error.Status!.Details = new V1StatusDetails();
        return error;
    }

    /// <summary>410 Gone: a continue token or a watch's version that expired.</summary>
    /// <returns>The exception.</returns>
    public static KubernetesApiException Gone()
        => Error(HttpStatusCode.Gone, "Expired", "The provided continue parameter is too old to display a consistent list result. You can start a new list without the continue parameter.", null, null);

    /// <summary>401 Unauthorized.</summary>
    /// <returns>The exception.</returns>
    public static KubernetesApiException Unauthorized()
        => Error(HttpStatusCode.Unauthorized, "Unauthorized", "Unauthorized", null, null);

    /// <summary>403 Forbidden, as RBAC words it.</summary>
    /// <param name="descriptor">The resource.</param>
    /// <param name="verb">The verb refused: <c>get</c>, <c>patch</c>.</param>
    /// <param name="user">Who asked: <c>system:serviceaccount:ns:name</c>.</param>
    /// <param name="ns">The namespace; <see langword="null"/> for the cluster scope.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException Forbidden(ResourceDescriptor descriptor, string verb, string user, string? ns = null)
        => Error(HttpStatusCode.Forbidden, "Forbidden",
            $"{Describe(descriptor)} is forbidden: User \"{user}\" cannot {verb} resource \"{descriptor.Plural}\" in API group \"{descriptor.Group}\" "
            + (ns is null ? "at the cluster scope" : $"in the namespace \"{ns}\""),
            descriptor, null);

    /// <summary>429 TooManyRequests.</summary>
    /// <param name="retryAfterSeconds">The <c>Retry-After</c> the server gives.</param>
    /// <returns>The exception.</returns>
    public static KubernetesApiException TooManyRequests(int retryAfterSeconds = 1)
    {
        KubernetesApiException error = Error((HttpStatusCode)429, "TooManyRequests", "the server has received too many requests and has asked us to try again later", null, null);
        error.Status!.Details = new V1StatusDetails { RetryAfterSeconds = retryAfterSeconds };
        return error;
    }

    private static string Describe(ResourceDescriptor descriptor) => descriptor.ToString();

    private static KubernetesApiException Error(HttpStatusCode code, string reason, string message, ResourceDescriptor? descriptor, string? name)
    {
        var status = new V1Status
        {
            Status = "Failure",
            Code = (int)code,
            Reason = reason,
            Message = message,
            Metadata = new V1ListMeta(),
            Details = descriptor is null ? null : new V1StatusDetails { Name = name, Group = descriptor.Group, Kind = descriptor.Plural },
        };
        return new KubernetesApiException(message, code, status);
    }
}
