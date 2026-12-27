using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Pods;

namespace Evariops.Kubernetes.Coordination;

/// <summary>The leases of the execution epochs, and their timing. Every name comes from the application (PLAN §3.1, F2).</summary>
public sealed record ExecutionEpochOptions
{
    /// <summary>The namespace of the epochs' leases.</summary>
    public required string Namespace { get; init; }

    /// <summary>
    /// The identity of this process: its pod's incarnation, <c>{name}_{uid}</c> (<see cref="Pods.PodIdentity.Incarnation"/>),
    /// as a rule. An epoch is named <c>{Identity}.{mint}</c>, and an epoch under this identity is an earlier container of
    /// this pod, ended once this one runs. A pod's name alone is shared by a StatefulSet's pod and the one recreated after
    /// it, which may run beside it after a forced deletion: its work would be taken over while it goes on.
    /// </summary>
    public required string Identity { get; init; }

    /// <summary>The prefix of an epoch's lease: the lease is named <c>{LeasePrefix}{mint}</c>, a valid object name.</summary>
    public required string LeasePrefix { get; init; }

    /// <summary>The label every epoch's lease carries, with the value <c>true</c>: the epochs are listed by it.</summary>
    public required string LabelKey { get; init; }

    /// <summary>The annotation an epoch's lease carries the term of its leadership in, while its process leads.</summary>
    public required string TermAnnotation { get; init; }

    /// <summary>Other labels of the epochs' leases; none by default.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// The namespace of the epochs' pods: an epoch whose lease is absent has ended once its pod is gone, or replaced by
    /// another of the same name when the identity is an incarnation. <see langword="null"/> (the default): no pod is
    /// read, and such an epoch is never proven ended, unless it is an earlier container of this pod.
    /// </summary>
    public string? PodNamespace { get; init; }

    /// <summary>How long an epoch's lease may go unchanged before its process counts as stopped. Default: 15 s.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How often this epoch's lease is renewed and the others listed. Default: 5 s.</summary>
    public TimeSpan RenewInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a silent lease is kept as the proof of its epoch's end before a leader deletes it: as long as work the
    /// epoch left may still be found. Default: 1 h.
    /// </summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromHours(1);

    /// <summary>The bound of each call to the API. Default: 5 s.</summary>
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// The execution epoch of this process, and the judge of another epoch's end (PLAN L3, from spdk-csi): proof that the
/// processes before this one have stopped, so that a new leader can take over the work they left.
/// </summary>
/// <remarks>
/// <para>The epoch names its pod and this process, <c>{pod}.{mint}</c>, and holds a lease of its own, renewed for as long
/// as the process lives and stamped with the term of its leadership. Only a leader judges, on a fact: another epoch has
/// ended when it is an earlier container of this pod; when its lease, under a lower term, has been silent for its
/// duration as this process saw it (<see cref="LeaseSilence"/>); or when its lease is absent and its pod gone.</para>
/// <para>A leader deletes the lease of an epoch silent past the retention. An epoch that finds its own lease deleted was
/// judged ended while it was paused: <see cref="RunAsync"/> throws, and the process must stop.</para>
/// <para>An epoch whose lease was never written is invisible: a process does not act as a leader before
/// <see cref="IsEstablished"/>.</para>
/// </remarks>
public sealed class ExecutionEpoch
{
    private const int MaxPodReadsPerPass = 16;
    private const int MaxRemembered = 4096;

    private readonly KubernetesApi _api;
    private readonly ILeadership _leadership;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly LeaseSilence _silence;
    private readonly CancellationTokenSource _ended = new();
    private readonly HashSet<string> _observed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LeadershipTerm?> _proven = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _absent = new(StringComparer.Ordinal);
    private volatile View? _view;
    private volatile bool _established;
    private int _running;

    private sealed record View(LeadershipTerm? Term, Dictionary<string, Seen> Epochs);

    private sealed record Seen(string LeaseName, string? Version, LeadershipTerm? Term, TimeSpan Duration);

