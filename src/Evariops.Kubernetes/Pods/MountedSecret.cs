using System.Security.Cryptography;
using Evariops.Kubernetes.Diagnostics;

namespace Evariops.Kubernetes.Pods;

/// <summary>How a mounted Secret or ConfigMap is watched.</summary>
public sealed record MountedSecretOptions
{
    /// <summary>The defaults: polled every 10 s, watched too.</summary>
    public static MountedSecretOptions Default { get; } = new();

    /// <summary>
    /// How often the folder is read again. The kubelet changes a mounted volume by swapping a link, which a watcher does
    /// not always report: the poll is the guarantee, the watcher the shortcut. Default: 10 s.
    /// </summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Whether a <see cref="FileSystemWatcher"/> reads the folder again as soon as it changes. Default: true.</summary>
    public bool Watch { get; init; } = true;

    /// <summary>The clock of the poll.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Where a change taken or refused is told.</summary>
    public IKubernetesLog Log { get; init; } = NullKubernetesLog.Instance;
}

/// <summary>
/// The entries of a mounted Secret or ConfigMap at one version, read whole from one of the kubelet's timestamped
/// folders, so that they belong together.
/// </summary>
public sealed class MountedSecretContent
{
    private readonly Dictionary<string, byte[]> _entries;

    internal MountedSecretContent(string version, Dictionary<string, byte[]> entries)
    {
        Version = version;
        _entries = entries;
    }

    /// <summary>
    /// The version: the kubelet's timestamped folder (<c>..2026_12_19_10_00_00.123456789</c>) that <c>..data</c> names, or a
    /// hash of the entries for a folder the kubelet did not write.
    /// </summary>
    public string Version { get; }

    /// <summary>The entries, by key; a key of an item with a path holds <c>/</c>.</summary>
    public IReadOnlyDictionary<string, byte[]> Entries => _entries;

    /// <summary>An entry.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Its bytes.</returns>
    /// <exception cref="InvalidDataException">The entry is missing: the content is refused.</exception>
    public byte[] Get(string key)
        => _entries.TryGetValue(key, out byte[]? value) ? value : throw new InvalidDataException($"The mounted volume has no entry '{key}'.");

    /// <summary>An entry, as UTF-8 text.</summary>
    /// <param name="key">The key.</param>
    /// <returns>Its text.</returns>
    /// <exception cref="InvalidDataException">The entry is missing: the content is refused.</exception>
    public string GetString(string key) => System.Text.Encoding.UTF8.GetString(Get(key));

    /// <summary>An entry, if present.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">Its bytes.</param>
    /// <returns>Whether it is present.</returns>
    public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? value) => _entries.TryGetValue(key, out value);
}

/// <summary>Reading a mounted Secret or ConfigMap (PLAN L8a, POD-1).</summary>
public static class MountedSecret
{
    /// <summary>Opens a mounted volume, its entries as they are.</summary>
    /// <param name="directory">The mount's folder.</param>
    /// <param name="options">How it is watched.</param>
    /// <returns>The volume, read now.</returns>
    public static MountedSecret<MountedSecretContent> Open(string directory, MountedSecretOptions? options = null)
        => MountedSecret<MountedSecretContent>.Open(directory, static content => content, options);

    /// <summary>
    /// Reads a mounted volume once: the entries of the folder <c>..data</c> names, skipping the kubelet's own (<c>..data</c>,
    /// <c>..2026_…</c>), or the files of a folder the kubelet did not write.
    /// </summary>
    /// <param name="directory">The mount's folder.</param>
    /// <returns>The content.</returns>
    /// <exception cref="IOException">The folder does not read, or kept changing under three reads.</exception>
    public static MountedSecretContent Read(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        for (int attempt = 0; ; attempt++)
        {
            string? version = DataTarget(directory);
            try
            {
                if (version is null)
                {
                    return ReadPlain(directory);
                }
                var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                string root = Path.Join(directory, version);
                ReadTree(root, root, entries);
                // The kubelet swapped the link while the folder was read: read the new one.
                if (DataTarget(directory) == version)
                {
                    return new MountedSecretContent(VersionOf(version), entries);
                }
            }
            catch (Exception exception) when (attempt < 2 && exception is IOException or UnauthorizedAccessException)
            {
                // The previous folder was removed under the read.
            }
            if (attempt >= 2)
            {
                throw new IOException($"The mounted volume {directory} kept changing under three reads.");
            }
        }
    }

