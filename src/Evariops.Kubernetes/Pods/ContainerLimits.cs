using System.Globalization;

namespace Evariops.Kubernetes.Pods;

/// <summary>A CPU quota: <see cref="Quota"/> microseconds of CPU every <see cref="Period"/> microseconds.</summary>
/// <param name="Quota">The CPU time allowed per period, in microseconds.</param>
/// <param name="Period">The period, in microseconds.</param>
public readonly record struct CpuQuota(long Quota, long Period)
{
    /// <summary>The cores the quota is worth, exactly: 1.5 for <c>150000 100000</c>.</summary>
    public double Cores => (double)Quota / Period;

    /// <summary>The quota in millicores, as Kubernetes writes a limit, rounded down.</summary>
    public long MilliCores => Quota * 1000 / Period;

    /// <summary>The threads worth running: the cores rounded up, one at least.</summary>
    public int Threads => (int)Math.Max(1, Math.Ceiling(Cores));
}

/// <summary>
/// What the container the process runs in may use, read from its cgroup, v2 then v1 (PLAN L8a, Q5): the strictest limit
/// of its own cgroup and of every cgroup above it, which the kernel holds it to as well, so that a limit set on the pod
/// over a container of none is seen (PP-2); its working set; and the <c>ephemeral-storage</c> limit, which no cgroup
/// holds, from the downward API (POD-4). Each value is <see langword="null"/> outside Linux, outside a container, or when
/// unbounded. Read it when needed: nothing is cached (PLAN §3.1, F7).
/// </summary>
/// <param name="MemoryLimit">The memory limit, in bytes.</param>
/// <param name="MemoryWorkingSet">The memory used less the clean file pages the kernel takes back by itself, in bytes.</param>
/// <param name="Cpu">The CPU quota.</param>
/// <param name="EphemeralStorageLimit">The <c>ephemeral-storage</c> limit, in bytes.</param>
public sealed record ContainerLimits(long? MemoryLimit, long? MemoryWorkingSet, CpuQuota? Cpu, long? EphemeralStorageLimit)
{
    private static readonly Layout Host = new("/sys/fs/cgroup", "/sys/fs/cgroup/memory", "/sys/fs/cgroup/cpu");

    /// <summary>Reads the container's limits now.</summary>
    /// <param name="ephemeralStorageVariable">
    /// The variable the downward API fills with <c>limits.ephemeral-storage</c> (resourceFieldRef, divisor 1);
    /// <see langword="null"/> to read none.
    /// </param>
    /// <returns>The limits.</returns>
    public static ContainerLimits Read(string? ephemeralStorageVariable = "EPHEMERAL_STORAGE_LIMIT")
    {
        string? ephemeral = ephemeralStorageVariable is null ? null : Environment.GetEnvironmentVariable(ephemeralStorageVariable);
        return OperatingSystem.IsLinux()
            ? Read(Host, ReadText("/proc/self/cgroup"), ephemeral)
            : new ContainerLimits(null, null, null, Bytes(ephemeral));
    }

    /// <summary>Where the hierarchies are mounted: cgroup v2's, and cgroup v1's memory and CPU controllers.</summary>
    internal sealed record Layout(string V2, string V1Memory, string V1Cpu);

    internal static ContainerLimits Read(Layout layout, string? cgroups, string? ephemeral)
    {
        string v2 = CgroupPath(cgroups, null);
        (long Value, string Directory)? memory = Strictest(layout.V2, v2, "memory.max", Bytes);
        long? workingSet = null;
        if (memory is { } v2Memory)
        {
            workingSet = WorkingSetOf(v2Memory.Directory, "memory.current", "memory.stat", ["file"], ["file_dirty", "file_writeback"]);
        }
        else if (Strictest(layout.V1Memory, CgroupPath(cgroups, "memory"), "memory.limit_in_bytes", Bytes) is { } v1Memory)
        {
            memory = v1Memory;
            workingSet = WorkingSetOf(v1Memory.Directory, "memory.usage_in_bytes", "memory.stat", ["total_active_file", "total_inactive_file"], ["total_dirty", "total_writeback"]);
        }

        CpuQuota? cpu = StrictestCpu(layout.V2, v2, directory => CpuMaxV2(ReadText(Path.Join(directory, "cpu.max"))))
            ?? StrictestCpu(layout.V1Cpu, CgroupPath(cgroups, "cpu"), directory => CpuV1(ReadText(Path.Join(directory, "cpu.cfs_quota_us")), ReadText(Path.Join(directory, "cpu.cfs_period_us"))));

        return new ContainerLimits(memory?.Value, workingSet, cpu, Bytes(ephemeral));
    }

