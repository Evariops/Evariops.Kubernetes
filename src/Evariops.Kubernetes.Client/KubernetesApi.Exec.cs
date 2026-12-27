using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Evariops.Kubernetes.Internal;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes;

public sealed partial class KubernetesApi
{
    // The channels of k8s.io/apimachinery/pkg/util/remotecommand: one byte ahead of every binary message.
    private const string ExecProtocolV5 = "v5.channel.k8s.io";
    private const string ExecProtocolV4 = "v4.channel.k8s.io";
    private const byte StandardInputChannel = 0;
    private const byte StandardOutputChannel = 1;
    private const byte StandardErrorChannel = 2;
    private const byte StatusChannel = 3;
    private const byte CloseChannel = 255;
    private const int ExecChunk = 32 * 1024;

    /// <summary>
    /// Runs a command in a container, as <c>kubectl exec</c> does, and waits for its end: what tests and tools against a
    /// real cluster need (PLAN L9). The output is kept whole in memory; <see cref="ExecStreamAsync"/> streams it.
    /// </summary>
    /// <param name="ns">The pod's namespace.</param>
    /// <param name="pod">The pod.</param>
    /// <param name="command">The command and its arguments, run as is: no shell unless it is the command.</param>
    /// <param name="container">The container; the pod's default one when <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the request and closes the connection; the command may go on.</param>
    /// <returns>The exit code and the outputs; a non-zero exit code is a result, not an exception.</returns>
    /// <exception cref="KubernetesApiException">
    /// The API server refused the request (404 for a pod that does not exist, 400 for one not running) or the command
    /// could not start (no such executable, no such container).
    /// </exception>
    public async Task<ExecResult> ExecAsync(string ns, string pod, IReadOnlyList<string> command, string? container = null,
        CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        int code = await ExecStreamAsync(ns, pod, command, new ExecOptions { Container = container, StandardOutput = output, StandardError = error },
            cancellationToken).ConfigureAwait(false);
        return new ExecResult(code, Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length),
            Encoding.UTF8.GetString(error.GetBuffer(), 0, (int)error.Length));
    }

    /// <summary>
    /// Runs a command in a container over a WebSocket (<c>v5.channel.k8s.io</c>), its input and outputs streamed, and
    /// waits for its end. No terminal: no <c>tty</c>, no resize.
    /// </summary>
    /// <param name="ns">The pod's namespace.</param>
    /// <param name="pod">The pod.</param>
    /// <param name="command">The command and its arguments, run as is: no shell unless it is the command.</param>
    /// <param name="options">The container, and the streams.</param>
    /// <param name="cancellationToken">Cancels the request and closes the connection; the command may go on.</param>
    /// <returns>The command's exit code.</returns>
    /// <exception cref="KubernetesApiException">
    /// The API server refused the request (404 for a pod that does not exist, 400 for one not running) or the command
    /// could not start (no such executable, no such container).
    /// </exception>
    /// <exception cref="KubernetesTransportException">The connection ended before the command's status came.</exception>
    public async Task<int> ExecStreamAsync(string ns, string pod, IReadOnlyList<string> command, ExecOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ns);
        ArgumentException.ThrowIfNullOrEmpty(pod);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
        if (command.Count == 0)
        {
            throw new ArgumentException("A command is needed.", nameof(command));
        }
        string what = Describe(V1Pod.Descriptor, ns, pod, "exec");

        var query = new StringBuilder();
        foreach (string argument in command)
        {
            ArgumentNullException.ThrowIfNull(argument, nameof(command));
            query.Append("command=").Append(Uri.EscapeDataString(argument)).Append('&');
        }
        if (options.Container is { } container)
        {
            query.Append("container=").Append(Uri.EscapeDataString(container)).Append('&');
        }
        if (options.StandardInput is not null)
        {
            query.Append("stdin=true&");
        }
        // Both outputs are always asked for: a command whose output nobody reads blocks once its pipe is full.
        query.Append("stdout=true&stderr=true");

        // The upgrade is a GET; RBAC wants create on pods/exec from 1.35 on (get before).
        var upgrade = new WebSocketUpgrade(ExecProtocolV5, ExecProtocolV4);
        using Response response = await SendAsync(HttpMethod.Get, RequestUri.Of(_server, V1Pod.Descriptor, ns, pod, "exec", query.ToString()), null,
            RequestKind.Stream, "create", V1Pod.Descriptor.Label("exec"), cancellationToken, upgrade: upgrade).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.SwitchingProtocols)
        {
            throw await ErrorAsync(response, "EXEC", what).ConfigureAwait(false);
        }
        string protocol = upgrade.Accept(response.Message);
        if (options.StandardInput is not null && protocol != ExecProtocolV5)
        {
            // v4 cannot close a stream: a command that reads its input to the end would never end.
            throw new NotSupportedException($"EXEC {what}: the API server speaks {protocol}, which cannot close the standard input.");
        }

        Stream connection = await response.Message.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using WebSocket socket = WebSocket.CreateFromStream(connection, new WebSocketCreationOptions
        {
            SubProtocol = protocol,
            // kubectl pings every 5 s and gives up after 12 unanswered.
            KeepAliveInterval = TimeSpan.FromSeconds(5),
            KeepAliveTimeout = TimeSpan.FromSeconds(61),
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var input = new ExecInput(socket);
        Task pumping = options.StandardInput is { } source ? input.PumpAsync(source, stop.Token) : Task.CompletedTask;
        V1Status? status;
        try
        {
            status = await ReadExecAsync(socket, options.StandardOutput, options.StandardError, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested
            && input.Failure is { } failure)
        {
            // The input failed and aborted the connection under the read (which then reads as cancelled): its own error
            // is the one to see.
            failure.Throw();
            throw;
        }
        finally
        {
            stop.Cancel();
            // The command has ended, or the connection: its input is no longer needed. A read of it that does not listen
            // to its token (Console.OpenStandardInput on Unix, any stream whose ReadAsync is Stream's own) would hold the
            // result back, which kubectl does not: the pump is left to end on its own, its failure observed.
            if (pumping.IsCompleted)
            {
                await pumping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            else
            {
                _ = pumping.ContinueWith(static pump => _ = pump.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        if (status is null)
        {
            throw new KubernetesTransportException($"EXEC {what}: the connection ended before the command's status.");
        }
        if (status.Status == "Success")
        {
            return 0;
        }
        if (status.Reason == "NonZeroExitCode" && status.Details?.Causes is { } causes)
        {
            foreach (V1StatusCause cause in causes)
            {
                if (cause.Reason == "ExitCode" && int.TryParse(cause.Message, NumberStyles.None, CultureInfo.InvariantCulture, out int code))
                {
                    return code;
                }
            }
        }
        throw new KubernetesApiException($"EXEC {what}: {status.Reason}: {status.Message}",
            status.Code is int http and >= 400 and < 600 ? (HttpStatusCode)http : HttpStatusCode.InternalServerError, status);
    }

    // Demultiplexes the messages until the server closes, after the status; a status is enough if it drops the
    // connection without a close.
    private static async Task<V1Status?> ReadExecAsync(WebSocket socket, Stream? output, Stream? error, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ExecChunk);
        ArrayBufferWriter<byte>? statusBytes = null;
        V1Status? status = null;
        int channel = -1;
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                catch (WebSocketException exception) when (status is not null && exception.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
                {
                    return status;
                }
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
                    }
                    return status;
                }
                Memory<byte> data = buffer.AsMemory(0, result.Count);
                if (channel < 0 && !data.IsEmpty)
                {
                    channel = data.Span[0];
                    data = data[1..];
                }
                if (!data.IsEmpty)
                {
                    switch (channel)
                    {
                        case StandardOutputChannel when output is not null:
                            await output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                            break;
                        case StandardErrorChannel when error is not null:
                            await error.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                            break;
                        case StatusChannel:
                            (statusBytes ??= new ArrayBufferWriter<byte>()).Write(data.Span);
                            break;
                    }
                }
                if (result.EndOfMessage)
                {
                    if (channel == StatusChannel && statusBytes is { WrittenCount: > 0 })
                    {
                        status = JsonCodec.TryDeserialize(statusBytes.WrittenSpan, out V1Status? decoded) && decoded is not null
                            ? decoded
                            : new V1Status { Status = "Failure", Reason = "InternalError", Message = "a status that is not one: " + Encoding.UTF8.GetString(statusBytes.WrittenSpan) };
                        statusBytes.ResetWrittenCount();
                    }
                    channel = -1;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Copies a stream to the command's standard input, then closes it.</summary>
    private sealed class ExecInput(WebSocket socket)
    {
        private volatile System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failure;

        /// <summary>Why the input failed; the connection is then aborted.</summary>
        public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure => _failure;

        public async Task PumpAsync(Stream source, CancellationToken cancellationToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ExecChunk + 1);
            try
            {
                buffer[0] = StandardInputChannel;
                while (true)
                {
                    int read = await source.ReadAsync(buffer.AsMemory(1, ExecChunk), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    await socket.SendAsync(buffer.AsMemory(0, read + 1), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
                }
                buffer[0] = CloseChannel;
                buffer[1] = StandardInputChannel;
                await socket.SendAsync(buffer.AsMemory(0, 2), WebSocketMessageType.Binary, true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not WebSocketException)
            {
                // The input's own failure (the source threw): the command would wait for the rest forever.
                _failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
                socket.Abort();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
