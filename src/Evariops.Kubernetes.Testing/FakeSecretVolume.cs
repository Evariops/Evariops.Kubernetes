using System.Globalization;
using System.Runtime.InteropServices;

namespace Evariops.Kubernetes.Testing;

/// <summary>
/// A Secret or ConfigMap volume in a temporary folder, written as the kubelet's atomic writer writes it (PLAN L8a): each
/// version in a timestamped folder (<c>..2026_12_19_10_00_00.000000001</c>), <c>..data</c> a link to it swapped by a
/// rename (<c>..data_tmp</c> then <c>..data</c>), each key a link through <c>..data</c>, and the previous folder removed.
/// Needs symbolic links: Linux or macOS.
/// </summary>
public sealed partial class FakeSecretVolume : IDisposable
{
    private readonly TimeProvider _time;
    private string? _current;
    private int _writes;

    /// <summary>Creates the folder and writes its first version.</summary>
    /// <param name="entries">The entries, by key; a key with <c>/</c> is an item with a path.</param>
    /// <param name="time">The clock the folders are named after; the system's by default.</param>
    public FakeSecretVolume(IReadOnlyDictionary<string, byte[]> entries, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Directory = System.IO.Directory.CreateTempSubdirectory("evariops-volume-").FullName;
        Write(entries);
    }

    /// <summary>The mount's folder.</summary>
    public string Directory { get; }

    /// <summary>The timestamped folder <c>..data</c> names now.</summary>
    public string Version => _current!;

    /// <summary>Writes a new version, at once for a reader: the kubelet's sequence.</summary>
    /// <param name="entries">The entries of the new version.</param>
    public void Write(IReadOnlyDictionary<string, byte[]> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _writes++;
        string version = ".." + _time.GetUtcNow().UtcDateTime.ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture)
            + "." + _writes.ToString("D9", CultureInfo.InvariantCulture);
        string folder = Path.Join(Directory, version);
        System.IO.Directory.CreateDirectory(folder);
        foreach (KeyValuePair<string, byte[]> entry in entries)
        {
            string path = Path.Join(folder, entry.Key);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, entry.Value);
        }

        // ..data_tmp, then renamed over ..data: rename(2) replaces the link at once.
        string temporary = Path.Join(Directory, "..data_tmp");
        File.CreateSymbolicLink(temporary, version);
        // File.Move refuses a link to a folder: rename(2) itself, which replaces ..data whatever it points to.
        if (Rename(temporary, Path.Join(Directory, "..data")) != 0)
        {
            throw new IOException($"rename of {temporary} failed: errno {Marshal.GetLastPInvokeError()}");
        }

        // The keys' links, through ..data; those of keys gone are removed.
        var tops = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in entries.Keys)
        {
            string top = key.Split('/')[0];
            if (tops.Add(top) && !Path.Exists(Path.Join(Directory, top)))
            {
                File.CreateSymbolicLink(Path.Join(Directory, top), Path.Join("..data", top));
            }
        }
        foreach (string entry in System.IO.Directory.EnumerateFileSystemEntries(Directory))
        {
            string name = Path.GetFileName(entry);
            if (!name.StartsWith("..", StringComparison.Ordinal) && !tops.Contains(name))
            {
                File.Delete(entry);
            }
        }

        if (_current is not null)
        {
            System.IO.Directory.Delete(Path.Join(Directory, _current), recursive: true);
        }
        _current = version;
    }

    [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Rename(string oldPath, string newPath);

    /// <summary>Removes the folder.</summary>
    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