    /// <summary>
    /// The process's cgroup in <paramref name="cgroups"/>, its <c>/proc/self/cgroup</c>: the unified hierarchy's
    /// (<c>0::/path</c>) when <paramref name="controller"/> is <see langword="null"/>, else the v1 hierarchy that holds the
    /// controller; the root when the file names none, as in a namespace of cgroups, whose root is the container's own.
    /// </summary>
    internal static string CgroupPath(string? cgroups, string? controller)
    {
        foreach (ReadOnlySpan<char> line in (cgroups ?? "").AsSpan().EnumerateLines())
        {
            int first = line.IndexOf(':');
            int second = first < 0 ? -1 : line[(first + 1)..].IndexOf(':');
            if (second < 0)
            {
                continue;
            }
            ReadOnlySpan<char> controllers = line.Slice(first + 1, second);
            ReadOnlySpan<char> path = line[(first + second + 2)..];
            if (controller is null)
            {
                if (line[..first].SequenceEqual("0") && controllers.IsEmpty)
                {
                    return path.ToString();
                }
                continue;
            }
            foreach (Range range in controllers.Split(','))
            {
                if (controllers[range].SequenceEqual(controller))
                {
                    return path.ToString();
                }
            }
        }
        return "/";
    }

    /// <summary>The least value of a file in the cgroup at <paramref name="path"/> and in each cgroup above it, and where it is.</summary>
    private static (long Value, string Directory)? Strictest(string root, string path, string file, Func<string?, long?> parse)
    {
        (long Value, string Directory)? found = null;
        foreach (string directory in Ancestry(root, path))
        {
            if (parse(ReadText(Path.Join(directory, file))) is long value && (found is null || value < found.Value.Value))
            {
                found = (value, directory);
            }
        }
        return found;
    }

    private static CpuQuota? StrictestCpu(string root, string path, Func<string, CpuQuota?> read)
    {
        CpuQuota? found = null;
        foreach (string directory in Ancestry(root, path))
        {
            if (read(directory) is { } quota && (found is null || quota.Cores < found.Value.Cores))
            {
                found = quota;
            }
        }
        return found;
    }

    /// <summary>The cgroup's directory, then each directory above it up to the mount.</summary>
    private static List<string> Ancestry(string root, string path)
    {
        var directories = new List<string>();
        string directory = Path.Join(root, path.TrimStart('/'));
        while (directory.Length >= root.Length)
        {
            directories.Add(directory);
            if (directory.Length == root.Length || Path.GetDirectoryName(directory) is not { } parent)
            {
                break;
            }
            directory = parent;
        }
        return directories;
    }

    /// <summary><c>cpu.max</c> of cgroup v2: <c>quota period</c>, or <c>max period</c> when unbounded.</summary>
    internal static CpuQuota? CpuMaxV2(string? text)
    {
        if (text is null)
        {
            return null;
        }
        ReadOnlySpan<char> line = text.AsSpan().Trim();
        int space = line.IndexOf(' ');
        return space > 0 && long.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out long quota)
            && long.TryParse(line[(space + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long period) && quota > 0 && period > 0
            ? new CpuQuota(quota, period)
            : null;
    }

    /// <summary><c>cpu.cfs_quota_us</c> and <c>cpu.cfs_period_us</c> of cgroup v1; a quota of -1 is unbounded.</summary>
    internal static CpuQuota? CpuV1(string? quotaText, string? periodText)
        => quotaText is not null && periodText is not null
            && long.TryParse(quotaText.AsSpan().Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long quota)
            && long.TryParse(periodText.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long period) && quota > 0 && period > 0
            ? new CpuQuota(quota, period)
            : null;

    /// <summary>A count of bytes as a cgroup file or the downward API gives it; <see langword="null"/> for <c>max</c>, an unbounded limit, or what does not parse.</summary>
    internal static long? Bytes(string? text)
        => text is not null && long.TryParse(text.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) && bytes > 0 && bytes < long.MaxValue / 2
            ? bytes
            : null;

    /// <summary>
    /// The usage of the cgroup at <paramref name="directory"/> less its clean file pages: the file pages its statistics
    /// count, less those that are dirty or being written back, which the kernel cannot take back without the disk. The
    /// kubelet takes off the inactive file pages alone; the kernel reclaims the active ones too.
    /// </summary>
    private static long? WorkingSetOf(string directory, string usageFile, string statFile, string[] file, string[] unclean)
        => Bytes(ReadText(Path.Join(directory, usageFile))) is long usage ? WorkingSetOf(usage, ReadText(Path.Join(directory, statFile)) ?? "", file, unclean) : null;

    internal static long WorkingSetOf(long usage, string stat, string[] file, string[] unclean)
    {
        long pages = 0;
        long waiting = 0;
        bool named = false;
        foreach (ReadOnlySpan<char> line in stat.AsSpan().EnumerateLines())
        {
            int space = line.IndexOf(' ');
            if (space <= 0 || !long.TryParse(line[(space + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            {
                continue;
            }
            ReadOnlySpan<char> name = line[..space];
            if (Names(file, name))
            {
                pages += bytes;
                named = true;
            }
            else if (Names(unclean, name))
            {
                waiting += bytes;
            }
        }
        return named ? Math.Max(0, usage - Math.Max(0, pages - waiting)) : usage;
    }

    private static bool Names(string[] names, ReadOnlySpan<char> name)
    {
        foreach (string candidate in names)
        {
            if (name.SequenceEqual(candidate))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
