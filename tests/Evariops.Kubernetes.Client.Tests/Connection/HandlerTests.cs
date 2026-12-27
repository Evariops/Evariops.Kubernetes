using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Connection;

/// <summary>What the client's connections ask of a server and of a proxy, as seen on the wire.</summary>
public sealed class HandlerTests
{
    [Fact]
    public void The_connections_a_rotation_replaced_are_kept_for_a_few_rotations_then_closed()
    {
        using var directory = new TempDirectory();
        directory.Write("token", "the-token");
        directory.Write("ca.crt", Pki.Create().CaPem);
        KubernetesApiOptions options = KubernetesApiOptions.InPod(directory.Path, "localhost", 6443);
        using var connections = new Internal.Connections(options);
        var generations = new List<HttpMessageInvoker> { connections.Current };
        for (int rotation = 0; rotation <= Internal.Connections.MaxReplaced; rotation++)
        {
            directory.Write("ca.crt", Pki.Create().CaPem);
            Assert.True(connections.ReadAuthoritiesAgain(options));
            generations.Add(connections.Current);
        }

        // The oldest is closed; the others still carry what they opened.
        Assert.Throws<ObjectDisposedException>(() => Send(generations[0]));
        Assert.IsNotType<ObjectDisposedException>(Record.Exception(() => Send(generations[1])));

        static void Send(HttpMessageInvoker invoker)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://localhost:1/");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            _ = invoker.SendAsync(request, cancelled.Token);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // From the protocol's 64 KiB, a page of 1 MiB took five round trips.
    [Fact]
    public async Task A_page_of_a_list_fits_the_window_of_its_stream()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 pair = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions
        {
            Server = new Uri($"https://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}"),
            InsecureSkipTlsVerify = true,
            ReadRetries = 0,
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task request = api.GetAsync<V1ConfigMap>("shop", "a", stop.Token).AsTask();

        using TcpClient client = await listener.AcceptTcpClientAsync(Ct);
        using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            ApplicationProtocols = [SslApplicationProtocol.Http2],
        }, Ct);
        // The preface, then the client's SETTINGS: pairs of an identifier and a value, 4 for the window of a stream.
        var head = new byte[24 + 9];
        await tls.ReadExactlyAsync(head, Ct);
        Assert.Equal("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n", Encoding.ASCII.GetString(head, 0, 24));
        Assert.Equal(4, head[24 + 3]);
        var settings = new byte[(head[24] << 16) | (head[25] << 8) | head[26]];
        await tls.ReadExactlyAsync(settings, Ct);
        uint window = 0;
        for (int i = 0; i < settings.Length; i += 6)
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(settings.AsSpan(i)) == 4)
            {
                window = BinaryPrimitives.ReadUInt32BigEndian(settings.AsSpan(i + 2));
            }
        }

        Assert.True(window >= ListOptions.Default.PageBytes, $"a window of {window} bytes");
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    [Theory]
    [InlineData("operator:p%40ss%3Aword@", "operator:p@ss:word")]
    [InlineData("operator@", "operator:")]
    [InlineData("", null)]
    public async Task A_proxy_gets_every_request_and_the_credentials_of_its_address(string userInfo, string? credentials)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var seen = new List<string>();
        Task proxy = ProxyAsync(listener, asks: credentials is not null, seen);
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions
        {
            Server = new Uri("http://api.cluster.invalid"),
            Proxy = new Uri($"http://{userInfo}127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"),
            ReadRetries = 0,
        });

        V1ConfigMap map = (await api.GetAsync<V1ConfigMap>("shop", "a", Ct))!;

        Assert.Equal("answered", map.Metadata!.Name);
        listener.Stop();
        await proxy;
        Assert.All(seen, r => Assert.StartsWith("GET http://api.cluster.invalid/api/v1/namespaces/shop/configmaps/a ", r, StringComparison.Ordinal));
        string? sent = seen[^1].Split("\r\n").FirstOrDefault(h => h.StartsWith("Proxy-Authorization: Basic ", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(credentials, sent is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(sent["Proxy-Authorization: Basic ".Length..])));
    }

    /// <summary>A proxy that answers in the server's place, once it has the credentials it asks for.</summary>
    private static async Task ProxyAsync(TcpListener listener, bool asks, List<string> seen)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (Exception exception) when (exception is SocketException or InvalidOperationException)
            {
                return;
            }
            using (client)
            {
                NetworkStream stream = client.GetStream();
                var buffer = new byte[8192];
                int length = 0;
                while (!buffer.AsSpan(0, length).EndsWith("\r\n\r\n"u8))
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(length));
                    if (read == 0)
                    {
                        break;
                    }
                    length += read;
                }
                string request = Encoding.ASCII.GetString(buffer, 0, length);
                seen.Add(request);
                await stream.WriteAsync(asks && !request.Contains("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)
                    ? "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"p\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray()
                    : "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 32\r\nConnection: close\r\n\r\n{\"metadata\":{\"name\":\"answered\"}}"u8.ToArray());
            }
        }
    }
}
