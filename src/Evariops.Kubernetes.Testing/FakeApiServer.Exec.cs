using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Testing;

/// <summary>A command the fake API server runs for <c>pods/exec</c> (<see cref="FakeApiServer.Exec"/>).</summary>
public sealed class FakeExecution
{
    internal FakeExecution(string ns, string pod, string? container, IReadOnlyList<string> command, Stream input, Stream output, Stream error)
    {
        Namespace = ns;
        Pod = pod;
        Container = container;
        Command = command;
        StandardInput = input;
        StandardOutput = output;
        StandardError = error;
    }

    /// <summary>The pod's namespace.</summary>
    public string Namespace { get; }

    /// <summary>The pod.</summary>
    public string Pod { get; }

    /// <summary>The container asked for; <see langword="null"/> for the default one.</summary>
    public string? Container { get; }

    /// <summary>The command and its arguments.</summary>
    public IReadOnlyList<string> Command { get; }

    /// <summary>What the client sends, to the end it closes; empty when it sends nothing.</summary>
    public Stream StandardInput { get; }

    /// <summary>The command's standard output, to the client.</summary>
    public Stream StandardOutput { get; }

    /// <summary>The command's standard error, to the client.</summary>
    public Stream StandardError { get; }
}

public sealed partial class FakeApiServer
{
    private const string ExecProtocolV5 = "v5.channel.k8s.io";
    private const string ExecProtocolV4 = "v4.channel.k8s.io";

    /// <summary>
    /// The commands of <c>pods/exec</c>, which the fake serves as the API server does, over a WebSocket
    /// (<c>v5.channel.k8s.io</c>): the pod must exist and be bound to a node, the container be one of its own. The
    /// function plays the command: it reads its input, writes its outputs, returns its exit code; an exception is a
    /// command that could not start. None by default: an exec is then refused (400).
    /// </summary>
    public Func<FakeExecution, CancellationToken, Task<int>>? Exec { get; set; }

    private HttpResponseMessage ExecUpgrade(HttpRequestMessage request, FakeRequest parsed)
    {
        string ns = parsed.Namespace!;
        string pod = parsed.Name!;
        string? container = parsed.QueryValue("container");
        lock (_lock)
        {
            if (!_objects.TryGetValue(new StoreKey(ResourceId(V1Pod.Descriptor), ns, pod), out JsonObject? stored))
            {
                return Respond(StatusResult(HttpStatusCode.NotFound, "NotFound", $"pods \"{pod}\" not found", V1Pod.Descriptor, pod));
            }
            if (stored["spec"]?["nodeName"] is null)
            {
                return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", $"pod {pod} does not have a host assigned"));
            }
            if (container is not null && !HasContainer(stored, container))
            {
                return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", $"container {container} is not valid for pod {pod}"));
            }
        }
        if (!request.Headers.TryGetValues("Upgrade", out IEnumerable<string>? upgrades) || !Contains(upgrades, "websocket")
            || !request.Headers.TryGetValues("Sec-WebSocket-Key", out IEnumerable<string>? keys))
        {
            return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", "Upgrade request required"));
        }
        string? protocol = null;
        if (request.Headers.TryGetValues("Sec-WebSocket-Protocol", out IEnumerable<string>? offered))
        {
            protocol = Contains(offered, ExecProtocolV5) ? ExecProtocolV5 : Contains(offered, ExecProtocolV4) ? ExecProtocolV4 : null;
        }
        if (protocol is null)
        {
            return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", "no streaming protocol the fake speaks was offered"));
        }
        if (Exec is not { } exec)
        {
            return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", "the fake API server runs no command: set FakeApiServer.Exec"));
        }
        var command = new List<string>();
        foreach (string pair in request.RequestUri!.Query.TrimStart('?').Split('&'))
        {
            if (pair.StartsWith("command=", StringComparison.Ordinal))
            {
                command.Add(Uri.UnescapeDataString(pair["command=".Length..]));
            }
        }
        if (command.Count == 0)
        {
            return Respond(StatusResult(HttpStatusCode.BadRequest, "BadRequest", "you must specify at least one command for the container"));
        }

        var toServer = new Pipe();
        var toClient = new Pipe();
        var response = new HttpResponseMessage(HttpStatusCode.SwitchingProtocols)
        {
            Content = new DuplexContent(new DuplexStream(toClient.Reader, toServer.Writer)),
            RequestMessage = request,
        };
        response.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        response.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        response.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept", WebSocketUpgrade.AcceptOf(First(keys)));
        response.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", protocol);
        bool input = parsed.QueryValue("stdin") is "true" or "1";
        _ = ServeExecAsync(new DuplexStream(toServer.Reader, toClient.Writer), protocol, input, exec, ns, pod, container, command);
        return response;
    }

