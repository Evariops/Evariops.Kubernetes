using System.Text;
using Evariops.Kubernetes.Pods;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Pods;

public sealed class PodIdentityTests
{
    [Fact]
    public void The_identity_comes_from_the_downward_api()
    {
        var environment = new Dictionary<string, string>
        {
            ["POD_NAME"] = "web-0", ["POD_NAMESPACE"] = "shop", ["POD_IP"] = "10.0.0.7", ["NODE_NAME"] = "node-1", ["POD_UID"] = "u-1",
        };

        PodIdentity? identity = PodIdentity.Of(environment.GetValueOrDefault, "/nowhere", PodIdentityVariables.Default);

        Assert.Equal(new PodIdentity("web-0", "shop", "10.0.0.7", "node-1", "u-1"), identity);
    }

    [Fact]
    public void The_incarnation_is_the_name_and_the_uid_and_reads_back()
    {
        const string Uid = "0f8fad5b-d9cb-469f-a165-70867728950e";
        var pod = new PodIdentity("web-0", "shop", null, null, Uid);

        Assert.Equal("web-0_" + Uid, pod.Incarnation);
        Assert.Null((pod with { Uid = null }).Incarnation);
        Assert.Equal(("web-0", Uid), PodIdentity.OfHolder(pod.Incarnation!));
        // A pod's name, or a suffix that is no uid: the whole is the name.
        Assert.Equal(("web-0", (string?)null), PodIdentity.OfHolder("web-0"));
        Assert.Equal(("web-0_0123456789ab", (string?)null), PodIdentity.OfHolder("web-0_0123456789ab"));
    }

    [Fact]
    public void The_name_falls_back_to_the_hostname_and_the_namespace_to_the_service_account()
    {
        string sa = Directory.CreateTempSubdirectory("evariops-sa-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(sa, "namespace"), "shop\n");
            var environment = new Dictionary<string, string> { ["HOSTNAME"] = "web-1" };

            Assert.Equal(new PodIdentity("web-1", "shop", null, null, null), PodIdentity.Of(environment.GetValueOrDefault, sa, PodIdentityVariables.Default));
            Assert.Null(PodIdentity.Of(environment.GetValueOrDefault, "/nowhere", PodIdentityVariables.Default));
        }
        finally
        {
            Directory.Delete(sa, recursive: true);
        }
    }

    [Fact]
    public void The_variables_are_the_pod_specs()
    {
        var environment = new Dictionary<string, string> { ["MY_POD"] = "a", ["MY_NS"] = "b" };

        PodIdentity? identity = PodIdentity.Of(environment.GetValueOrDefault, "/nowhere", new PodIdentityVariables { Name = "MY_POD", Namespace = "MY_NS" });

        Assert.Equal(new PodIdentity("a", "b", null, null, null), identity);
    }

    [Theory]
    [InlineData("web-0", "web", 0)]
    [InlineData("my-db-12", "my-db", 12)]
    public void A_statefulset_pod_name_gives_its_set_and_ordinal(string pod, string set, int ordinal)
    {
        Assert.True(StatefulSetOrdinal.TryParse(pod, out StatefulSetOrdinal parsed));
        Assert.Equal(new StatefulSetOrdinal(set, ordinal), parsed);
        Assert.Equal(pod, parsed.PodName);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("web-")]
    [InlineData("-1")]
    [InlineData("web-01")]
    [InlineData("web-7f9c")]
    [InlineData(null)]
    public void Other_names_are_not_ordinals(string? pod) => Assert.False(StatefulSetOrdinal.TryParse(pod, out _));

    [Fact]
    public void A_headless_service_names_each_pod()
    {
        var ordinal = new StatefulSetOrdinal("garnet", 2);

        Assert.Equal("garnet-0.garnet-headless.cache.svc.cluster.local", ordinal.HeadlessName(0, "garnet-headless", "cache"));
        Assert.Equal("garnet-2.peers.cache.svc.example.org", ordinal.HeadlessName(2, "peers", "cache", "example.org"));
    }
}