    /// <summary>The folder <c>..data</c> names; <see langword="null"/> when there is no such link.</summary>
    private static string? DataTarget(string directory)
    {
        var data = new FileInfo(Path.Join(directory, "..data"));
        return data.LinkTarget is { Length: > 0 } target ? target : null;
    }

    private static string VersionOf(string target) => Path.GetFileName(target.TrimEnd('/'));

    /// <summary>The version of the folder <c>..data</c> names, none of its files read; <see langword="null"/> when there is no such link.</summary>
    internal static string? NamedVersion(string directory) => DataTarget(directory) is { } target ? VersionOf(target) : null;

    private static void ReadTree(string root, string directory, Dictionary<string, byte[]> entries)
    {
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            string key = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            entries[key] = File.ReadAllBytes(file);
        }
        foreach (string child in Directory.EnumerateDirectories(directory))
        {
            ReadTree(root, child, entries);
        }
    }

    private static MountedSecretContent ReadPlain(string directory)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith("..", StringComparison.Ordinal))
            {
                entries[name] = File.ReadAllBytes(file);
            }
        }
        // No timestamped folder: the version is the content's own.
        var keys = new List<string>(entries.Keys);
        keys.Sort(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string key in keys)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(key));
            hash.AppendData([0]);
            hash.AppendData(BitConverter.GetBytes(entries[key].Length));
            hash.AppendData(entries[key]);
        }
        return new MountedSecretContent("sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset()), entries);
    }
}

