using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>A resource whose status carries conditions of the metav1 shape (PLAN L4): what the runtime reads instead of reflection.</summary>
public interface IHasConditions
{
    /// <summary>The conditions of the status, created when <paramref name="create"/> and absent.</summary>
    /// <param name="create">Whether to create the status and its list when they are absent.</param>
    /// <returns>The conditions; <see langword="null"/> when absent and not created.</returns>
    List<V1Condition>? GetConditions(bool create);
}

/// <summary>
/// Conditions of the metav1 shape (PLAN L4): <c>lastTransitionTime</c> moves on a real transition of the status alone,
/// <c>observedGeneration</c> is set, the clock is injected. The types and reasons are the application's (F2).
/// </summary>
public static class Conditions
{
    /// <summary>The status of a condition that holds.</summary>
    public const string True = "True";

    /// <summary>The status of a condition that does not hold.</summary>
    public const string False = "False";

    /// <summary>The status of a condition not known.</summary>
    public const string Unknown = "Unknown";

    /// <summary>A condition of a list; <see langword="null"/> when absent.</summary>
    /// <param name="conditions">The list.</param>
    /// <param name="type">The type.</param>
    /// <returns>The condition, or <see langword="null"/>.</returns>
    public static V1Condition? Find(IReadOnlyList<V1Condition>? conditions, string type)
    {
        if (conditions is null)
        {
            return null;
        }
        foreach (V1Condition condition in conditions)
        {
            if (condition.Type == type)
            {
                return condition;
            }
        }
        return null;
    }

    /// <summary>Whether a condition holds.</summary>
    /// <param name="conditions">The list.</param>
    /// <param name="type">The type.</param>
    /// <returns>Whether it is present with the status <see cref="True"/>.</returns>
    public static bool IsTrue(IReadOnlyList<V1Condition>? conditions, string type) => Find(conditions, type)?.Status == True;

    /// <summary>
    /// Sets a condition: added if absent, its reason, message and generation updated, and its
    /// <c>lastTransitionTime</c> moved only when its status changes.
    /// </summary>
    /// <param name="conditions">The list.</param>
    /// <param name="type">The type.</param>
    /// <param name="status"><see cref="True"/>, <see cref="False"/> or <see cref="Unknown"/>.</param>
    /// <param name="reason">The reason, CamelCase.</param>
    /// <param name="message">The message, for a human.</param>
    /// <param name="observedGeneration">The generation the condition was computed from.</param>
    /// <param name="now">The clock's instant.</param>
    /// <returns>Whether anything changed.</returns>
    public static bool Set(List<V1Condition> conditions, string type, string status, string reason, string? message, long? observedGeneration, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ArgumentException.ThrowIfNullOrEmpty(type);
        ArgumentException.ThrowIfNullOrEmpty(status);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        V1Condition? condition = Find(conditions, type);
        if (condition is null)
        {
            conditions.Add(new V1Condition
            {
                Type = type,
                Status = status,
                Reason = reason,
                Message = message ?? "",
                ObservedGeneration = observedGeneration,
                LastTransitionTime = new KubeTime(now),
            });
            return true;
        }
        bool changed = false;
        if (condition.Status != status)
        {
            condition.Status = status;
            condition.LastTransitionTime = new KubeTime(now);
            changed = true;
        }
        if (condition.Reason != reason)
        {
            condition.Reason = reason;
            changed = true;
        }
        if (condition.Message != (message ?? ""))
        {
            condition.Message = message ?? "";
            changed = true;
        }
        if (condition.ObservedGeneration != observedGeneration)
        {
            condition.ObservedGeneration = observedGeneration;
            changed = true;
        }
        return changed;
    }

    /// <summary>Removes a condition.</summary>
    /// <param name="conditions">The list.</param>
    /// <param name="type">The type.</param>
    /// <returns>Whether it was there.</returns>
    public static bool Remove(List<V1Condition> conditions, string type)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        for (int i = 0; i < conditions.Count; i++)
        {
            if (conditions[i].Type == type)
            {
                conditions.RemoveAt(i);
                return true;
            }
        }
        return false;
    }
}
