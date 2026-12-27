using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Evariops.Formats.SimdJson;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Operators;

/// <summary>The type of an Event.</summary>
public enum EventType
{
    /// <summary>Something happened as it should.</summary>
    Normal,

    /// <summary>Something needs attention.</summary>
    Warning,
}

/// <summary>How an <see cref="EventRecorder"/> writes. The controller's name comes from the application (PLAN F2).</summary>
public sealed record EventRecorderOptions
{
    /// <summary>
    /// The <c>reportingController</c> of every Event, the application's: <c>garnet.evariops.io/operator</c>. It is part of
    /// each Event's name, so that two applications never write the same Event.
    /// </summary>
    public required string ReportingController { get; init; }

    /// <summary>The <c>reportingInstance</c>; by default the host's name, which is the pod's.</summary>
    public string? ReportingInstance { get; init; }

    /// <summary>The writes waiting at most. Past it a Normal Event is dropped, and a Warning evicts the oldest Normal.</summary>
    public int Capacity { get; init; } = 1000;

    /// <summary>The Events remembered at most, to count their repetitions; the stalest go first.</summary>
    public int Remembered { get; init; } = 4096;

    /// <summary>The writes per second, in the long run.</summary>
    public double WritesPerSecond { get; init; } = 20;

    /// <summary>The writes allowed at once after a quiet time.</summary>
    public int Burst { get; init; } = 50;