/// <summary>
/// A mounted Secret or ConfigMap, read into a <typeparamref name="T"/> and kept up to date (PLAN L8a): the kubelet swaps
/// the volume's content at once by repointing its <c>..data</c> link, which the poll (and, sooner, the watcher) sees; the
/// new content is read whole from its timestamped folder and given to the reader, and only a content the reader takes
/// replaces the current one. A content that does not read, or that the reader refuses, leaves the last coherent one in
/// place and is told once; one the reader fails on for another reason is read again at each poll, and so is a certificate
/// not valid yet, which is taken when its time comes.
/// </summary>
/// <remarks>
/// The previous value is not disposed when a new one replaces it: a TLS handshake under way may still use it.
/// </remarks>
/// <typeparam name="T">What the content is read into.</typeparam>
public sealed class MountedSecret<T> : IDisposable
    where T : class
{
    private readonly Func<MountedSecretContent, T> _read;
    private readonly KubernetesLog _log;
    private readonly Lock _gate = new();
    private readonly ITimer _poll;
    private readonly FileSystemWatcher? _watcher;
    private T _current;
    private string _version;
    private string? _refused;
    private string? _early; // the version not valid yet, said once
    private int _disposed;
    // The subscribers are told by one thread at a time, of the value in place: two reloads at once (the watcher's and the
    // poll's) told them in the order they left the gate, which is not the order they took their contents.
    private readonly Lock _tell = new();
    private bool _untold;
    private bool _telling;
    private T? _told;

    private MountedSecret(string directory, Func<MountedSecretContent, T> read, MountedSecretOptions options, MountedSecretContent first, T current)
    {
        Directory = directory;
        _read = read;
        _log = new KubernetesLog(options.Log, "Evariops.Kubernetes.Pods");
        _current = current;
        _version = first.Version;
        _poll = options.TimeProvider.CreateTimer(static state => ((MountedSecret<T>)state!).Reload(), this, options.PollInterval, options.PollInterval);
        if (options.Watch)
        {
            try
            {
                _watcher = new FileSystemWatcher(directory)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                };
                _watcher.Changed += OnChange;
                _watcher.Created += OnChange;
                _watcher.Renamed += OnChange;
                _watcher.Deleted += OnChange;
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
            {
                // The poll stays.
                _watcher = null;
            }
        }
    }

    /// <summary>The mount's folder.</summary>
    public string Directory { get; }

    /// <summary>The last coherent value.</summary>
    public T Current => Volatile.Read(ref _current);

    /// <summary>The version of the last coherent value (<see cref="MountedSecretContent.Version"/>).</summary>
    public string Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>How many times a new content was taken since the volume was opened.</summary>
    public int Rotations { get; private set; }

    /// <summary>
    /// Raised after a new content was taken, with its value; a subscriber that throws is logged. The subscribers are told
    /// one value at a time, in the order the contents were taken; a value replaced before it was told is not.
    /// </summary>
    public event Action<T>? Changed;

    /// <summary>Opens a mounted volume and reads it now.</summary>
    /// <param name="directory">The mount's folder.</param>
    /// <param name="read">Reads a content into a value; throws <see cref="InvalidDataException"/> (or a cryptographic, format or argument exception) to refuse it.</param>
    /// <param name="options">How it is watched.</param>
    /// <returns>The volume.</returns>
    /// <exception cref="IOException">The folder does not read.</exception>
    /// <exception cref="InvalidDataException">The reader refused the content.</exception>
    public static MountedSecret<T> Open(string directory, Func<MountedSecretContent, T> read, MountedSecretOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(read);
        options ??= MountedSecretOptions.Default;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.PollInterval, TimeSpan.Zero, nameof(options));
        MountedSecretContent first = MountedSecret.Read(directory);
        return new MountedSecret<T>(directory, read, options, first, read(first));
    }

    /// <summary>Reads the folder again, and takes its content if it is new and the reader accepts it.</summary>
    /// <returns><see langword="true"/> when the current value is the folder's; <see langword="false"/> when the folder did not read or its content was refused.</returns>
    public bool Reload()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }
        T taken;
        lock (_gate)
        {
            MountedSecretContent content;
            try
            {
                // The kubelet writes a folder once, under its own name: the same name is the same content, not read again.
                if (MountedSecret.NamedVersion(Directory) is { } named && (named == _version || named == _refused))
                {
                    return named == _version;
                }
                content = MountedSecret.Read(Directory);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log.Warning($"The mounted volume {Directory} does not read; the content in place is kept.", exception);
                return false;
            }
            if (content.Version == _version)
            {
                return true;
            }
            if (content.Version == _refused)
            {
                return false;
            }
            try
            {
                taken = _read(content);
            }
            catch (InvalidDataException exception) when (exception.InnerException is NotYetValidException)
            {
                // Neither taken nor refused: the same content is right later.
                if (_early != content.Version)
                {
                    _early = content.Version;
                    _log.Warning($"The mounted volume {Directory} changed to {content.Version}, which is not valid yet: {exception.Message} The content in place ({_version}) is kept until then.");
                }
                return false;
            }
            catch (Exception exception) when (exception is InvalidDataException or CryptographicException or FormatException or ArgumentException or KeyNotFoundException)
            {
                _refused = content.Version;
                _log.Warning($"The mounted volume {Directory} changed to {content.Version}, which is refused: {exception.Message}. The content in place ({_version}) is kept.");
                return false;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // No refusal: the reader's own failure. On the thread of the timer or of the watcher, it would end the process.
                _log.Error($"The mounted volume {Directory} changed to {content.Version}, and its reader failed. The content in place ({_version}) is kept; it is read again at the next poll.", exception);
                return false;
            }
            Volatile.Write(ref _current, taken);
            _version = content.Version;
            _refused = null;
            _early = null;
            Rotations++;
            _log.Information($"The mounted volume {Directory} changed to {content.Version}; taken.");
        }
        Tell();
        return true;
    }

    // Tells the value in place to the subscribers, unless another thread is telling them, which then tells it too: a
    // subscriber that reloads is told the next value once every subscriber has had this one.
    private void Tell()
    {
        lock (_tell)
        {
            _untold = true;
            if (_telling)
            {
                return;
            }
            _telling = true;
        }
        try
        {
            while (true)
            {
                lock (_tell)
                {
                    if (!_untold)
                    {
                        _telling = false;
                        return;
                    }
                    _untold = false;
                }
                T value = Volatile.Read(ref _current);
                if (ReferenceEquals(value, _told) || Changed is not { } changed)
                {
                    continue;
                }
                _told = value;
                foreach (Delegate subscriber in changed.GetInvocationList())
                {
                    try
                    {
                        ((Action<T>)subscriber)(value);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        _log.Error($"A subscriber of the mounted volume {Directory} failed.", exception);
                    }
                }
            }
        }
        catch
        {
            lock (_tell)
            {
                _telling = false;
            }
            throw;
        }
    }

    /// <summary>Stops watching; the current value stays readable.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _poll.Dispose();
        _watcher?.Dispose();
    }

    private void OnChange(object sender, FileSystemEventArgs e) => Reload();
}

/// <summary>The cause of a refusal that time alone lifts: one of the certificates is not valid yet.</summary>
internal sealed class NotYetValidException(DateTime from) : Exception($"Valid from {from:u}.");