    /// <summary>Creates the epoch of this process; nothing is written before <see cref="RunAsync"/>.</summary>
    /// <param name="api">The client.</param>
    /// <param name="leadership">The leadership this process judges under.</param>
    /// <param name="options">The leases and their timing.</param>
    public ExecutionEpoch(KubernetesApi api, ILeadership leadership, ExecutionEpochOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(leadership);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.Namespace, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Identity, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.LeasePrefix, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.LabelKey, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.TermAnnotation, nameof(options));
        if (options.LeaseDuration < TimeSpan.FromSeconds(1) || options.RenewInterval <= TimeSpan.Zero || options.RenewInterval >= options.LeaseDuration)
        {
            throw new ArgumentException("An epoch's lease lasts 1 s at least, and is renewed more often than it lasts.", nameof(options));
        }
        _api = api.Unthrottled(); // a lease does not wait behind the reads of a busy pass
        _leadership = leadership;
        Options = options;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Coordination");
        _silence = new LeaseSilence(_time);
        string mint = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        Current = options.Identity + "." + mint;
        LeaseName = options.LeasePrefix + mint;
    }

    /// <summary>The leases and their timing.</summary>
    public ExecutionEpochOptions Options { get; }

    /// <summary>This process's epoch: <c>{pod}.{mint}</c>.</summary>
    public string Current { get; }

    /// <summary>The name of this epoch's lease.</summary>
    public string LeaseName { get; }

    /// <summary>Whether this epoch's lease was written: other processes can see this epoch.</summary>
    public bool IsEstablished => _established;

    /// <summary>Cancelled once a leader judged this epoch ended and deleted its lease: the process must stop.</summary>
    public CancellationToken Ended => _ended.Token;

