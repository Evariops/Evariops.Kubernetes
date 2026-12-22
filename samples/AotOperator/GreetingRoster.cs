using Evariops.Kubernetes;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;

namespace AotOperator;

/// <summary>Why a namespace's roster is left as it is.</summary>
public enum RosterBlocker
{
    /// <summary>The roster names the namespace's greetings already.</summary>
    InSync,
}

/// <summary>A namespace's greetings, as the cache holds them, and its roster as stored.</summary>
/// <param name="Namespace">The namespace.</param>
/// <param name="Names">The greetings' names, in order.</param>
/// <param name="Roster">The roster's names, as stored; <see langword="null"/> when there is none.</param>
public readonly record struct RosterObservation(string Namespace, string Names, string? Roster);

/// <summary>
/// The sample's second model (Observe → Decide → Act, PLAN L5): keeps in each namespace that holds greetings a ConfigMap
/// <c>greetings-roster</c> naming them. Woken by the greetings' cache, keyed by namespace.
/// </summary>
public sealed class GreetingRoster(KubernetesApi api, ResourceInformer<Greeting> greetings, ReconcilerOptions options)
    : Reconciler<string, RosterObservation, V1ConfigMap, RosterBlocker>("GreetingRoster", options)
{
    /// <summary>The roster's name in its namespace.</summary>
    public const string RosterName = "greetings-roster";

    /// <summary>The index of the greetings by namespace.</summary>
    public const string ByNamespace = "namespace";

    /// <summary>The key a greeting wakes: its namespace.</summary>
    /// <param name="greeting">The greeting.</param>
    /// <param name="keys">The keys.</param>
    public static void KeysOf(Greeting greeting, List<string> keys)
    {
        if (greeting.Metadata?.Namespace is { } ns)
        {
            keys.Add(ns);
        }
    }

    /// <inheritdoc/>
    protected override async ValueTask<RosterObservation> ObserveAsync(string key, CancellationToken cancellationToken)
    {
        List<Greeting> present = greetings.GetByIndex(ByNamespace, key);
        var names = new List<string>(present.Count);
        foreach (Greeting greeting in present)
        {
            if (greeting.Metadata?.DeletionTimestamp is null && greeting.Metadata?.Name is { } name)
            {
                names.Add(name);
            }
        }
        names.Sort(StringComparer.Ordinal);
        V1ConfigMap? roster = await api.GetAsync<V1ConfigMap>(key, RosterName, cancellationToken).ConfigureAwait(false);
        return new RosterObservation(key, string.Join(',', names), roster?.Data?.GetValueOrDefault("names"));
    }

    /// <inheritdoc/>
    protected override Verdict<V1ConfigMap, RosterBlocker> Decide(in RosterObservation observation)
        => observation.Roster == observation.Names
            ? Verdict<V1ConfigMap, RosterBlocker>.NoOp(RosterBlocker.InSync)
            : Verdict<V1ConfigMap, RosterBlocker>.Act(new V1ConfigMap
            {
                Metadata = new V1ObjectMeta { Name = RosterName, Namespace = observation.Namespace },
                Data = new Dictionary<string, string> { ["names"] = observation.Names },
            });

    /// <inheritdoc/>
    protected override async ValueTask<ActionResult> ActAsync(string key, V1ConfigMap action, CancellationToken cancellationToken)
    {
        await api.ApplyAsync(action, GreetingController.FieldManager, force: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        return ActionResult.Applied;
    }

    /// <inheritdoc/>
    protected override bool IsSettled(RosterBlocker blocker) => true;
}
