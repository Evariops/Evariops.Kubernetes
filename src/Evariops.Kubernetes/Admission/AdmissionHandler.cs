using System.Buffers;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Admission;

/// <summary>The operation an admission request is about.</summary>
public enum AdmissionOperation
{
    /// <summary>An object is created.</summary>
    Create,

    /// <summary>An object is updated.</summary>
    Update,

    /// <summary>An object is deleted.</summary>
    Delete,

    /// <summary>A connection: exec, attach, port-forward.</summary>
    Connect,
}

/// <summary>An admission request, its objects read as <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The resource.</typeparam>
public sealed class AdmissionContext<T> where T : class, IKubernetesResource<T>
{
    internal AdmissionContext(AdmissionRequest request, AdmissionOperation operation, T? @object, T? oldObject)
    {
        Request = request;
        Operation = operation;
        Object = @object;
        OldObject = oldObject;
    }

    /// <summary>The request as received.</summary>
    public AdmissionRequest Request { get; }

    /// <summary>The operation.</summary>
    public AdmissionOperation Operation { get; }

    /// <summary>The object after the operation; <see langword="null"/> on a delete.</summary>
    public T? Object { get; }

    /// <summary>The object before the operation, on an update and a delete.</summary>
    public T? OldObject { get; }

    /// <summary>Who asks.</summary>
    public V1UserInfo? User => Request.UserInfo;

    /// <summary>Whether the operation is a dry run.</summary>
    public bool DryRun => Request.DryRun == true;
}

/// <summary>The answer to an admission request.</summary>
/// <param name="Allowed">Whether the operation is allowed.</param>
/// <param name="Message">Why it is refused, for the client.</param>
/// <param name="Code">The HTTP code of the refusal: 403 by default, 422 for an invalid object.</param>
/// <param name="Warnings">Warnings shown to the client, allowed or not.</param>
public readonly record struct AdmissionVerdict(bool Allowed, string? Message = null, int Code = 403, IReadOnlyList<string>? Warnings = null)
{
    /// <summary>Allowed, with warnings maybe.</summary>
    /// <param name="warnings">The warnings.</param>
    /// <returns>The verdict.</returns>
    public static AdmissionVerdict Allow(params string[] warnings) => new(true, Warnings: warnings.Length > 0 ? warnings : null);

    /// <summary>Refused.</summary>
    /// <param name="message">Why, for the client.</param>
    /// <param name="code">The HTTP code: 403 forbidden, 422 invalid.</param>
    /// <returns>The verdict.</returns>
    public static AdmissionVerdict Deny(string message, int code = 403) => new(false, message, code);
}

/// <summary>Validates an admission request.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="request">The request.</param>
/// <param name="cancellationToken">Cancelled when the API server gives up.</param>
/// <returns>The verdict.</returns>
public delegate ValueTask<AdmissionVerdict> AdmissionValidator<T>(AdmissionContext<T> request, CancellationToken cancellationToken)
    where T : class, IKubernetesResource<T>;

/// <summary>Mutates the object of an admission request: changes <paramref name="mutable"/>, a copy of the object.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="request">The request.</param>
/// <param name="mutable">The object to change.</param>
/// <param name="cancellationToken">Cancelled when the API server gives up.</param>
/// <returns>The verdict: the changes are applied when allowed.</returns>
public delegate ValueTask<AdmissionVerdict> AdmissionMutator<T>(AdmissionContext<T> request, T mutable, CancellationToken cancellationToken)
    where T : class, IKubernetesResource<T>;