    /// <summary>The pod an epoch names; <see langword="null"/> when the text is not an epoch.</summary>
    /// <param name="epoch">The epoch.</param>
    /// <returns>The pod's name, or <see langword="null"/>.</returns>
    public static string? PodOf(string epoch)
    {
        ArgumentNullException.ThrowIfNull(epoch);
        int dot = epoch.LastIndexOf('.');
        if (dot <= 0 || epoch.Length - dot - 1 != 12)
        {
            return null;
        }
        foreach (char c in epoch.AsSpan(dot + 1))
        {
            if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c))
            {
                return null;
            }
        }
        return epoch[..dot];
    }

    /// <summary>
    /// Whether an epoch has ended, as this process can prove it while it leads. Never this epoch, never while this
    /// process does not lead, never an epoch that led under this leadership's term or a later one. Once proven, an end
    /// stays.
    /// </summary>
    /// <param name="epoch">The epoch, as another process wrote it.</param>
    /// <returns>Whether it has ended.</returns>
    public bool HasEnded(string epoch)
    {
        ArgumentNullException.ThrowIfNull(epoch);
        if (epoch == Current || _leadership.Term is not { } term)
        {
            return false;
        }
        if (_proven.ContainsKey(epoch))
        {
            return true;
        }
        if (PodOf(epoch) is not { } pod || _view is not { } view || view.Term != term)
        {
            return false;
        }
        if (view.Epochs.TryGetValue(epoch, out Seen? seen))
        {
            if (Judge(pod, seen, term) is not { } reason)
            {
                return false;
            }
            Prove(epoch, seen.Term, reason);
            return true;
        }
        // Absent from a list taken under this term: an earlier container of this pod has exited, since the kubelet
        // starts a container once the previous one has; another pod's epoch has ended once its pod is gone, which the
        // next pass reads.
        if (pod == Options.Identity)
        {
            Prove(epoch, null, "an earlier container of this pod");
            return true;
        }
        if (_absent.Count < MaxRemembered)
        {
            _absent.TryAdd(epoch, 0);
        }
        return false;
    }

    /// <summary>
    /// Whether every epoch that led under a lower term has ended: the work the previous leaders left can be taken over.
    /// False while this process does not lead, and until a pass has listed the epochs under its term.
    /// </summary>
    public bool PreviousLeadersEnded
    {
        get
        {
            if (_leadership.Term is not { } term || _view is not { } view || view.Term != term)
            {
                return false;
            }
            foreach (KeyValuePair<string, Seen> entry in view.Epochs)
            {
                if (entry.Value.Term is { } led && led < term && !HasEnded(entry.Key))
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>
    /// Renews this epoch's lease and lists the others, every <see cref="ExecutionEpochOptions.RenewInterval"/>, until
    /// <paramref name="cancellationToken"/> is cancelled. Run it for as long as the process lives, its drain included:
    /// a lease that goes silent under work still running would let a leader judge it ended.
    /// </summary>
    /// <param name="cancellationToken">Stops the epoch; its lease then goes silent.</param>
    /// <returns>A task that completes once stopped.</returns>
    /// <exception cref="ExecutionEpochEndedException">A leader judged this epoch ended: the process must stop.</exception>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("An epoch runs once.");
        }
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await PassAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new ExecutionEpochEndedException($"The execution epoch {Current} was judged ended by a leader, which deleted its lease {Options.Namespace}/{LeaseName}.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not ExecutionEpochEndedException and not OutOfMemoryException)
            {
                _log.Warning($"Execution epoch {Current}: the pass failed; the next one renews and lists again.", exception);
            }
            try
            {
                await Task.Delay(Options.RenewInterval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: renew, list, and while leading, read the absent epochs' pods and delete the retired leases.</summary>
    /// <returns><see langword="false"/> once this epoch's lease was deleted by a leader.</returns>
    internal async Task<bool> PassAsync(CancellationToken cancellationToken)
    {
        // Read once: the view is the term's it was listed under.
        LeadershipTerm? term = _leadership.Term;
        if (!await RenewAsync(term, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        View view = await ListAsync(term, cancellationToken).ConfigureAwait(false);
        _view = view;
        if (term is { } led)
        {
            await ReadAbsentPodsAsync(view, cancellationToken).ConfigureAwait(false);
            await DeleteRetiredAsync(view, led, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private string? Judge(string pod, Seen seen, LeadershipTerm term)
    {
        // Never an epoch of this leadership's term or a later one: a process that judged so would end the work of the
        // leader that replaced it.
        if (seen.Term is { } led && led >= term)
        {
            return null;
        }
        if (pod == Options.Identity)
        {
            return "an earlier container of this pod";
        }
        return _silence.SilenceAt(seen.LeaseName, seen.Version) >= seen.Duration ? "its lease is silent" : null;
    }

    private void Prove(string epoch, LeadershipTerm? term, string reason)
    {
        if (_proven.Count >= MaxRemembered)
        {
            _proven.Clear();
        }
        if (_proven.TryAdd(epoch, term))
        {
            _log.Information($"Execution epoch {epoch} has ended ({reason}), as judged by {Current}.");
        }
        _absent.TryRemove(epoch, out _);
    }

    private async Task<bool> RenewAsync(LeadershipTerm? term, CancellationToken cancellationToken)
    {
        using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
        DateTimeOffset now = new MicroTime(_time.GetUtcNow()).Value;
        if (!_established)
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Options.Labels is { } extra)
            {
                foreach (KeyValuePair<string, string> label in extra)
                {
                    labels[label.Key] = label.Value;
                }
            }
            labels[Options.LabelKey] = "true";
            var lease = new V1Lease
            {
                Metadata = new V1ObjectMeta
                {
                    Name = LeaseName,
                    Namespace = Options.Namespace,
                    Labels = labels,
                    Annotations = term is { } t ? new Dictionary<string, string>(StringComparer.Ordinal) { [Options.TermAnnotation] = t.ToString() } : null,
                },
                Spec = new V1LeaseSpec
                {
                    HolderIdentity = Current,
                    LeaseDurationSeconds = (int)Math.Ceiling(Options.LeaseDuration.TotalSeconds),
                    AcquireTime = now,
                    RenewTime = now,
                },
            };
            if (await _api.CreateIfAbsentAsync(lease, null, call.Token).ConfigureAwait(false) is not null)
            {
                _established = true;
                return true;
            }
            // An earlier create landed after its call gave up: the lease is this epoch's.
            _established = true;
        }
        try
        {
            await _api.PatchAsync<PartialObjectMetadata<V1Lease>>(Options.Namespace, LeaseName, Renewal(term, now), null, call.Token).ConfigureAwait(false);
            return true;
        }
        catch (KubernetesApiException exception) when (exception.IsNotFound)
        {
            // Only a leader deletes an epoch's lease, once it judged it ended: recreating it would vouch for a process
            // already replaced.
            _log.Write(KubernetesLogLevel.Critical, $"Execution epoch {Current}: its lease was deleted by a leader that judged it ended. The process must stop.");
            _ended.Cancel();
            return false;
        }
    }

    /// <summary><c>{"metadata":{"annotations":{term}},"spec":{"renewTime":…}}</c>: no precondition, only this process writes it.</summary>
    private KubernetesPatch Renewal(LeadershipTerm? term, DateTimeOffset now)
    {
        var buffer = new ArrayBufferWriter<byte>(128);
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{"u8);
        if (term is { } t)
        {
            writer.WriteRaw("\"metadata\":{\"annotations\":{"u8);
            writer.WriteString(Options.TermAnnotation);
            writer.WriteRaw(":"u8);
            writer.WriteString(t.ToString());
            writer.WriteRaw("}},"u8);
        }
        writer.WriteRaw("\"spec\":{\"renewTime\":"u8);
        MicroTime.WriteJson(ref writer, new MicroTime(now));
        writer.WriteRaw("}}"u8);
        writer.Flush();
        return new KubernetesPatch(PatchType.Merge, buffer.WrittenMemory);
    }

    private async Task<View> ListAsync(LeadershipTerm? term, CancellationToken cancellationToken)
    {
        using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
        KubernetesList<V1Lease> list = await _api.ListAllAsync<V1Lease>(Options.Namespace,
            new ListOptions { LabelSelector = Options.LabelKey + "=true" }, call.Token).ConfigureAwait(false);
        var epochs = new Dictionary<string, Seen>(StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (V1Lease lease in list.Items)
        {
            string? epoch = lease.Spec?.HolderIdentity;
            string? name = lease.Metadata?.Name;
            if (string.IsNullOrEmpty(epoch) || string.IsNullOrEmpty(name) || epoch == Current)
            {
                continue;
            }
            string? version = lease.Metadata!.ResourceVersion;
            _silence.Observe(name, version);
            listed.Add(name);
            LeadershipTerm? led = lease.Metadata.Annotations?.TryGetValue(Options.TermAnnotation, out string? raw) == true
                && LeadershipTerm.TryParse(raw, out LeadershipTerm parsed) ? parsed : null;
            TimeSpan duration = lease.Spec!.LeaseDurationSeconds is int seconds && TimeSpan.FromSeconds(seconds) > Options.LeaseDuration
                ? TimeSpan.FromSeconds(seconds)
                : Options.LeaseDuration;
            epochs[epoch] = new Seen(name, version, led, duration);
        }
        // A lease gone from the list is forgotten.
        foreach (string name in _observed)
        {
            if (!listed.Contains(name))
            {
                _silence.Forget(name);
            }
        }
        _observed.Clear();
        _observed.UnionWith(listed);
        return new View(term, epochs);
    }

    private async Task ReadAbsentPodsAsync(View view, CancellationToken cancellationToken)
    {
        if (Options.PodNamespace is not { } podNamespace)
        {
            return;
        }
        int reads = 0;
        foreach (string epoch in _absent.Keys)
        {
            if (reads++ >= MaxPodReadsPerPass)
            {
                break;
            }
            _absent.TryRemove(epoch, out _);
            if (view.Epochs.ContainsKey(epoch) || PodOf(epoch) is not { } pod)
            {
                continue;
            }
            (string podName, string? uid) = PodIdentity.OfHolder(pod);
            using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
            V1PartialObjectMetadata? found = await _api.GetMetadataAsync<V1Pod>(podNamespace, podName, call.Token).ConfigureAwait(false);
            if (found is null)
            {
                Prove(epoch, null, $"its pod {podName} is gone");
            }
            else if (uid is not null && found.Metadata?.Uid is { } current && current != uid)
            {
                Prove(epoch, null, $"its pod {podName} was replaced by another of the same name");
            }
        }
    }

    private async Task DeleteRetiredAsync(View view, LeadershipTerm term, CancellationToken cancellationToken)
    {
        foreach (KeyValuePair<string, Seen> entry in view.Epochs)
        {
            Seen seen = entry.Value;
            if ((seen.Term is { } led && led >= term) || !(_silence.SilenceAt(seen.LeaseName, seen.Version) >= Options.Retention))
            {
                continue;
            }
            try
            {
                using var call = new KubernetesApi.Deadline(Options.CallTimeout, _time, cancellationToken);
                if (await _api.DeleteAsync<V1Lease>(Options.Namespace, seen.LeaseName, new DeleteOptions { ResourceVersion = seen.Version }, call.Token).ConfigureAwait(false))
                {
                    Prove(entry.Key, seen.Term, "its lease was silent past its retention");
                }
            }
            catch (KubernetesApiException exception) when (exception.IsConflict)
            {
                // Renewed since the list: the next pass judges it again.
            }
        }
    }
}

/// <summary>A leader judged this process's execution epoch ended, and deleted its lease: the process must stop.</summary>
public sealed class ExecutionEpochEndedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ExecutionEpochEndedException()
        : base("The execution epoch was judged ended.")
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Why.</param>
    public ExecutionEpochEndedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    /// <param name="message">Why.</param>
    /// <param name="innerException">The cause.</param>
    public ExecutionEpochEndedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
