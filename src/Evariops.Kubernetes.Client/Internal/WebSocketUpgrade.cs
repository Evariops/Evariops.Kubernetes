using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Evariops.Kubernetes.Internal;

/// <summary>
/// The handshake of a WebSocket (RFC 6455 §4) over the client's own requests: its credentials, retries and span, and
/// the <c>Status</c> of a refusal, which <c>ClientWebSocket</c> would not give back.
/// </summary>
internal sealed class WebSocketUpgrade
{
    private const string AcceptSuffix = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly string[] _protocols;
    private readonly string _offered;

    /// <param name="protocols">The subprotocols offered, the preferred first.</param>
    public WebSocketUpgrade(params string[] protocols)
    {
        _protocols = protocols;
        _offered = string.Join(", ", protocols);
        Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>The nonce the server must answer with its <c>Sec-WebSocket-Accept</c>.</summary>
    public string Key { get; }

    public void AddHeaders(HttpRequestHeaders headers)
    {
        headers.TryAddWithoutValidation("Connection", "Upgrade");
        headers.TryAddWithoutValidation("Upgrade", "websocket");
        headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        headers.TryAddWithoutValidation("Sec-WebSocket-Key", Key);
        headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", _offered);
    }

    /// <summary>The answer a server owes to <paramref name="key"/>.</summary>
    [SuppressMessage("Security", "CA5350:Do not use weak cryptographic algorithms", Justification = "RFC 6455 fixes SHA-1 for the handshake; it proves nothing secret.")]
    public static string AcceptOf(string key) => Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + AcceptSuffix)));

    /// <summary>Checks a <c>101 Switching Protocols</c> answer.</summary>
    /// <returns>The subprotocol the server chose among those offered.</returns>
    /// <exception cref="WebSocketException">The answer is not that of a WebSocket server to this handshake.</exception>
    public string Accept(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Sec-WebSocket-Accept", out IEnumerable<string>? accepts) || !Single(accepts, out string? accept)
            || accept != AcceptOf(Key))
        {
            throw new WebSocketException(WebSocketError.HeaderError, "The server answered the upgrade without the Sec-WebSocket-Accept of its key.");
        }
        if (response.Headers.TryGetValues("Sec-WebSocket-Protocol", out IEnumerable<string>? chosen) && Single(chosen, out string? protocol))
        {
            foreach (string offered in _protocols)
            {
                if (offered == protocol)
                {
                    return offered;
                }
            }
        }
        throw new WebSocketException(WebSocketError.UnsupportedProtocol, $"The server chose none of the subprotocols offered ({_offered}).");
    }

    private static bool Single(IEnumerable<string> values, [NotNullWhen(true)] out string? value)
    {
        value = null;
        foreach (string candidate in values)
        {
            if (value is not null)
            {
                return false;
            }
            value = candidate.Trim();
        }
        return value is not null;
    }
}
