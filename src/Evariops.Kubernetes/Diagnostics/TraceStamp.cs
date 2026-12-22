using System.Diagnostics;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Diagnostics;

/// <summary>
/// The W3C context of an operation, written where a hand-off carries it (PLAN L5, from spdk's): an annotation of the
/// object written, whose name is the application's, or a <c>traceparent</c> field of its status. The reader of the
/// object (a <c>CacheEdgeSource</c>) wakes its key in that context, so the pass continues the operation that wrote it.
/// </summary>
/// <remarks>
/// <para>Only a recorded context is stamped: outside a traced operation, the writer clears the stamp, so that a stamp
/// does not outlive the write that set it.</para>
/// <para>A status field that carries the stamp is marked <c>[ExcludeFromStatusHash]</c>: a status that changes only by its
/// stamp is not written again, and a reconciler woken by its own write does not wake itself again.</para>
/// </remarks>
public static class TraceStamp
{
    /// <summary>The current recorded context as a <c>traceparent</c>; <see langword="null"/> outside a recorded operation.</summary>
    public static string? Current => Of(Activity.Current);

    /// <summary>An activity's context as a <c>traceparent</c> when it is recorded; <see langword="null"/> otherwise.</summary>
    /// <param name="activity">The activity.</param>
    /// <returns>The stamp, or <see langword="null"/>.</returns>
    public static string? Of(Activity? activity) => activity is { Recorded: true } ? Format(activity.Context) : null;

    /// <summary>A context as a W3C <c>traceparent</c>, version 00.</summary>
    /// <param name="context">The context.</param>
    /// <returns>The stamp.</returns>
    public static string Format(ActivityContext context)
        => string.Concat("00-", context.TraceId.ToHexString(), "-", context.SpanId.ToHexString(),
            (context.TraceFlags & ActivityTraceFlags.Recorded) != 0 ? "-01" : "-00");

    /// <summary>
    /// The context a stamp carries, marked remote and read as recorded: only recorded spans are stamped, and the operation
    /// it parents must not vanish with an unsampled reader. An absent or malformed stamp is no context.
    /// </summary>
    /// <param name="traceparent">The stamp.</param>
    /// <returns>The context, or none.</returns>
    public static ActivityContext Parse(string? traceparent)
        => !string.IsNullOrEmpty(traceparent) && ActivityContext.TryParse(traceparent, null, isRemote: true, out ActivityContext context)
            ? new ActivityContext(context.TraceId, context.SpanId, ActivityTraceFlags.Recorded, null, isRemote: true)
            : default;

    /// <summary>The context an object's annotation carries.</summary>
    /// <param name="metadata">The object's metadata.</param>
    /// <param name="annotation">The annotation: <c>example.com/traceparent</c>.</param>
    /// <returns>The context, or none.</returns>
    public static ActivityContext Read(V1ObjectMeta? metadata, string annotation)
    {
        ArgumentException.ThrowIfNullOrEmpty(annotation);
        return metadata?.Annotations is { } annotations && annotations.TryGetValue(annotation, out string? stamp) ? Parse(stamp) : default;
    }

    /// <summary>
    /// Stamps an object about to be written with the current context, or clears its stamp outside a recorded operation.
    /// </summary>
    /// <param name="metadata">The object's metadata.</param>
    /// <param name="annotation">The annotation: <c>example.com/traceparent</c>.</param>
    public static void Stamp(V1ObjectMeta metadata, string annotation)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrEmpty(annotation);
        if (Current is { } stamp)
        {
            (metadata.Annotations ??= [])[annotation] = stamp;
        }
        else
        {
            metadata.Annotations?.Remove(annotation);
        }
    }
}
