using System.Net;
using System.Net.WebSockets;
using System.Text;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Verbs;

/// <summary><c>ExecAsync</c> over the WebSocket of <c>pods/exec</c>, against the fake that plays the API server and the command (PLAN L9).</summary>
public sealed class ExecTests : IDisposable
{
    private readonly FakeApiServer _server = new();
    private readonly KubernetesApi _api;

    public ExecTests()
    {
        _api = _server.CreateClient();
        _server.Seed(Pod("web", "node-1"));
        _server.Seed(Pod("pending", null));
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A protocol that loses a message hangs rather than fails: every exec is bounded.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static V1Pod Pod(string name, string? node) => new()
    {
        Metadata = new V1ObjectMeta { Name = name, Namespace = "shop" },
        Spec = new V1PodSpec { NodeName = node, Containers = [new V1Container { Name = "app", Image = "app" }, new V1Container { Name = "sidecar", Image = "sidecar" }] },
    };

    [Fact]
    public async Task A_command_runs_with_its_arguments_as_given_and_both_outputs_come_back()
    {
        FakeExecution? seen = null;
        _server.Exec = async (execution, ct) =>
        {
            seen = execution;
            await execution.StandardOutput.WriteAsync("out é\n"u8.ToArray(), ct);
            await execution.StandardError.WriteAsync("err\n"u8.ToArray(), ct);
            await execution.StandardOutput.WriteAsync("more\n"u8.ToArray(), ct);
            return 0;
        };

        ExecResult result = await _api.ExecAsync("shop", "web", ["sh", "-c", "echo a&b=c \"ü\""], "sidecar", Ct).WaitAsync(Bound, Ct);

        Assert.Equal(new ExecResult(0, "out é\nmore\n", "err\n"), result);
        Assert.NotNull(seen);
        Assert.Equal(["sh", "-c", "echo a&b=c \"ü\""], seen.Command);
        Assert.Equal("sidecar", seen.Container);
        Assert.Equal(("shop", "web"), (seen.Namespace, seen.Pod));
        // A WebSocket exec is authorized as create on pods/exec.
        Assert.Contains(_server.Accesses, access => access is { Verb: "create", Resource: "pods", Subresource: "exec", Name: "web" });
    }

    [Fact]
    public async Task A_non_zero_exit_code_is_a_result()
    {
        _server.Exec = async (execution, ct) =>
        {
            await execution.StandardError.WriteAsync("no such file\n"u8.ToArray(), ct);
            return 2;
        };

        ExecResult result = await _api.ExecAsync("shop", "web", ["cat", "/missing"], cancellationToken: Ct).WaitAsync(Bound, Ct);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("no such file\n", result.StandardError);
    }

    [Fact]
    public async Task The_input_is_streamed_to_its_end_which_closes_it_and_large_outputs_come_whole_and_in_order()
    {
        byte[] input = new byte[100_000];
        new Random(7).NextBytes(input);
        _server.Exec = async (execution, ct) =>
        {
            using var received = new MemoryStream();
            await execution.StandardInput.CopyToAsync(received, ct);
            byte[] all = received.ToArray();
            // Echoed twice, in pieces of every size.
            for (int round = 0; round < 2; round++)
            {
                for (int offset = 0, size = 1; offset < all.Length; offset += size, size = size * 3 % 70_000 + 1)
                {
                    await execution.StandardOutput.WriteAsync(all.AsMemory(offset, Math.Min(size, all.Length - offset)), ct);
                }
            }
            return 0;
        };
        using var output = new MemoryStream();

        int code = await _api.ExecStreamAsync("shop", "web", ["cat"], new ExecOptions { StandardInput = new MemoryStream(input), StandardOutput = output }, Ct).WaitAsync(Bound, Ct);

        Assert.Equal(0, code);
        Assert.Equal([.. input, .. input], output.ToArray());
    }

    [Fact]
    public async Task A_command_that_cannot_start_is_an_exception_with_its_status()
    {
        _server.Exec = (_, _) => throw new InvalidOperationException("exec: \"nope\": executable file not found in $PATH");

        KubernetesApiException exception = await Assert.ThrowsAsync<KubernetesApiException>(() => _api.ExecAsync("shop", "web", ["nope"], cancellationToken: Ct));

        Assert.Equal(HttpStatusCode.InternalServerError, exception.StatusCode);
        Assert.Equal("InternalError", exception.Reason);
        Assert.Contains("executable file not found", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nobody", null, HttpStatusCode.NotFound, "not found")]
    [InlineData("pending", null, HttpStatusCode.BadRequest, "does not have a host assigned")]
    [InlineData("web", "db", HttpStatusCode.BadRequest, "container db is not valid")]
    public async Task A_refused_upgrade_is_an_exception_with_the_status_of_its_body(string pod, string? container, HttpStatusCode code, string message)
    {
        _server.Exec = (_, _) => Task.FromResult(0);

        KubernetesApiException exception = await Assert.ThrowsAsync<KubernetesApiException>(() => _api.ExecAsync("shop", pod, ["true"], container, Ct));

        Assert.Equal(code, exception.StatusCode);
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.StartsWith("EXEC ", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_command_to_play_the_fake_refuses_and_says_how_to_give_one()
    {
        KubernetesApiException exception = await Assert.ThrowsAsync<KubernetesApiException>(() => _api.ExecAsync("shop", "web", ["true"], cancellationToken: Ct));

        Assert.Contains("FakeApiServer.Exec", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_closes_the_connection_and_the_command_sees_its_client_gone()
    {
        var running = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        _server.Exec = async (_, ct) =>
        {
            ct.Register(() => stopped.TrySetResult());
            running.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task<ExecResult> exec = _api.ExecAsync("shop", "web", ["sleep", "infinity"], cancellationToken: cancel.Token);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exec);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task An_input_that_fails_is_the_error_seen_not_the_connection_it_closed()
    {
        _server.Exec = async (execution, ct) =>
        {
            await execution.StandardInput.CopyToAsync(Stream.Null, ct);
            return 0;
        };

        IOException exception = await Assert.ThrowsAsync<IOException>(() => _api.ExecStreamAsync("shop", "web", ["cat"],
            new ExecOptions { StandardInput = new FailingStream() }, Ct).WaitAsync(Bound, Ct));

        Assert.Equal("the disk is gone", exception.Message);
    }

    [Fact]
    public async Task A_command_that_ends_gives_its_code_back_while_its_input_is_still_read_without_listening()
    {
        _server.Exec = (_, _) => Task.FromResult(7);
        using var deaf = new DeafStream();
        try
        {
            int code = await _api.ExecStreamAsync("shop", "web", ["true"], new ExecOptions { StandardInput = deaf }, Ct).WaitAsync(Bound, Ct);
            Assert.Equal(7, code);
        }
        finally
        {
            deaf.Release();
        }
    }

    [Fact]
    public void The_handshake_answer_is_that_of_RFC_6455()
        => Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", WebSocketUpgrade.AcceptOf("dGhlIHNhbXBsZSBub25jZQ=="));

    [Fact]
    public void An_upgrade_answered_for_another_key_or_protocol_is_refused()
    {
        var upgrade = new WebSocketUpgrade("v5.channel.k8s.io", "v4.channel.k8s.io");
        using var wrongKey = new HttpResponseMessage(HttpStatusCode.SwitchingProtocols);
        wrongKey.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept", WebSocketUpgrade.AcceptOf("another"));
        wrongKey.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", "v5.channel.k8s.io");
        using var wrongProtocol = new HttpResponseMessage(HttpStatusCode.SwitchingProtocols);
        wrongProtocol.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept", WebSocketUpgrade.AcceptOf(upgrade.Key));
        wrongProtocol.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", "channel.k8s.io");
        using var right = new HttpResponseMessage(HttpStatusCode.SwitchingProtocols);
        right.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept", WebSocketUpgrade.AcceptOf(upgrade.Key));
        right.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", "v4.channel.k8s.io");

        Assert.Equal(WebSocketError.HeaderError, Assert.Throws<WebSocketException>(() => upgrade.Accept(wrongKey)).WebSocketErrorCode);
        Assert.Equal(WebSocketError.UnsupportedProtocol, Assert.Throws<WebSocketException>(() => upgrade.Accept(wrongProtocol)).WebSocketErrorCode);
        Assert.Equal("v4.channel.k8s.io", upgrade.Accept(right));
    }

    /// <summary>A console's input: its read blocks until a line comes, whatever its token says.</summary>
    private sealed class DeafStream : Stream
    {
        private readonly ManualResetEventSlim _line = new(false);

        public void Release() => _line.Set();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Task.Run(() => Read([], 0, 0), CancellationToken.None));

        public override int Read(byte[] buffer, int offset, int count)
        {
            _line.Wait();
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _line.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class FailingStream : Stream
    {
        private int _reads;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ == 0)
            {
                return ValueTask.FromResult(Encoding.UTF8.GetBytes("first", buffer.Span));
            }
            throw new IOException("the disk is gone");
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
