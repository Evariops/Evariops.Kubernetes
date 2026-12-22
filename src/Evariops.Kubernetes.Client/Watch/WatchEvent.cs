using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

/// <summary>What a watch event says.</summary>
public enum WatchEventType
{
    /// <summary>An object appeared, or started to match the selectors.</summary>
    Added,

    /// <summary>An object changed.</summary>
    Modified,

    /// <summary>An object went away, or stopped matching the selectors; the event carries its last state.</summary>
    Deleted,

    /// <summary>
    /// The watch has seen every change up to <see cref="WatchEvent{T}.ResourceVersion"/>: a reconnection resumes from
    /// there without listing again. Carries no object.
    /// </summary>
    Bookmark,

    /// <summary>The API server ended the watch with a <c>Status</c>: 410 Gone asks for a new list.</summary>
    Error,
}

/// <summary>One event of a watch.</summary>
/// <typeparam name="T">The resource.</typeparam>
public readonly struct WatchEvent<T>
    where T : class, IKubernetesResource<T>
{
    internal WatchEvent(WatchEventType type, T? obj, string? resourceVersion, V1Status? status, bool initialEventsEnd)
    {
        Type = type;
        Object = obj;
        ResourceVersion = resourceVersion;
        Status = status;
        IsInitialEventsEnd = initialEventsEnd;
    }

    /// <summary>An event whose object does not read: its metadata alone, and why.</summary>
    internal WatchEvent(WatchEventType type, V1ObjectMeta identity, KubernetesSerializationException fault)
    {
        Type = type;
        ResourceVersion = identity.ResourceVersion;
        Identity = identity;
        Fault = fault;
    }

    /// <summary>The metadata of an object that does not read; <see cref="Object"/> is then <see langword="null"/>. For an informer alone.</summary>
    internal V1ObjectMeta? Identity { get; }

    /// <summary>Why the object does not read.</summary>
    internal KubernetesSerializationException? Fault { get; }

    /// <summary>What the event says.</summary>
    public WatchEventType Type { get; }

    /// <summary>The object, for <see cref="WatchEventType.Added"/>, <see cref="WatchEventType.Modified"/> and <see cref="WatchEventType.Deleted"/>.</summary>
    public T? Object { get; }

    /// <summary>The version the watch has reached: the object's, or the bookmark's.</summary>
    public string? ResourceVersion { get; }

    /// <summary>The API server's <c>Status</c>, for <see cref="WatchEventType.Error"/>.</summary>
    public V1Status? Status { get; }

    /// <summary>
    /// Whether this bookmark ends the initial events of a streamed list (<see cref="WatchOptions.SendInitialEvents"/>):
    /// every object that existed has been sent.
    /// </summary>
    public bool IsInitialEventsEnd { get; }

    /// <summary>Whether this is an <see cref="WatchEventType.Error"/> whose code is 410: the version is too old, list again.</summary>
    public bool IsGone => Type == WatchEventType.Error && Status?.Code == 410;
}

/// <summary>The parameters of a watch.</summary>
public sealed record WatchOptions
{
    /// <summary>The default watch: every object, from now, with bookmarks.</summary>
    public static WatchOptions Default { get; } = new();

    /// <summary>A label selector: <c>app=web,tier!=db</c>.</summary>
    public string? LabelSelector { get; init; }

    /// <summary>A field selector: <c>metadata.name=web-0</c>, <c>spec.nodeName=node-1</c>.</summary>
    public string? FieldSelector { get; init; }

    /// <summary>
    /// The version to watch from, the one a list returned: the watch sends every change after it. Unset, the API server
    /// first sends every object as <see cref="WatchEventType.Added"/>.
    /// </summary>
    public string? ResourceVersion { get; init; }

    /// <summary>Asks for bookmarks, which let a reconnection resume without a new list. On by default.</summary>
    public bool AllowBookmarks { get; init; } = true;

    /// <summary>The time after which the API server ends the watch, cleanly; its own choice when unset.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// A streamed list: every object first, as <see cref="WatchEventType.Added"/>, then a bookmark marked
    /// <see cref="WatchEvent{T}.IsInitialEventsEnd"/>, then the changes. Needs a server that accepts it.
    /// </summary>
    public bool SendInitialEvents { get; init; }
}