public sealed class ContainerLimitsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("evariops-cgroup-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ContainerLimits.Layout Layout => new(Path.Join(_root, "v2"), Path.Join(_root, "v1", "memory"), Path.Join(_root, "v1", "cpu"));

    private void Write(string path, string text)
    {
        string file = Path.Join(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    [Fact]
    public void A_limit_set_on_the_pod_above_a_container_of_none_is_found()
    {
        // The pod's cgroup holds the limit; the container's says max.
        Write("v2/kubepods/pod1/memory.max", "536870912\n");
        Write("v2/kubepods/pod1/cpu.max", "150000 100000\n");
        Write("v2/kubepods/pod1/memory.current", "300000000\n");
        Write("v2/kubepods/pod1/memory.stat", "anon 100\nfile 100000000\nfile_dirty 20000000\nfile_writeback 0\n");
        Write("v2/kubepods/pod1/c1/memory.max", "max\n");
        Write("v2/kubepods/pod1/c1/cpu.max", "max 100000\n");

        ContainerLimits limits = ContainerLimits.Read(Layout, "0::/kubepods/pod1/c1\n", "2147483648");

        Assert.Equal(536870912, limits.MemoryLimit);
        Assert.Equal(300000000 - (100000000 - 20000000), limits.MemoryWorkingSet);
        Assert.Equal(new CpuQuota(150000, 100000), limits.Cpu);
        Assert.Equal(1.5, limits.Cpu!.Value.Cores);
        Assert.Equal(1500, limits.Cpu.Value.MilliCores);
        Assert.Equal(2, limits.Cpu.Value.Threads);
        Assert.Equal(2147483648, limits.EphemeralStorageLimit);
    }

    [Fact]
    public void The_strictest_of_the_hierarchy_wins()
    {
        Write("v2/kubepods/memory.max", "1073741824");
        Write("v2/kubepods/pod1/memory.max", "2147483648");
        Write("v2/kubepods/pod1/c1/memory.max", "4294967296");
        Write("v2/kubepods/cpu.max", "400000 100000");
        Write("v2/kubepods/pod1/c1/cpu.max", "50000 100000");

        ContainerLimits limits = ContainerLimits.Read(Layout, "0::/kubepods/pod1/c1", null);

        Assert.Equal(1073741824, limits.MemoryLimit);
        Assert.Equal(0.5, limits.Cpu!.Value.Cores);
        Assert.Equal(1, limits.Cpu.Value.Threads);
    }

    [Fact]
    public void Cgroup_v1_is_read_when_v2_has_nothing()
    {
        Write("v1/memory/kubepods/pod1/memory.limit_in_bytes", "268435456");
        Write("v1/memory/kubepods/pod1/memory.usage_in_bytes", "200000000");
        Write("v1/memory/kubepods/pod1/memory.stat", "total_active_file 10000000\ntotal_inactive_file 30000000\ntotal_dirty 0\n");
        Write("v1/memory/memory.limit_in_bytes", "9223372036854771712");
        Write("v1/cpu/kubepods/pod1/cpu.cfs_quota_us", "250000");
        Write("v1/cpu/kubepods/pod1/cpu.cfs_period_us", "100000");
        Write("v1/cpu/cpu.cfs_quota_us", "-1");
        Write("v1/cpu/cpu.cfs_period_us", "100000");
        const string cgroups = "12:memory:/kubepods/pod1\n11:cpu,cpuacct:/kubepods/pod1\n0::/\n";

        ContainerLimits limits = ContainerLimits.Read(Layout, cgroups, null);

        Assert.Equal(268435456, limits.MemoryLimit);
        Assert.Equal(160000000, limits.MemoryWorkingSet);
        Assert.Equal(new CpuQuota(250000, 100000), limits.Cpu);
    }

    [Fact]
    public void Nothing_bounded_reads_as_no_limit()
    {
        Write("v2/memory.max", "max");
        Write("v2/cpu.max", "max 100000");

        Assert.Equal(new ContainerLimits(null, null, null, null), ContainerLimits.Read(Layout, "0::/", "not-a-number"));
        Assert.Equal(new ContainerLimits(null, null, null, null), ContainerLimits.Read(Layout, null, null));
    }

    [Fact]
    public void The_process_reads_its_own_cgroup_without_failing()
    {
        ContainerLimits limits = ContainerLimits.Read();
        Assert.True(limits.MemoryLimit is null or > 0);
    }
}

public sealed class MountedSecretTests : IDisposable
{
    private readonly ManualTimeProvider _time = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (IDisposable owned in _owned)
        {
            owned.Dispose();
        }
    }

    private static Dictionary<string, byte[]> Entries(params (string Key, string Value)[] entries)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach ((string key, string value) in entries)
        {
            result[key] = Encoding.UTF8.GetBytes(value);
        }
        return result;
    }

    private FakeSecretVolume Volume(params (string Key, string Value)[] entries)
    {
        var volume = new FakeSecretVolume(Entries(entries), _time);
        _owned.Add(volume);
        return volume;
    }

    private T Own<T>(T disposable) where T : IDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    private MountedSecretOptions Polled => new() { TimeProvider = _time, Watch = false, PollInterval = TimeSpan.FromSeconds(10) };

    [Fact]
    public void A_kubelet_volume_reads_its_entries_and_not_the_kubelets_own()
    {
        FakeSecretVolume volume = Volume(("user", "admin"), ("password", "s3cret"), ("config/app.json", "{}"));

        MountedSecretContent content = MountedSecret.Read(volume.Directory);

        Assert.Equal(["config/app.json", "password", "user"], content.Entries.Keys.Order());
        Assert.Equal("s3cret", content.GetString("password"));
        Assert.Equal(volume.Version, content.Version);
        Assert.Throws<InvalidDataException>(() => content.Get("missing"));
    }

    [Fact]
    public void A_rotation_is_taken_whole_at_the_next_poll()
    {
        FakeSecretVolume volume = Volume(("user", "admin"), ("password", "one"));
        MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(volume.Directory, Polled));
        var seen = new List<string>();
        mounted.Changed += content => seen.Add(content.GetString("password"));

        volume.Write(Entries(("user", "admin"), ("password", "two")));
        Assert.Equal("one", mounted.Current.GetString("password"));
        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal("two", mounted.Current.GetString("password"));
        Assert.Equal(volume.Version, mounted.Version);
        Assert.Equal(1, mounted.Rotations);
        Assert.Equal(["two"], seen);
    }

    [Fact]
    public void A_content_the_reader_refuses_leaves_the_last_coherent_one()
    {
        FakeSecretVolume volume = Volume(("port", "8080"));
        MountedSecret<string> mounted = Own(MountedSecret<string>.Open(volume.Directory, content =>
            int.TryParse(content.GetString("port"), out _) ? content.GetString("port") : throw new InvalidDataException("not a port"), Polled));

        volume.Write(Entries(("port", "eighty")));
        Assert.False(mounted.Reload());
        Assert.Equal("8080", mounted.Current);
        Assert.False(mounted.Reload());

        volume.Write(Entries(("port", "9090")));
        Assert.True(mounted.Reload());
        Assert.Equal("9090", mounted.Current);
        Assert.Equal(1, mounted.Rotations);
    }

    // A private key was copied to the heap at each poll, 8,640 times a day.
    [Fact]
    public void A_volume_that_did_not_change_is_not_read_again()
    {
        FakeSecretVolume volume = Volume(("tls.key", new string('k', 1 << 20)));
        MountedSecret<string> mounted = Own(MountedSecret<string>.Open(volume.Directory, content =>
            content.Entries.ContainsKey("bad") ? throw new InvalidDataException("bad") : content.GetString("tls.key"), Polled));
        long Reload(bool expected)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(expected, mounted.Reload());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.InRange(Reload(expected: true), 0, 64 * 1024);

        volume.Write(Entries(("tls.key", new string('l', 1 << 20)), ("bad", "")));
        Reload(expected: false);
        Assert.InRange(Reload(expected: false), 0, 64 * 1024); // refused once, for good

        volume.Write(Entries(("tls.key", new string('m', 1 << 20))));
        Assert.True(mounted.Reload());
        Assert.StartsWith("mm", mounted.Current, StringComparison.Ordinal);
    }

    // On the thread of the poll, it would end the process.
    [Fact]
    public void A_reader_that_fails_leaves_the_last_coherent_content_and_is_tried_again()
    {
        FakeSecretVolume volume = Volume(("port", "8080"));
        bool broken = false;
        MountedSecret<string> mounted = Own(MountedSecret<string>.Open(volume.Directory,
            content => broken ? throw new InvalidOperationException("the parser's own failure") : content.GetString("port"), Polled));

        volume.Write(Entries(("port", "9090")));
        broken = true;
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("8080", mounted.Current);

        broken = false;
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal("9090", mounted.Current);
    }

    [Fact]
    public void A_refused_first_content_fails_the_open()
    {
        FakeSecretVolume volume = Volume(("port", "eighty"));
        Assert.Throws<InvalidDataException>(() => MountedSecret<string>.Open(volume.Directory, _ => throw new InvalidDataException("not a port"), Polled));
        Assert.Throws<DirectoryNotFoundException>(() => MountedSecret.Open(Path.Join(volume.Directory, "missing"), Polled));
    }

    [Fact]
    public void Removed_keys_go_and_their_links_with_them()
    {
        FakeSecretVolume volume = Volume(("a", "1"), ("b", "2"));
        MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(volume.Directory, Polled));

        volume.Write(Entries(("a", "1")));
        Assert.True(mounted.Reload());

        Assert.Equal(["a"], mounted.Current.Entries.Keys);
        Assert.False(File.Exists(Path.Join(volume.Directory, "b")));
    }

    [Fact]
    public void A_folder_the_kubelet_did_not_write_is_read_and_versioned_by_its_content()
    {
        string folder = Directory.CreateTempSubdirectory("evariops-plain-").FullName;
        try
        {
            File.WriteAllText(Path.Join(folder, "tls.crt"), "one");
            MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(folder, Polled));
            string first = mounted.Version;
            Assert.StartsWith("sha256:", first, StringComparison.Ordinal);

            Assert.True(mounted.Reload());
            Assert.Equal(0, mounted.Rotations);
            File.WriteAllText(Path.Join(folder, "tls.crt"), "two");
            Assert.True(mounted.Reload());
            Assert.Equal(1, mounted.Rotations);
            Assert.NotEqual(first, mounted.Version);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task The_watcher_sees_a_rotation_before_the_poll()
    {
        FakeSecretVolume volume = Volume(("password", "one"));
        MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(volume.Directory,
            new MountedSecretOptions { TimeProvider = _time, PollInterval = TimeSpan.FromHours(1) }));

        volume.Write(Entries(("password", "two")));

        await Wait.Until(() => mounted.Current.GetString("password") == "two");
    }

    [Fact]
    public void Every_subscriber_is_told_the_values_in_the_order_they_were_taken_even_when_one_reloads()
    {
        FakeSecretVolume volume = Volume(("password", "one"));
        MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(volume.Directory, Polled));
        var first = new List<string>();
        var second = new List<string>();
        mounted.Changed += content =>
        {
            first.Add(content.GetString("password"));
            if (content.GetString("password") == "two")
            {
                // Another rotation, read while the subscribers are being told of this one.
                volume.Write(Entries(("password", "three")));
                Assert.True(mounted.Reload());
            }
        };
        mounted.Changed += content => second.Add(content.GetString("password"));

        volume.Write(Entries(("password", "two")));
        Assert.True(mounted.Reload());

        Assert.Equal(["two", "three"], first);
        Assert.Equal(["two", "three"], second);
    }

    [Fact]
    public void A_subscriber_that_throws_does_not_stop_the_others()
    {
        FakeSecretVolume volume = Volume(("password", "one"));
        MountedSecret<MountedSecretContent> mounted = Own(MountedSecret.Open(volume.Directory, Polled));
        int called = 0;
        mounted.Changed += _ => throw new InvalidOperationException("boom");
        mounted.Changed += _ => called++;

        volume.Write(Entries(("password", "two")));

        Assert.True(mounted.Reload());
        Assert.Equal(1, called);
    }
}
