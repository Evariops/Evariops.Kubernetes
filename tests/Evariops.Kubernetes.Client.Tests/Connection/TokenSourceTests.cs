using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Connection;

public sealed class FileTokenSourceTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ManualTimeProvider _clock = new();

    public void Dispose() => _directory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rotated_token_is_read_once_the_interval_has_passed()
    {
        string path = _directory.Write("token", "first\n");
        var source = new FileTokenSource(path, _clock, TimeSpan.FromMinutes(1));
        Assert.Equal("first", (await source.GetTokenAsync(Ct)).Value);

        File.WriteAllText(path, "second");
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("first", (await source.GetTokenAsync(Ct)).Value);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("second", (await source.GetTokenAsync(Ct)).Value);
    }

    [Fact]
    public async Task Invalidate_rereads_at_once()
    {
        string path = _directory.Write("token", "first");
        var source = new FileTokenSource(path, _clock);
        AccessToken first = await source.GetTokenAsync(Ct);
        File.WriteAllText(path, "second");
        source.Invalidate(first);
        AccessToken second = await source.GetTokenAsync(Ct);
        Assert.Equal("second", second.Value);

        // A late refusal of the token already replaced says nothing of the new one.
        File.WriteAllText(path, "third");
        source.Invalidate(first);
        Assert.Equal("second", (await source.GetTokenAsync(Ct)).Value);
    }

    [Fact]
    public async Task A_file_gone_or_empty_mid_rotation_keeps_the_previous_token()
    {
        string path = _directory.Write("token", "first");
        var source = new FileTokenSource(path, _clock);
        AccessToken first = await source.GetTokenAsync(Ct);
        File.WriteAllText(path, "");
        source.Invalidate(first);
        Assert.Equal("first", (await source.GetTokenAsync(Ct)).Value);
        File.Delete(path);
        source.Invalidate(first);
        Assert.Equal("first", (await source.GetTokenAsync(Ct)).Value);
    }

    [Fact]
    public async Task Without_a_first_token_it_throws()
    {
        string empty = _directory.Write("empty", " \n");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await new FileTokenSource(empty, _clock).GetTokenAsync(Ct));
        await Assert.ThrowsAsync<FileNotFoundException>(async () => await new FileTokenSource(Path.Combine(_directory.Path, "none"), _clock).GetTokenAsync(Ct));
    }
}

