namespace Evariops.Kubernetes.Diagnostics;

/// <summary>The levels of <see cref="IKubernetesLog"/>, in the order of <c>Microsoft.Extensions.Logging</c>.</summary>
public enum KubernetesLogLevel
{
    /// <summary>Every step.</summary>
    Trace,

    /// <summary>What helps a diagnosis.</summary>
    Debug,

    /// <summary>What happened.</summary>
    Information,

    /// <summary>What went wrong and was handled.</summary>
    Warning,

    /// <summary>What went wrong and was not.</summary>
    Error,

    /// <summary>What stops the process.</summary>
    Critical,
}

/// <summary>
/// Where the packages write their log. The base packages take no dependency on <c>Microsoft.Extensions.Logging</c>
/// (PLAN D2): <c>Evariops.Kubernetes.Hosting</c> bridges this interface to <c>ILogger</c>. Messages are written through
/// <see cref="KubernetesLog"/>, whose interpolated string handler formats nothing when the level is disabled
/// (PLAN ALLOC-9).
/// </summary>
public interface IKubernetesLog
{
    /// <summary>Whether a level is written.</summary>
    /// <param name="level">The level.</param>
    /// <returns>Whether messages of this level reach the log.</returns>
    bool IsEnabled(KubernetesLogLevel level);

    /// <summary>
    /// Whether a level is written for a category: what <see cref="KubernetesLog"/> asks before it formats a message. A log
    /// without levels per category leaves it out, and answers for the level alone.
    /// </summary>
    /// <param name="level">The level.</param>
    /// <param name="category">Who writes: <c>Evariops.Kubernetes.Informers</c>.</param>
    /// <returns>Whether messages of this level and category reach the log.</returns>
    bool IsEnabled(KubernetesLogLevel level, string category) => IsEnabled(level);

    /// <summary>Writes a message.</summary>
    /// <param name="level">The level.</param>
    /// <param name="category">Who writes: <c>Evariops.Kubernetes.Informers</c>.</param>
    /// <param name="message">The message.</param>
    /// <param name="exception">The exception the message is about, if any.</param>
    void Write(KubernetesLogLevel level, string category, string message, Exception? exception);

    /// <summary>
    /// Opens the scope of work on one object (a reconcile pass): what is logged in it, by the packages or by the
    /// application, carries the object, as <c>k8s.kind</c>, <c>k8s.namespace</c> and <c>k8s.name</c>. Dispose it when the
    /// work ends. A log without scopes returns <see langword="null"/>, and nothing is allocated.
    /// </summary>
    /// <param name="kind">The object's kind.</param>
    /// <param name="ns">Its namespace; <see langword="null"/> when cluster-scoped.</param>
    /// <param name="name">Its name.</param>
    /// <returns>The scope, or <see langword="null"/>.</returns>
    IDisposable? BeginObjectScope(string kind, string? ns, string name) => null;
}

/// <summary>A log that writes nothing.</summary>
public sealed class NullKubernetesLog : IKubernetesLog
{
    /// <summary>The instance.</summary>
    public static NullKubernetesLog Instance { get; } = new();

    private NullKubernetesLog()
    {
    }

    /// <inheritdoc/>
    public bool IsEnabled(KubernetesLogLevel level) => false;

    /// <inheritdoc/>
    public void Write(KubernetesLogLevel level, string category, string message, Exception? exception)
    {
    }
}