    private static async Task ServeExecAsync(Stream connection, string protocol, bool input, Func<FakeExecution, CancellationToken, Task<int>> exec,
        string ns, string pod, string? container, List<string> command)
    {
        using WebSocket socket = WebSocket.CreateFromStream(connection, new WebSocketCreationOptions { IsServer = true, SubProtocol = protocol });
        using var gone = new CancellationTokenSource();
        using var sending = new SemaphoreSlim(1, 1);
        var stdin = new Pipe();
        if (!input)
        {
            await stdin.Writer.CompleteAsync().ConfigureAwait(false);
        }
        Task reading = ReadClientAsync(socket, stdin.Writer, gone);
        JsonObject status;
        try
        {
            int code = await exec(new FakeExecution(ns, pod, container, command, stdin.Reader.AsStream(),
                new ChannelStream(socket, 1, sending), new ChannelStream(socket, 2, sending)), gone.Token).ConfigureAwait(false);
            status = code == 0
                ? new JsonObject { ["metadata"] = new JsonObject(), ["status"] = "Success" }
                : new JsonObject
                {
                    ["metadata"] = new JsonObject(),
                    ["status"] = "Failure",
                    ["message"] = $"command terminated with non-zero exit code: exit status {code}",
                    ["reason"] = "NonZeroExitCode",
                    ["details"] = new JsonObject { ["causes"] = new JsonArray(new JsonObject { ["reason"] = "ExitCode", ["message"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture) }) },
                };
        }
        catch (Exception exception) when (!gone.IsCancellationRequested)
        {
            // What the kubelet answers for a command that does not start.
            status = new JsonObject
            {
                ["metadata"] = new JsonObject(),
                ["status"] = "Failure",
                ["message"] = exception.Message,
                ["reason"] = "InternalError",
                ["code"] = 500,
            };
        }
        catch (Exception)
        {
            // The client left: nobody to answer.
            await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }
        try
        {
            await new ChannelStream(socket, 3, sending).WriteAsync(Encoding.UTF8.GetBytes(status.ToJsonString())).ConfigureAwait(false);
            await sending.WaitAsync().ConfigureAwait(false);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException)
        {
            // The client left in the meantime.
        }
        await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // The client's messages: its input, the close of its input, its close.
    private static async Task ReadClientAsync(WebSocket socket, PipeWriter stdin, CancellationTokenSource gone)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        int channel = -1;
        bool closeMessage = false;
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                Memory<byte> data = buffer.AsMemory(0, result.Count);
                if (channel < 0 && !data.IsEmpty)
                {
                    channel = data.Span[0];
                    data = data[1..];
                    closeMessage = channel == 255;
                }
                if (channel == 0 && !data.IsEmpty)
                {
                    await stdin.WriteAsync(data).ConfigureAwait(false);
                }
                else if (closeMessage && !data.IsEmpty && data.Span[0] == 0)
                {
                    await stdin.CompleteAsync().ConfigureAwait(false);
                }
                if (result.EndOfMessage)
                {
                    channel = -1;
                    closeMessage = false;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or IOException or OperationCanceledException)
        {
            // The connection ended without a close.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            await stdin.CompleteAsync().ConfigureAwait(false);
            if (socket.State != WebSocketState.Closed && socket.State != WebSocketState.CloseSent)
            {
                // Gone before the command's end: it is stopped.
                await gone.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private static bool HasContainer(JsonObject pod, string name)
    {
        foreach (string list in (string[])["containers", "initContainers", "ephemeralContainers"])
        {
            if (pod["spec"]?[list] is JsonArray containers)
            {
                foreach (JsonNode? container in containers)
                {
                    if (container?["name"]?.GetValue<string>() == name)
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool Contains(IEnumerable<string> headerValues, string token)
    {
        foreach (string value in headerValues)
        {
            foreach (string part in value.Split(','))
            {
                if (part.Trim().Equals(token, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string First(IEnumerable<string> values)
    {
        foreach (string value in values)
        {
            return value;
        }
        return "";
    }

    /// <summary>One end of an in-memory connection.</summary>
    private sealed class DuplexStream(PipeReader reader, PipeWriter writer) : Stream
    {
        private readonly Stream _in = reader.AsStream();
        private readonly Stream _out = writer.AsStream();

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _in.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _in.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => _out.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _out.WriteAsync(buffer, cancellationToken);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _out.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Flush() => _out.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _out.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // The other end reads the end of the stream.
                reader.Complete();
                writer.Complete();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>The body of a 101: the connection itself, as <c>SocketsHttpHandler</c> gives it.</summary>
    private sealed class DuplexContent(Stream connection) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(connection);

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => Task.FromResult(connection);

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => connection;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                connection.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>A command's output: each write is one message on its channel.</summary>
    private sealed class ChannelStream(WebSocket socket, byte channel, SemaphoreSlim sending) : Stream
    {
        public override bool CanRead => false;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] message = ArrayPool<byte>.Shared.Rent(buffer.Length + 1);
            try
            {
                message[0] = channel;
                buffer.CopyTo(message.AsMemory(1));
                await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await socket.SendAsync(message.AsMemory(0, buffer.Length + 1), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    sending.Release();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(message);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