public sealed class ExecCredentialSourceTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly ManualTimeProvider _clock = new(DateTimeOffset.UtcNow);

    public void Dispose() => _directory.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A plugin that counts its runs and answers token-<run>, valid for the given number of seconds.
    private ExecPlugin Counter(string? expiresIn = null, bool provideClusterInfo = false)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string count = Path.Combine(_directory.Path, "count");
        string expiration = expiresIn is null ? "" : $",\\\"expirationTimestamp\\\":\\\"$(date -u -d @$(( $(date +%s) + {expiresIn} )) +%Y-%m-%dT%H:%M:%SZ)\\\"";
        string script = _directory.Script("plugin", $$"""
            n=$(( $(cat '{{count}}' 2>/dev/null || echo 0) + 1 ))
            echo "$n" > '{{count}}'
            printf '%s' "$KUBERNETES_EXEC_INFO" > '{{Path.Combine(_directory.Path, "info")}}'
            echo "{\"apiVersion\":\"client.authentication.k8s.io/v1\",\"kind\":\"ExecCredential\",\"status\":{\"token\":\"token-$n-$1-$REGION\"{{expiration}}{{End}}"
            """);
        return new ExecPlugin(script, ["arg"], new Dictionary<string, string> { ["REGION"] = "eu" }, ProvideClusterInfo: provideClusterInfo);
    }

    private const string End = "}}";

    private string Info => File.ReadAllText(Path.Combine(_directory.Path, "info"));

    [Fact]
    public async Task A_token_without_expiry_is_kept_until_invalidated()
    {
        var source = new ExecCredentialSource(Counter(), time: _clock);
        Assert.Equal("token-1-arg-eu", (await source.GetTokenAsync(Ct)).Value);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal("token-1-arg-eu", (await source.GetTokenAsync(Ct)).Value);
        AccessToken first = await source.GetTokenAsync(Ct);
        source.Invalidate(first);
        Assert.Equal("token-2-arg-eu", (await source.GetTokenAsync(Ct)).Value);
        source.Invalidate(first); // refused as well, later: the second token is not in question
        Assert.Equal("token-2-arg-eu", (await source.GetTokenAsync(Ct)).Value);
        Assert.Equal("""{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","spec":{"interactive":false}}""", Info);
    }

    [Fact]
    public async Task A_token_is_renewed_before_it_expires()
    {
        var source = new ExecCredentialSource(Counter(expiresIn: "3600"), time: _clock);
        AccessToken first = await source.GetTokenAsync(Ct);
        Assert.Equal("token-1-arg-eu", first.Value);
        Assert.NotNull(first.ExpiresAt);
        // An hour of lifetime: renewed six minutes before the end (a tenth), not at the end.
        _clock.Advance(TimeSpan.FromMinutes(53));
        Assert.Equal("token-1-arg-eu", (await source.GetTokenAsync(Ct)).Value);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("token-2-arg-eu", (await source.GetTokenAsync(Ct)).Value);
    }

    [Fact]
    public async Task Concurrent_callers_share_one_run()
    {
        var source = new ExecCredentialSource(Counter(), time: _clock);
        var calls = new Task<AccessToken>[8];
        for (int i = 0; i < calls.Length; i++)
        {
            calls[i] = source.GetTokenAsync(Ct).AsTask();
        }
        foreach (AccessToken token in await Task.WhenAll(calls))
        {
            Assert.Equal("token-1-arg-eu", token.Value);
        }
        Assert.Equal("1", File.ReadAllText(Path.Combine(_directory.Path, "count")).Trim());
    }

    [Fact]
    public async Task The_cluster_is_given_when_the_plugin_asks_for_it()
    {
        var cluster = new KubernetesApiOptions { Server = new Uri("https://k8s.example:6443"), TlsServerName = "kubernetes" };
        var source = new ExecCredentialSource(Counter(provideClusterInfo: true), cluster, _clock);
        await source.GetTokenAsync(Ct);
        Assert.Equal("""{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","spec":{"interactive":false,"cluster":{"server":"https://k8s.example:6443/","tls-server-name":"kubernetes"}}}""", Info);
    }

    [Fact]
    public async Task A_failing_plugin_reports_its_stderr()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string script = _directory.Script("fail", "echo 'please run az login' >&2\nexit 3\n");
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()), time: _clock);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Contains("exited with 3: please run az login", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_plugin_is_held_off_a_second_then_twice_longer_at_each_failure()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string count = Path.Combine(_directory.Path, "count");
        string script = _directory.Script("fail", $"echo $(( $(cat '{count}' 2>/dev/null || echo 0) + 1 )) > '{count}'\nexit 1\n");
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()), time: _clock);
        int Runs() => int.Parse(File.ReadAllText(count), System.Globalization.CultureInfo.InvariantCulture);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Equal(1, Runs());

        _clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Equal(2, Runs());
        _clock.Advance(TimeSpan.FromSeconds(1.9));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Equal(2, Runs());
        _clock.Advance(TimeSpan.FromSeconds(0.1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Equal(3, Runs());
    }

    [Theory]
    [InlineData("not json", "did not write an ExecCredential")]
    [InlineData("""{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","status":{}}""", "returned no token")]
    public async Task A_plugin_answer_without_token_is_refused(string answer, string expected)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string script = _directory.Script("plugin", $"cat <<'EOF'\n{answer}\nEOF\n");
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()), time: _clock);
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.GetTokenAsync(Ct));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not json", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_caller_that_gives_up_leaves_the_run_to_the_others()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string go = Path.Combine(_directory.Path, "go");
        string script = _directory.Script("slow", $$"""
            while [ ! -e '{{go}}' ]; do sleep 0.02; done
            echo '{"apiVersion":"client.authentication.k8s.io/v1","kind":"ExecCredential","status":{"token":"at-last"{{End}}'
            """);
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()), time: _clock);
        using var impatient = new CancellationTokenSource();
        Task<AccessToken> first = source.GetTokenAsync(impatient.Token).AsTask();
        Task<AccessToken> second = source.GetTokenAsync(Ct).AsTask();
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        File.WriteAllText(go, "");
        Assert.Equal("at-last", (await second).Value);
    }

    [Fact]
    public async Task A_plugin_that_never_ends_is_stopped_at_its_own_deadline()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string script = _directory.Script("stuck", "sleep 600\n");
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()) { Timeout = TimeSpan.FromMilliseconds(200) });
        TimeoutException exception = await Assert.ThrowsAsync<TimeoutException>(async () => await source.GetTokenAsync(Ct));
        Assert.Contains("did not end within", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_certificate_answer_is_not_supported()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The test plugins are shell scripts.");
        string script = _directory.Script("plugin", "cat <<'EOF'\n{\"apiVersion\":\"client.authentication.k8s.io/v1\",\"kind\":\"ExecCredential\",\"status\":{\"clientCertificateData\":\"x\",\"clientKeyData\":\"y\"}}\nEOF\n");
        var source = new ExecCredentialSource(new ExecPlugin(script, [], new Dictionary<string, string>()), time: _clock);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await source.GetTokenAsync(Ct));
    }
}
