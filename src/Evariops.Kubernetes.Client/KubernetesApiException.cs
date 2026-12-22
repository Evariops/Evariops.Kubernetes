using System.Net;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>
/// A request the API server refused: its HTTP status, the reason of its <c>Status</c> (<c>NotFound</c>,
/// <c>AlreadyExists</c>, <c>Conflict</c>, <c>Invalid</c>...), and the <c>Status</c> itself when the body was one.
/// </summary>
public sealed class KubernetesApiException : KubernetesException
{
    /// <summary>Creates the exception.</summary>
    public KubernetesApiException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was refused.</param>
    public KubernetesApiException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was refused.</param>
    /// <param name="innerException">The cause.</param>
    public KubernetesApiException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a response.</summary>
    /// <param name="message">What was refused.</param>
    /// <param name="statusCode">The HTTP status.</param>
    /// <param name="status">The <c>Status</c> the API server answered with, if the body was one.</param>
    public KubernetesApiException(string message, HttpStatusCode statusCode, V1Status? status)
        : base(message)
    {
        StatusCode = statusCode;
        Status = status;
    }

    /// <summary>The HTTP status.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>The <c>Status</c> the API server answered with, if the body was one.</summary>
    public V1Status? Status { get; }

    /// <summary>The machine-readable reason: <c>NotFound</c>, <c>AlreadyExists</c>, <c>Conflict</c>, <c>Invalid</c>.</summary>
    public string? Reason => Status?.Reason;

    /// <summary>404: the object, or its namespace, does not exist.</summary>
    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;

    /// <summary>409 with the reason <c>AlreadyExists</c>: an object of that name exists.</summary>
    public bool IsAlreadyExists => StatusCode == HttpStatusCode.Conflict && Reason == "AlreadyExists";

    /// <summary>409 for a stale write: the object changed since the version the write was based on.</summary>
    public bool IsConflict => StatusCode == HttpStatusCode.Conflict && Reason != "AlreadyExists";

    /// <summary>410: the version asked for is older than the API server keeps; list again.</summary>
    public bool IsGone => StatusCode == HttpStatusCode.Gone;

    /// <summary>401: the credentials were refused.</summary>
    public bool IsUnauthorized => StatusCode == HttpStatusCode.Unauthorized;

    /// <summary>403: the identity may not do this.</summary>
    public bool IsForbidden => StatusCode == HttpStatusCode.Forbidden;

    /// <summary>429: the API server sheds load; the client already honoured <c>Retry-After</c> before giving up.</summary>
    public bool IsTooManyRequests => StatusCode == (HttpStatusCode)429;

    /// <summary>422 for a failed validation: the schema, a CEL rule, an admission policy refused the object.</summary>
    public bool IsInvalid => StatusCode == HttpStatusCode.UnprocessableEntity && !IsPatchNotApplicable;

    /// <summary>
    /// 422 because a JSON patch does not apply to the object as it now is: a <c>test</c> operation failed, or a path it
    /// removes or replaces is gone. The guarded state changed, which a caller resolves by reading the object again,
    /// unlike a validation failure. The API server tells these apart from validation only by its generic message,
    /// without details (verified against kube-apiserver 1.38).
    /// </summary>
    public bool IsPatchNotApplicable
        => StatusCode == HttpStatusCode.UnprocessableEntity
            && Status is { Reason: "Invalid", Message: GenericInvalidMessage }
            && (Status.Details?.Causes is null || Status.Details.Causes.Count == 0);

    /// <summary>The message of a 422 the API server could not attribute to a field.</summary>
    internal const string GenericInvalidMessage = "the server rejected our request due to an error in our request";
}
