namespace Evariops.Kubernetes;

/// <summary>
/// Whatever went wrong between this client and the API server: catch it to catch them all. Below it,
/// <see cref="KubernetesApiException"/> (the API server refused), <see cref="KubernetesTransportException"/> (no answer,
/// or half of one), <see cref="KubernetesConflictException"/> (every optimistic attempt met a change) and
/// <see cref="KubernetesSerializationException"/> (an answer that does not read).
/// </summary>
/// <remarks>
/// A cancellation the caller asked for is an <see cref="OperationCanceledException"/>, never one of these; a request that
/// ran out of time is a <see cref="KubernetesTransportException"/>, never a cancellation.
/// </remarks>
public class KubernetesException : Exception
{
    /// <summary>Creates an exception.</summary>
    public KubernetesException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    /// <param name="message">The message.</param>
    public KubernetesException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and a cause.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public KubernetesException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The API server gave no answer, or not a whole one: a connection refused or lost, a body cut short, the
/// <see cref="KubernetesApiOptions.RequestTimeout"/> passed. A read was tried again before (<see
/// cref="KubernetesApiOptions.ReadRetries"/>); a write was not, and <b>may have landed</b>: read before writing again.
/// </summary>
public sealed class KubernetesTransportException : KubernetesException
{
    /// <summary>Creates an exception.</summary>
    public KubernetesTransportException()
    {
    }

    /// <summary>Creates an exception with a message.</summary>
    /// <param name="message">The message.</param>
    public KubernetesTransportException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and a cause.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public KubernetesTransportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal KubernetesTransportException(string message, Exception? innerException, bool timeout, bool whileReading)
        : base(message, innerException!)
    {
        IsTimeout = timeout;
        WhileReading = whileReading;
    }

    /// <summary>Whether the request ran out of time, rather than lost its connection.</summary>
    public bool IsTimeout { get; }

    /// <summary>Whether the answer had begun: its status came, and not the whole body.</summary>
    internal bool WhileReading { get; }
}