    /// <summary>
    /// An Event repeated is written at most this often: its <c>series</c> carries the count observed meanwhile.
    /// </summary>
    public TimeSpan SeriesInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An Event whose note changes is replaced at most this often, with the latest note: a progress message that moves at
    /// each pass does not make a write at each pass.
    /// </summary>
    public TimeSpan NoteInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>An Event not observed for this long is forgotten: observed again, it is looked up anew.</summary>
    public TimeSpan ForgetAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long the writes waiting at the stop are given.</summary>
    public TimeSpan FlushTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Writes events.k8s.io/v1 Events (PLAN L4, from mssql-operator's publishers, with the aggregation of Garnet.Operator and
/// spdk-csi): recording never waits and never throws; one worker writes, at a bounded rate.
/// </summary>
/// <remarks>
/// <para>An Event is the same Event when its object, type, reason and action are the same, whatever its note: a note that
/// varies (an exception's text, a progress) replaces the Event instead of adding one per variant (H-04 of both
/// lineages). Its name is deterministic, the object's name and a hash of that identity, so that a restarted process,
/// or the next leader, continues the series instead of starting another Event.</para>
/// <para>A repeated Event raises its <c>series</c>, written at most each <see cref="EventRecorderOptions.SeriesInterval"/>;
/// a note that changes replaces the Event (its note cannot be updated), at most each
/// <see cref="EventRecorderOptions.NoteInterval"/>, with the latest note. Events are the least of the writes: under
/// pressure they go first, Normal before Warning, and every one dropped is counted (<c>k8s.events.dropped</c>).</para>
/// <para>The role needs <c>create</c>, <c>get</c>, <c>patch</c> and <c>delete</c> on <c>events.k8s.io</c> Events.</para>
/// </remarks>
public sealed class EventRecorder
{
    // events.k8s.io/v1 validation: note up to 1 KiB, reason, action and reportingInstance up to 128 bytes.
    private const int NoteLimit = 1024;
    private const int FieldLimit = 128;
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(1);

    private readonly KubernetesApi _api;
    private readonly TimeProvider _time;
    private readonly KubernetesLog _log;
    private readonly string _instance;
    private readonly Lock _gate = new();
    private readonly Dictionary<EventKey, Entry> _events = [];
    private readonly LinkedList<Entry> _warnings = new();
    private readonly LinkedList<Entry> _normals = new();
    private readonly PriorityQueue<Entry, long> _deferred = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly long _period;
    // The intervals and the rate are measured on the monotonic clock, from _origin: a step of the wall clock (NTP, a
    // virtual machine resumed) neither holds the Events back nor lets a burst through. The wall clock dates them only.
    private readonly long _origin;
    private double _tokens;
    private TimeSpan _refilled;
    private long _dropped;
    private int _deferredLive;
    private int _running;
    private long? _warnedAt;

    /// <summary>Creates a recorder; <see cref="RunAsync"/> writes.</summary>
    /// <param name="api">The client.</param>
    /// <param name="options">The controller's name, the bounds and the intervals.</param>
    public EventRecorder(KubernetesApi api, EventRecorderOptions options)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.ReportingController, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Capacity, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Remembered, options.Capacity, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Burst, 1, nameof(options));
        if (!(options.WritesPerSecond > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The rate is not positive.");
        }
        _api = api;
        Options = options;
        _time = api.Options.TimeProvider;
        _log = new KubernetesLog(api.Options.Log, "Evariops.Kubernetes.Events");
        _instance = Truncate(options.ReportingInstance ?? Environment.MachineName, FieldLimit);
        _period = (long)(TimeSpan.TicksPerSecond / options.WritesPerSecond);
        _tokens = options.Burst;
        _origin = _time.GetTimestamp();
    }

    private TimeSpan Now => _time.GetElapsedTime(_origin);

    /// <summary>The controller's name, the bounds and the intervals.</summary>
    public EventRecorderOptions Options { get; }

    /// <summary>The writes waiting now.</summary>
    public int Pending
    {
        get
        {
            lock (_gate)
            {
                return _warnings.Count + _normals.Count + _deferredLive;
            }
        }
    }

    /// <summary>The Events dropped since the start: queue full, memory full, or refused by the API server.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Records a Normal Event about an object.</summary>
    /// <typeparam name="T">The object's resource, which gives the Event's <c>regarding</c>.</typeparam>
    /// <param name="regarding">The object.</param>
    /// <param name="reason">Why, in one CamelCase word: <c>Scaled</c>.</param>
    /// <param name="note">What, for a person.</param>
    /// <param name="action">What was done, machine-readable; the reason by default.</param>
    public void Normal<T>(T regarding, string reason, string note, string? action = null)
        where T : class, IKubernetesResource<T>
        => Record(regarding, EventType.Normal, reason, note, action);

    /// <summary>Records a Warning Event about an object.</summary>
    /// <typeparam name="T">The object's resource, which gives the Event's <c>regarding</c>.</typeparam>
    /// <param name="regarding">The object.</param>
    /// <param name="reason">Why, in one CamelCase word: <c>FailoverFailed</c>.</param>
    /// <param name="note">What, for a person.</param>
    /// <param name="action">What was done, machine-readable; the reason by default.</param>
    public void Warning<T>(T regarding, string reason, string note, string? action = null)
        where T : class, IKubernetesResource<T>
        => Record(regarding, EventType.Warning, reason, note, action);

    /// <summary>Records an Event about an object. It never waits and never throws: a bad call is logged and ignored.</summary>
    /// <typeparam name="T">The object's resource, which gives the Event's <c>regarding</c>.</typeparam>
    /// <param name="regarding">The object.</param>
    /// <param name="type">Normal or Warning.</param>
    /// <param name="reason">Why, in one CamelCase word.</param>
    /// <param name="note">What, for a person.</param>
    /// <param name="action">What was done, machine-readable; the reason by default.</param>
    public void Record<T>(T regarding, EventType type, string reason, string note, string? action = null)
        where T : class, IKubernetesResource<T>
    {
        if (regarding?.Metadata?.Name is not { Length: > 0 } name || string.IsNullOrEmpty(reason))
        {
            _log.Debug($"An Event without an object or a reason is ignored ({reason}).");
            return;
        }
        ResourceDescriptor descriptor = T.Descriptor;
        string? ns = descriptor.Scope == ResourceScope.Namespaced ? regarding.Metadata.Namespace : null;
        var key = new EventKey(descriptor.ApiVersion, descriptor.Kind, ns, name, regarding.Metadata.Uid ?? "", type,
            Truncate(reason, FieldLimit), Truncate(string.IsNullOrEmpty(action) ? reason : action, FieldLimit));
        note = Truncate(note ?? "", NoteLimit);
        DateTimeOffset now = _time.GetUtcNow();
        bool wake;
        lock (_gate)
        {
            if (_events.TryGetValue(key, out Entry? entry))
            {
                entry.Observe(note, now);
            }
            else
            {
                if (_events.Count >= Options.Remembered && !MakeRoom(now))
                {
                    Drop(type, "memory");
                    return;
                }
                entry = new Entry(key, EventName(key, Options.ReportingController), ns ?? "default", note, now);
                _events.Add(key, entry);
            }
            wake = Schedule(entry, Now);
        }
        // A repeat already waiting for its interval changes nothing the worker waits for: an Event storm aggregated in
        // its window wakes nothing, writes nothing, allocates nothing.
        if (wake)
        {
            Signal();
        }
    }

    /// <summary>
    /// Writes until <paramref name="cancellationToken"/> is cancelled, then writes what waits within
    /// <see cref="EventRecorderOptions.FlushTimeout"/>, intervals and rate aside. Never throws.
    /// </summary>
    /// <param name="cancellationToken">Stops the recorder.</param>
    /// <returns>A task that completes once stopped and flushed.</returns>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            throw new InvalidOperationException("The recorder already runs.");
        }
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Work? work;
                lock (_gate)
                {
                    work = Take(Now);
                }
                if (work is null)
                {
                    await WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                TimeSpan wait = TakeToken();
                if (wait > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Release(work.Value.Entry, written: false);
                        break;
                    }
                }
                await WriteAsync(work.Value, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            using var flush = new CancellationTokenSource(Options.FlushTimeout, _time);
            await FlushAsync(flush.Token).ConfigureAwait(false);
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Writes every Event waiting now, intervals and rate aside: at the stop, and in tests. Never throws.</summary>
    /// <param name="cancellationToken">Gives up the writes left.</param>
    /// <returns>A task that completes once they are written, or given up.</returns>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Work? work;
            lock (_gate)
            {
                work = Take(TimeSpan.MaxValue);
            }
            if (work is null)
            {
                return;
            }
            await WriteAsync(work.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- Scheduling, under the gate. ----

    /// <summary>An entry with something to write goes in the queue when its interval is over, else waits for it.</summary>
    // Whether the worker has to wake: an Event ready now, or a deadline before every one it knows of.
    private bool Schedule(Entry entry, TimeSpan now)
    {
        if (entry.Queued || entry.InFlight || !entry.Dirty)
        {
            return false;
        }
        TimeSpan interval = entry.WrittenNote == entry.Note ? Options.SeriesInterval : Options.NoteInterval;
        TimeSpan due = entry.WrittenNote is null ? now
            : interval >= TimeSpan.MaxValue - entry.LastWritten ? TimeSpan.MaxValue : entry.LastWritten + interval;
        if (due <= now)
        {
            Enqueue(entry);
            return true;
        }
        if (entry.DeferredUntil is not { } deferred || due < deferred)
        {
            bool earliest = !_deferred.TryPeek(out _, out long first) || due.Ticks < first;
            // A heap entry deferred later stays, stale: it is skipped when taken.
            if (entry.DeferredUntil is null)
            {
                _deferredLive++;
            }
            entry.DeferredUntil = due;
            _deferred.Enqueue(entry, due.Ticks);
            return earliest;
        }
        return false;
    }

    private void Enqueue(Entry entry)
    {
        Undefer(entry);
        if (_warnings.Count + _normals.Count >= Options.Capacity)
        {
            if (entry.Key.Type == EventType.Warning && _normals.First is { } oldest)
            {
                _normals.Remove(oldest);
                Discard(oldest.Value, "full");
            }
            else
            {
                Discard(entry, "full");
                return;
            }
        }
        (entry.Key.Type == EventType.Warning ? _warnings : _normals).AddLast(entry.Node);
        entry.Queued = true;
    }

    /// <summary>The next write: the deferred entries due are queued first, then Warnings go before Normals.</summary>
    private Work? Take(TimeSpan now)
    {
        while (_deferred.TryPeek(out Entry? deferred, out long due) && due <= now.Ticks)
        {
            _deferred.Dequeue();
            if (deferred.DeferredUntil?.Ticks == due)
            {
                Undefer(deferred);
                if (!deferred.Queued && !deferred.InFlight && deferred.Dirty)
                {
                    Enqueue(deferred);
                }
            }
        }
        LinkedListNode<Entry>? node = _warnings.First ?? _normals.First;
        if (node is null)
        {
            return null;
        }
        node.List!.Remove(node);
        Entry entry = node.Value;
        entry.Queued = false;
        entry.InFlight = true;
        return new Work(entry, entry.Note, entry.Count, entry.FirstSeen, entry.LastObserved, entry.WrittenNote);
    }

    /// <summary>What an entry wanted written is lost: it goes back to what was written, or is forgotten.</summary>
    private void Discard(Entry entry, string cause)
    {
        entry.Queued = false;
        Undefer(entry);
        entry.Revert();
        if (entry.WrittenNote is null)
        {
            _events.Remove(entry.Key);
        }
        Drop(entry.Key.Type, cause);
    }

    private void Undefer(Entry entry)
    {
        if (entry.DeferredUntil is not null)
        {
            entry.DeferredUntil = null;
            _deferredLive--;
        }
    }

    /// <summary>Forgets the entries not observed for a while, else the stalest idle one.</summary>
    private bool MakeRoom(DateTimeOffset now)
    {
        Entry? stalest = null;
        List<EventKey>? forgotten = null;
        foreach (Entry entry in _events.Values)
        {
            if (entry.Queued || entry.InFlight || entry.DeferredUntil is not null)
            {
                continue;
            }
            if (now - entry.LastObserved >= Options.ForgetAfter)
            {
                (forgotten ??= []).Add(entry.Key);
            }
            else if (stalest is null || entry.LastObserved < stalest.LastObserved)
            {
                stalest = entry;
            }
        }
        if (forgotten is not null)
        {
            foreach (EventKey key in forgotten)
            {
                _events.Remove(key);
            }
            return true;
        }
        return stalest is not null && _events.Remove(stalest.Key);
    }

    private void Release(Entry entry, bool written)
    {
        TimeSpan now = Now;
        lock (_gate)
        {
            entry.InFlight = false;
            if (written)
            {
                entry.LastWritten = now;
            }
            Schedule(entry, now);
        }
        Signal();
    }

    private void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            _signal.Release();
        }
    }

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        long? next;
        lock (_gate)
        {
            next = _deferred.TryPeek(out _, out long due) ? due : null;
        }
        if (next is not { } due2)
        {
            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        TimeSpan delay = TimeSpan.FromTicks(due2) - Now;
        if (delay <= TimeSpan.Zero)
        {
            return;
        }
        // A timer's bound; the worker looks again past it.
        delay = delay < MaxWait ? delay : MaxWait;
        using var timeout = new CancellationTokenSource(delay, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await _signal.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>A token of the bucket, or how long until one: only the worker takes them.</summary>
    private TimeSpan TakeToken()
    {
        TimeSpan now = Now;
        _tokens = Math.Min(Options.Burst, _tokens + ((double)(now - _refilled).Ticks / _period));
        _refilled = now;
        if (_tokens >= 1)
        {
            _tokens--;
            return TimeSpan.Zero;
        }
        long wait = (long)Math.Ceiling((1 - _tokens) * _period);
        _tokens--;
        return TimeSpan.FromTicks(wait);
    }

    // ---- Writes, outside the gate. ----

    private async Task WriteAsync(Work work, CancellationToken cancellationToken)
    {
        Entry entry = work.Entry;
        try
        {
            int written;
            if (work.WrittenNote is null)
            {
                written = await CreateOrContinueAsync(work, cancellationToken).ConfigureAwait(false);
            }
            else if (work.WrittenNote != work.Note)
            {
                await _api.DeleteAsync<Eventsv1Event>(entry.Namespace, entry.Name, null, cancellationToken).ConfigureAwait(false);
                written = await CreateOrContinueAsync(work, cancellationToken).ConfigureAwait(false);
            }
            else if (await PatchSeriesAsync(entry, work.Count, work.LastObserved, cancellationToken).ConfigureAwait(false))
            {
                written = work.Count;
            }
            else
            {
                // Gone: an Event lives an hour by default. Written again, its series kept.
                written = await CreateOrContinueAsync(work, cancellationToken).ConfigureAwait(false);
            }
            lock (_gate)
            {
                entry.Written(work.Note, written, work.FirstSeen);
            }
            Release(entry, written: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopping: the entry stays dirty, for the flush.
            Release(entry, written: false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Whatever it is: an Event that cannot be written is lost, and never stops the operator that recorded it.
            lock (_gate)
            {
                entry.InFlight = false;
                entry.Revert();
                if (entry.WrittenNote is null)
                {
                    _events.Remove(entry.Key);
                }
                Drop(entry.Key.Type, "failed");
            }
            Failed(entry, exception);
        }
    }

    /// <summary>
    /// Creates the Event; if it exists, written by this controller before a restart or by its previous leader, its series
    /// continues, or it is replaced when its note is another. Returns the count written.
    /// </summary>
    private async Task<int> CreateOrContinueAsync(Work work, CancellationToken cancellationToken)
    {
        Entry entry = work.Entry;
        try
        {
            await _api.CreateAsync(Build(entry, work.Note, work.Count, work.FirstSeen, work.LastObserved), null, cancellationToken).ConfigureAwait(false);
            return work.Count;
        }
        catch (KubernetesApiException exception) when (exception.IsAlreadyExists)
        {
            Eventsv1Event? stored = await _api.GetAsync<Eventsv1Event>(entry.Namespace, entry.Name, cancellationToken).ConfigureAwait(false);
            if (stored?.Note == work.Note)
            {
                int before = stored.Series?.Count ?? 1;
                int count = before + work.Count;
                if (await PatchSeriesAsync(entry, count, work.LastObserved, cancellationToken).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        // The occurrences observed meanwhile count on top of the stored ones.
                        entry.Continue(work.Note, before);
                    }
                    return count;
                }
            }
            else if (stored is not null)
            {
                await _api.DeleteAsync<Eventsv1Event>(entry.Namespace, entry.Name, null, cancellationToken).ConfigureAwait(false);
            }
            await _api.CreateAsync(Build(entry, work.Note, work.Count, work.FirstSeen, work.LastObserved), null, cancellationToken).ConfigureAwait(false);
            return work.Count;
        }
    }

    /// <summary>The series patched; false when the Event is gone.</summary>
    private async Task<bool> PatchSeriesAsync(Entry entry, int count, DateTimeOffset lastObserved, CancellationToken cancellationToken)
    {
        using var buffer = new PooledBufferWriter(128);
        var writer = new SimdJsonWriter(buffer);
        writer.WriteRaw("{\"series\":{\"count\":"u8);
        writer.WriteNumber(count);
        writer.WriteRaw(",\"lastObservedTime\":"u8);
        MicroTime.WriteJson(ref writer, new MicroTime(lastObserved));
        writer.WriteRaw("}}"u8);
        writer.Flush();
        try
        {
            await _api.PatchAsync<PartialObjectMetadata<Eventsv1Event>>(entry.Namespace, entry.Name,
                new KubernetesPatch(PatchType.Merge, buffer.WrittenMemory), null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (KubernetesApiException exception) when (exception.IsNotFound)
        {
            return false;
        }
    }

    private Eventsv1Event Build(Entry entry, string note, int count, DateTimeOffset firstSeen, DateTimeOffset lastObserved) => new()
    {
        Metadata = new V1ObjectMeta { Name = entry.Name, Namespace = entry.Namespace },
        EventTime = new MicroTime(firstSeen),
        Series = count >= 2 ? new Eventsv1EventSeries { Count = count, LastObservedTime = new MicroTime(lastObserved) } : null,
        ReportingController = Options.ReportingController,
        ReportingInstance = _instance,
        Action = entry.Key.Action,
        Reason = entry.Key.Reason,
        Type = entry.Key.Type == EventType.Warning ? "Warning" : "Normal",
        Note = note,
        Regarding = new V1ObjectReference
        {
            ApiVersion = entry.Key.ApiVersion,
            Kind = entry.Key.Kind,
            Name = entry.Key.Name,
            Namespace = entry.Key.Namespace,
            Uid = entry.Key.Uid.Length > 0 ? entry.Key.Uid : null,
        },
    };

    private void Drop(EventType type, string cause)
    {
        Interlocked.Increment(ref _dropped);
        OperatorTelemetry.EventsDropped.Add(1, new TagList { { "k8s.event.type", type == EventType.Warning ? "Warning" : "Normal" }, { "cause", cause } });
    }

    /// <summary>A refused write is logged as a warning once a minute at most (a missing verb in the role refuses them all).</summary>
    private void Failed(Entry entry, Exception exception)
    {
        bool warn;
        lock (_gate)
        {
            // No value until the first failure: a sentinel in the far past overflows the subtraction, and stays silent.
            warn = _warnedAt is not { } warned || _time.GetElapsedTime(warned) >= TimeSpan.FromMinutes(1);
            if (warn)
            {
                _warnedAt = _time.GetTimestamp();
            }
        }
        if (warn)
        {
            _log.Warning($"The Event {entry.Key.Reason} on {entry.Key.Kind} {entry.Key.Name} could not be written; others may fail alike.", exception);
        }
        else
        {
            _log.Debug($"The Event {entry.Key.Reason} on {entry.Key.Kind} {entry.Key.Name} could not be written: {exception.Message}");
        }
    }

    /// <summary>
    /// The object's name, made a valid DNS subdomain and shortened, then 16 hex digits of the hash of the Event's identity
    /// and of the controller's name.
    /// </summary>
    internal static string EventName(EventKey key, string controller)
    {
        string identity = string.Join('\u001f', key.ApiVersion, key.Kind, key.Namespace ?? "", key.Name, key.Uid,
            key.Type == EventType.Warning ? "Warning" : "Normal", key.Reason, key.Action, controller);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(identity), hash);
        const int MaxPrefix = 253 - 17;
        // A DNS subdomain: labels of lowercase letters, digits and hyphens, each starting and ending with a letter or a digit.
        var name = new StringBuilder(Math.Min(key.Name.Length, MaxPrefix) + 17);
        foreach (string part in key.Name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var label = new StringBuilder(part.Length);
            foreach (char c in part)
            {
                label.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : c is >= 'A' and <= 'Z' ? (char)(c + 32) : '-');
            }
            string trimmed = label.ToString().Trim('-');
            int room = MaxPrefix - name.Length - (name.Length > 0 ? 1 : 0);
            if (room <= 0)
            {
                break;
            }
            if (trimmed.Length > room)
            {
                trimmed = trimmed[..room].TrimEnd('-');
            }
            if (trimmed.Length == 0)
            {
                continue;
            }
            if (name.Length > 0)
            {
                name.Append('.');
            }
            name.Append(trimmed);
        }
        if (name.Length == 0)
        {
            name.Append("event");
        }
        return name.Append('.').Append(Convert.ToHexStringLower(hash[..8])).ToString();
    }

    /// <summary>A string cut to a number of UTF-8 bytes, on a character's boundary.</summary>
    internal static string Truncate(string value, int bytes)
    {
        if (Encoding.UTF8.GetMaxByteCount(value.Length) <= bytes || Encoding.UTF8.GetByteCount(value) <= bytes)
        {
            return value;
        }
        int length = 0;
        int count = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (count + rune.Utf8SequenceLength > bytes)
            {
                break;
            }
            count += rune.Utf8SequenceLength;
            length += rune.Utf16SequenceLength;
        }
        return value[..length];
    }

    internal readonly record struct EventKey(string ApiVersion, string Kind, string? Namespace, string Name, string Uid,
        EventType Type, string Reason, string Action);

    private readonly record struct Work(Entry Entry, string Note, int Count, DateTimeOffset FirstSeen, DateTimeOffset LastObserved,
        string? WrittenNote);

    /// <summary>An Event: what is wanted written, and what was written. Under the gate.</summary>
    private sealed class Entry
    {
        public Entry(EventKey key, string name, string ns, string note, DateTimeOffset now)
        {
            Key = key;
            Name = name;
            Namespace = ns;
            Node = new LinkedListNode<Entry>(this);
            Note = note;
            Count = 1;
            FirstSeen = now;
            LastObserved = now;
        }

        public EventKey Key { get; }

        public string Name { get; }

        public string Namespace { get; }

        public LinkedListNode<Entry> Node { get; }

        public string Note { get; private set; }

        public int Count { get; private set; }

        public DateTimeOffset FirstSeen { get; private set; }

        public DateTimeOffset LastObserved { get; private set; }

        public string? WrittenNote { get; private set; }

        public int WrittenCount { get; private set; }

        public DateTimeOffset WrittenFirstSeen { get; private set; }

        // On the recorder's monotonic clock.
        public TimeSpan LastWritten { get; set; }

        public TimeSpan? DeferredUntil { get; set; }

        public bool Queued { get; set; }

        public bool InFlight { get; set; }

        public bool Dirty => WrittenNote != Note || WrittenCount != Count;

        public void Observe(string note, DateTimeOffset now)
        {
            LastObserved = now;
            if (note == Note)
            {
                Count++;
            }
            else if (note == WrittenNote)
            {
                // Back to the note written: its series goes on.
                Note = note;
                Count = WrittenCount + 1;
                FirstSeen = WrittenFirstSeen;
            }
            else
            {
                Note = note;
                Count = 1;
                FirstSeen = now;
            }
        }

        public void Written(string note, int count, DateTimeOffset firstSeen)
        {
            WrittenNote = note;
            WrittenCount = count;
            WrittenFirstSeen = firstSeen;
        }

        /// <summary>An Event found stored with <paramref name="stored"/> occurrences: those observed here add to them.</summary>
        public void Continue(string note, int stored)
        {
            if (Note == note)
            {
                Count += stored;
            }
        }

        public void Revert()
        {
            if (WrittenNote is { } written)
            {
                Note = written;
                Count = WrittenCount;
                FirstSeen = WrittenFirstSeen;
            }
        }
    }
}
