using System.Collections.Concurrent;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes.Tests;

/// <summary>A log that keeps its lines.</summary>
internal sealed class CapturedLog : IKubernetesLog
{
    public ConcurrentQueue<(KubernetesLogLevel Level, string Message)> Lines { get; } = new();

    public bool IsEnabled(KubernetesLogLevel level) => true;

    public void Write(KubernetesLogLevel level, string category, string message, Exception? exception) => Lines.Enqueue((level, message));

    public int Count(KubernetesLogLevel level) => Lines.Count(line => line.Level == level);
}
