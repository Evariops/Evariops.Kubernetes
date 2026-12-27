using Evariops.Kubernetes.Client.Tests.Connection;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Watch;

public sealed class DesiredStateCacheTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _directory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DesiredStateCache<V1ConfigMap> Cache(int schema = 1, TimeSpan? maxAge = null)
        => new(Path.Combine(_directory.Path, "state", "desired.json"), schema, maxAge ?? TimeSpan.FromHours(1), _clock);

    private static V1ConfigMap State(string value) => new() { Metadata = new V1ObjectMeta { Name = "volumes" }, Data = new() { ["k"] = value } };

    [Fact]
    public async Task A_saved_state_loads_back_with_its_time()
    {
        DesiredStateCache<V1ConfigMap> cache = Cache();
        DateTimeOffset saved = _clock.GetUtcNow();
        await cache.SaveAsync(State("v1"), Ct);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(cache.TryLoad(out V1ConfigMap? state, out DateTimeOffset at));
        Assert.Equal("v1", state.Data!["k"]);
        Assert.Equal(saved, at);
        await cache.SaveAsync(State("v2"), Ct);
        Assert.True(cache.TryLoad(out state, out _));
        Assert.Equal("v2", state.Data!["k"]);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cache.Path)!, "*.tmp"));
    }

    [Fact]
    public async Task A_state_too_old_or_of_another_schema_is_not_used()
    {
        await Cache(schema: 1).SaveAsync(State("v1"), Ct);
        Assert.False(Cache(schema: 2).TryLoad(out _, out _));
        _clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        Assert.False(Cache(schema: 1).TryLoad(out _, out _));
        Assert.True(Cache(schema: 1, maxAge: TimeSpan.FromDays(1)).TryLoad(out _, out _));
    }

    [Fact]
    public async Task No_file_an_unreadable_one_or_a_cleared_one_loads_nothing()
    {
        DesiredStateCache<V1ConfigMap> cache = Cache();
        Assert.False(cache.TryLoad(out _, out _));
        Directory.CreateDirectory(Path.GetDirectoryName(cache.Path)!);
        await File.WriteAllTextAsync(cache.Path, "{\"schema\":1,\"savedAt\":", Ct);
        Assert.False(cache.TryLoad(out _, out _));
        await cache.SaveAsync(State("v1"), Ct);
        cache.Clear();
        Assert.False(cache.TryLoad(out _, out _));
        cache.Clear();
        // A file that cannot be read at all: a directory where it should be.
        Directory.CreateDirectory(cache.Path);
        Assert.False(cache.TryLoad(out _, out _));
    }

    [Fact]
    public async Task A_write_that_did_not_finish_leaves_the_previous_state()
    {
        DesiredStateCache<V1ConfigMap> cache = Cache();
        await cache.SaveAsync(State("v1"), Ct);
        // What a crash during a save leaves: a temporary file beside the state, never the state half written.
        await File.WriteAllTextAsync(cache.Path + ".deadbeef.tmp", "{\"schema\":1,", Ct);
        Assert.True(cache.TryLoad(out V1ConfigMap? state, out _));
        Assert.Equal("v1", state.Data!["k"]);
    }

    [Theory]
    [InlineData("""{"schema":1,"savedAt":"2026-01-01T00:00:00Z","later":{"a":[1]},"state":{"data":{"k":"v"}}}""", true)]
    [InlineData("""{"schema":1,"savedAt":"2026-01-01T00:00:00Z"}""", false)]
    [InlineData("""{"schema":1,"savedAt":"yesterday","state":{}}""", false)]
    [InlineData("""{"schema":1,"savedAt":"2026-01-01T00:00:00Z","state":7}""", false)]
    [InlineData("[]", false)]
    public void A_file_another_version_wrote_is_read_for_what_it_holds_or_not_at_all(string json, bool loads)
    {
        DesiredStateCache<V1ConfigMap> cache = Cache(maxAge: TimeSpan.FromDays(36500));
        Directory.CreateDirectory(Path.GetDirectoryName(cache.Path)!);
        File.WriteAllText(cache.Path, json);
        Assert.Equal(loads, cache.TryLoad(out V1ConfigMap? state, out _));
        Assert.Equal(loads ? "v" : null, state?.Data?["k"]);
    }

    [Fact]
    public async Task A_save_that_fails_says_so_and_leaves_no_file_behind()
    {
        DesiredStateCache<V1ConfigMap> cache = Cache();
        cache.Clear(); // no folder yet: nothing to delete
        Directory.CreateDirectory(cache.Path); // a folder in place of the file
        Exception? failure = await Record.ExceptionAsync(() => cache.SaveAsync(State("v1"), Ct));
        Assert.True(failure is IOException or UnauthorizedAccessException, $"{failure}"); // the second on Windows
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(cache.Path)!));
    }
}
