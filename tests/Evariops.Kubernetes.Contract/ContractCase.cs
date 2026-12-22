namespace Evariops.Kubernetes.Contract;

/// <summary>Where a contract case runs.</summary>
public enum ContractTarget
{
    /// <summary>The fake API server and every real one.</summary>
    Both,

    /// <summary>Real API servers only: behaviour the fake deliberately does not simulate (PLAN §6.1).</summary>
    RealOnly,
}

/// <summary>One case of the contract: a name, where it runs, and its body.</summary>
/// <param name="Name">The case's name.</param>
/// <param name="Target">Where it runs.</param>
/// <param name="Run">The body.</param>
public sealed record ContractCase(string Name, ContractTarget Target, Func<ContractContext, Task> Run)
{
    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>What a case gets: a client, its own namespace, and whether the server is real.</summary>
/// <param name="Api">The client.</param>
/// <param name="Namespace">A namespace created for this case alone.</param>
/// <param name="IsReal">Whether the API server is real.</param>
/// <param name="CancellationToken">Cancels the case.</param>
public sealed record ContractContext(KubernetesApi Api, string Namespace, bool IsReal, CancellationToken CancellationToken);

/// <summary>A contract case that failed.</summary>
public sealed class ContractException(string message) : Exception(message);

/// <summary>The assertions of the suite, without a test framework.</summary>
public static class Check
{
    /// <summary>Fails unless the condition holds.</summary>
    /// <param name="condition">The condition.</param>
    /// <param name="what">What was expected.</param>
    public static void True(bool condition, string what)
    {
        if (!condition)
        {
            throw new ContractException("Expected " + what);
        }
    }

    /// <summary>Fails unless the values are equal.</summary>
    /// <typeparam name="T">The values' type.</typeparam>
    /// <param name="expected">The expected value.</param>
    /// <param name="actual">The actual value.</param>
    /// <param name="what">What is compared.</param>
    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new ContractException($"{what}: expected {expected}, got {actual}");
        }
    }

    /// <summary>Fails unless the call throws a <see cref="KubernetesApiException"/> that satisfies the predicate.</summary>
    /// <param name="call">The call.</param>
    /// <param name="predicate">What the exception must be.</param>
    /// <param name="what">What was expected.</param>
    /// <returns>The exception.</returns>
    public static async Task<KubernetesApiException> RefusedAsync(Func<Task> call, Func<KubernetesApiException, bool> predicate, string what)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (KubernetesApiException exception)
        {
            if (!predicate(exception))
            {
                throw new ContractException($"Expected {what}, got {(int)exception.StatusCode} {exception.Reason}: {exception.Message}");
            }
            return exception;
        }
        throw new ContractException($"Expected {what}, but the call succeeded");
    }
}
