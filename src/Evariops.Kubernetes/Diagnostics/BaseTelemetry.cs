using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Evariops.Kubernetes.Diagnostics;

/// <summary>The base package's instruments, on the library's meter (<see cref="KubernetesTelemetry.Meter"/>, PLAN §4.6).</summary>
internal static class BaseTelemetry
{
    internal static readonly Counter<long> LeadershipTransitions = KubernetesTelemetry.Meter.CreateCounter<long>(
        "k8s.leader.transitions", "{transition}", "Leaderships taken, lost and released, by lease.");

    internal static readonly Counter<long> CertificateRotations = KubernetesTelemetry.Meter.CreateCounter<long>(
        "k8s.certificate.rotations", "{rotation}", "Mounted certificates taken after a change, and changes refused, by name.");

    /// <summary>Counts a leadership's transition: <c>acquired</c>, <c>lost</c> or <c>released</c>.</summary>
    internal static void Transition(string ns, string lease, string transition)
    {
        if (LeadershipTransitions.Enabled)
        {
            LeadershipTransitions.Add(1, new TagList { { "k8s.namespace", ns }, { "k8s.lease", lease }, { "k8s.leader.transition", transition } });
        }
    }
}