/// <summary>A review that does not read: the webhook answers 400.</summary>
public sealed class AdmissionReviewException : Exception
{
    /// <summary>Creates the exception.</summary>
    public AdmissionReviewException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What does not read.</param>
    public AdmissionReviewException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What does not read.</param>
    /// <param name="innerException">The cause.</param>
    public AdmissionReviewException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Answers AdmissionReviews with typed delegates (PLAN L7, MS-7): the objects read as their resource, the answer written
/// with the request's uid. A delegate that throws refuses the request with a message that says nothing of the exception,
/// which goes to the log alone: an exception's text may carry what the client must not see. A mutation is answered as
/// the JSON patch from the object as read to the object changed, both through the model: a member the model does not
/// know is never touched.
/// </summary>
public static class AdmissionHandler
{
    /// <summary>Answers a validating review.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="review">The review, as received.</param>
    /// <param name="validator">The validator.</param>
    /// <param name="log">Where a validator's failure is written.</param>
    /// <param name="cancellationToken">Cancelled when the API server gives up.</param>
    /// <returns>The review to send back.</returns>
    /// <exception cref="AdmissionReviewException">The review does not read.</exception>
    public static async ValueTask<byte[]> ValidateAsync<T>(ReadOnlyMemory<byte> review, AdmissionValidator<T> validator, IKubernetesLog? log = null,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(validator);
        (AdmissionRequest request, AdmissionContext<T> context) = Read<T>(review.Span);
        AdmissionVerdict verdict;
        try
        {
            verdict = await validator(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            verdict = Failed<T>(request, exception, log);
        }
        return Write(Response(request, verdict, patch: null));
    }

    /// <summary>Answers a mutating review.</summary>
    /// <typeparam name="T">The resource.</typeparam>
    /// <param name="review">The review, as received.</param>
    /// <param name="mutator">The mutator.</param>
    /// <param name="log">Where a mutator's failure is written.</param>
    /// <param name="cancellationToken">Cancelled when the API server gives up.</param>
    /// <returns>The review to send back.</returns>
    /// <exception cref="AdmissionReviewException">The review does not read.</exception>
    public static async ValueTask<byte[]> MutateAsync<T>(ReadOnlyMemory<byte> review, AdmissionMutator<T> mutator, IKubernetesLog? log = null,
        CancellationToken cancellationToken = default)
        where T : class, IKubernetesResource<T>
    {
        ArgumentNullException.ThrowIfNull(mutator);
        (AdmissionRequest request, AdmissionContext<T> context) = Read<T>(review.Span);
        if (request.Object is not { } raw)
        {
            // Nothing to mutate (a delete): allowed as is.
            return Write(Response(request, AdmissionVerdict.Allow(), patch: null));
        }
        byte[] before = Json(JsonCodec.Deserialize<T>(raw.Utf8.Span));
        T mutable = JsonCodec.Deserialize<T>(raw.Utf8.Span);
        AdmissionVerdict verdict;
        try
        {
            verdict = await mutator(context, mutable, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            verdict = Failed<T>(request, exception, log);
        }
        byte[]? patch = verdict.Allowed ? JsonPatchDiff.Create(before, Json(mutable)) : null;
        return Write(Response(request, verdict, patch));
    }

    private static (AdmissionRequest Request, AdmissionContext<T> Context) Read<T>(ReadOnlySpan<byte> review)
        where T : class, IKubernetesResource<T>
    {
        AdmissionReview envelope;
        try
        {
            envelope = JsonCodec.Deserialize<AdmissionReview>(review);
        }
        catch (KubernetesSerializationException exception)
        {
            throw new AdmissionReviewException("The body is not an AdmissionReview.", exception);
        }
        AdmissionRequest request = envelope.Request ?? throw new AdmissionReviewException("The AdmissionReview has no request.");
        if (string.IsNullOrEmpty(request.Uid))
        {
            throw new AdmissionReviewException("The admission request has no uid.");
        }
        AdmissionOperation operation = request.Operation switch
        {
            "CREATE" => AdmissionOperation.Create,
            "UPDATE" => AdmissionOperation.Update,
            "DELETE" => AdmissionOperation.Delete,
            "CONNECT" => AdmissionOperation.Connect,
            _ => throw new AdmissionReviewException($"The operation '{request.Operation}' is not known."),
        };
        try
        {
            T? current = request.Object is { } raw ? JsonCodec.Deserialize<T>(raw.Utf8.Span) : null;
            T? old = request.OldObject is { } oldRaw ? JsonCodec.Deserialize<T>(oldRaw.Utf8.Span) : null;
            return (request, new AdmissionContext<T>(request, operation, current, old));
        }
        catch (KubernetesSerializationException exception)
        {
            throw new AdmissionReviewException($"The object does not read as {T.Descriptor}.", exception);
        }
    }

    private static AdmissionVerdict Failed<T>(AdmissionRequest request, Exception exception, IKubernetesLog? log)
        where T : class, IKubernetesResource<T>
    {
        if (log is not null)
        {
            new KubernetesLog(log, "Evariops.Kubernetes.Admission").Error(
                $"The admission of {T.Descriptor} {request.Namespace}/{request.Name} failed (request {request.Uid}).", exception);
        }
        return AdmissionVerdict.Deny($"The admission webhook failed (request {request.Uid}).", 500);
    }

    private static AdmissionReview Response(AdmissionRequest request, AdmissionVerdict verdict, byte[]? patch) => new()
    {
        Response = new AdmissionResponse
        {
            Uid = request.Uid,
            Allowed = verdict.Allowed,
            Status = verdict.Allowed ? null : new V1Status { Code = verdict.Code, Message = verdict.Message, Status = "Failure" },
            Patch = patch,
            PatchType = patch is null ? null : "JSONPatch",
            Warnings = verdict.Warnings is { Count: > 0 } warnings ? [.. warnings] : null,
        },
    };

    private static byte[] Json<T>(T value) where T : ISimdJsonSerializable<T>
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        JsonCodec.Serialize(value, buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] Write(AdmissionReview review) => Json(review);
}

/// <summary>The JSON patch (RFC 6902) from one document to another: removes, adds and replaces, a list replaced whole.</summary>
internal static class JsonPatchDiff
{
    /// <summary>The patch; <see langword="null"/> when nothing changed.</summary>
    public static byte[]? Create(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        var left = new SimdJsonParser();
        var right = new SimdJsonParser();
        var buffer = new ArrayBufferWriter<byte>(256);
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("["u8);
        bool any = false;
        Diff(left.Parse(before), right.Parse(after), "", ref writer, ref any);
        writer.WriteRaw("]"u8);
        writer.Flush();
        return any ? buffer.WrittenSpan.ToArray() : null;
    }

    private static void Diff(SimdJsonElement before, SimdJsonElement after, string path, ref SimdJsonWriter writer, ref bool any)
    {
        if (before.ValueKind == SimdJsonValueKind.Object && after.ValueKind == SimdJsonValueKind.Object)
        {
            foreach (SimdJsonProperty property in before.EnumerateObject())
            {
                if (!after.TryGetProperty(property.Name, out _))
                {
                    Operation(ref writer, ref any, "remove", path + "/" + Escape(property.Name), null);
                }
            }
            foreach (SimdJsonProperty property in after.EnumerateObject())
            {
                string child = path + "/" + Escape(property.Name);
                if (before.TryGetProperty(property.Name, out SimdJsonElement old))
                {
                    Diff(old, property.Value, child, ref writer, ref any);
                }
                else
                {
                    Operation(ref writer, ref any, "add", child, property.Value);
                }
            }
            return;
        }
        if (!Equal(before, after))
        {
            Operation(ref writer, ref any, "replace", path, after);
        }
    }

    private static void Operation(ref SimdJsonWriter writer, ref bool any, string op, string path, SimdJsonElement? value)
    {
        if (any)
        {
            writer.WriteRaw(","u8);
        }
        any = true;
        writer.WriteRaw("{\"op\":"u8);
        writer.WriteString(op);
        writer.WriteRaw(",\"path\":"u8);
        writer.WriteString(path);
        if (value is { } element)
        {
            writer.WriteRaw(",\"value\":"u8);
            element.WriteTo(ref writer);
        }
        writer.WriteRaw("}"u8);
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static bool Equal(SimdJsonElement a, SimdJsonElement b)
    {
        if (a.ValueKind != b.ValueKind)
        {
            return false;
        }
        switch (a.ValueKind)
        {
            case SimdJsonValueKind.Object:
                int count = 0;
                foreach (SimdJsonProperty property in a.EnumerateObject())
                {
                    count++;
                    if (!b.TryGetProperty(property.Name, out SimdJsonElement other) || !Equal(property.Value, other))
                    {
                        return false;
                    }
                }
                foreach (SimdJsonProperty _ in b.EnumerateObject())
                {
                    count--;
                }
                return count == 0;
            case SimdJsonValueKind.Array:
                SimdJsonArrayEnumerator left = a.EnumerateArray();
                SimdJsonArrayEnumerator right = b.EnumerateArray();
                while (true)
                {
                    bool hasLeft = left.MoveNext();
                    bool hasRight = right.MoveNext();
                    if (hasLeft != hasRight)
                    {
                        return false;
                    }
                    if (!hasLeft)
                    {
                        return true;
                    }
                    if (!Equal(left.Current, right.Current))
                    {
                        return false;
                    }
                }
            case SimdJsonValueKind.String:
                return a.GetString() == b.GetString();
            case SimdJsonValueKind.Number:
                return a.GetDouble() == b.GetDouble();
            default:
                return true;
        }
    }
}
