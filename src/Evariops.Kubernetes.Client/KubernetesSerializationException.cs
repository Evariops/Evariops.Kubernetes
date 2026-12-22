namespace Evariops.Kubernetes;

/// <summary>A response of the API server that does not read as the type the client expected.</summary>
public sealed class KubernetesSerializationException : KubernetesException
{
    /// <summary>Creates the exception.</summary>
    public KubernetesSerializationException()
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What did not read.</param>
    public KubernetesSerializationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">What did not read.</param>
    /// <param name="innerException">The cause.</param>
    public KubernetesSerializationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
