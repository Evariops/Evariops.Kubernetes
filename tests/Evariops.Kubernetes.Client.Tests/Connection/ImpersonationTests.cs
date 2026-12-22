using System.Net;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Client.Tests.Connection;

public sealed class ImpersonationTests
{
    /// <summary>Answers 404 to everything and keeps the last request's headers.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public List<(string Name, string Value)> Headers { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Headers.Clear();
            foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
            {
                foreach (string value in header.Value)
                {
                    Headers.Add((header.Key, value));
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }
    }

    private static KubernetesApi Client(Recorder recorder, Impersonation impersonation)
        => KubernetesApi.Connect(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = recorder, Impersonate = impersonation, RateLimit = null });

    [Fact]
    public async Task A_user_a_group_and_extra_fields_become_headers()
    {
        var recorder = new Recorder();
        using KubernetesApi api = Client(recorder, new Impersonation("jane", ["team-a"], new Dictionary<string, IReadOnlyList<string>>
        {
            ["acme.com/project"] = ["p1"],
            ["scopes"] = ["view"],
        }));
        await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken);
        Assert.Contains(("Impersonate-User", "jane"), recorder.Headers);
        Assert.Contains(("Impersonate-Group", "team-a"), recorder.Headers);
        Assert.Contains(("Impersonate-Extra-acme.com%2Fproject", "p1"), recorder.Headers);
        Assert.Contains(("Impersonate-Extra-scopes", "view"), recorder.Headers);
    }

    [Fact]
    public async Task An_impersonating_client_shares_the_connections_and_leaves_them_open()
    {
        var recorder = new Recorder();
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = recorder, RateLimit = null });

        using (KubernetesApi operatorRole = api.Impersonating(new Impersonation("console:operator", ["acme:operators"])))
        {
            await operatorRole.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken);
            Assert.Contains(("Impersonate-User", "console:operator"), recorder.Headers);
            Assert.Contains(("Impersonate-Group", "acme:operators"), recorder.Headers);
        }

        // Disposed, it closed nothing: the client it came from goes on, as itself.
        await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken);
        Assert.DoesNotContain(recorder.Headers, h => h.Name.StartsWith("Impersonate-", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => api.Impersonating(new Impersonation("console:operator", ["a", "b"])));
    }

    [Fact]
    public void Two_groups_are_refused_when_the_client_is_built()
    {
        NotSupportedException exception = Assert.Throws<NotSupportedException>(() => Client(new Recorder(), new Impersonation("jane", ["a", "b"])));
        Assert.Contains("more than one group", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_values_of_an_extra_field_are_refused_when_the_client_is_built()
        => Assert.Throws<NotSupportedException>(() => Client(new Recorder(), new Impersonation("jane", Extra: new Dictionary<string, IReadOnlyList<string>> { ["scopes"] = ["a", "b"] })));

    [Fact]
    public async Task The_uid_becomes_its_header()
    {
        var recorder = new Recorder();
        using KubernetesApi api = Client(recorder, new Impersonation("jane") { Uid = "42" });
        await api.GetAsync<V1ConfigMap>("default", "a", TestContext.Current.CancellationToken);
        Assert.Contains(("Impersonate-Uid", "42"), recorder.Headers);
    }

    public static TheoryData<Impersonation> Injections => new()
    {
        new Impersonation("alice\r\nImpersonate-Group: system:masters"),
        new Impersonation("alice\n"),
        new Impersonation("alice", ["team\r\nImpersonate-Group: system:masters"]),
        new Impersonation("alice", null, new Dictionary<string, IReadOnlyList<string>> { ["scopes"] = ["a\r\nImpersonate-Group: system:masters"] }),
        new Impersonation("alice") { Uid = "1\0" },
        new Impersonation("andr\u00e9"),
    };

    [Theory]
    [MemberData(nameof(Injections), DisableDiscoveryEnumeration = true)]
    public void A_name_that_would_write_headers_of_its_own_is_refused(Impersonation impersonation)
    {
        Assert.Throws<ArgumentException>(() => Client(new Recorder(), impersonation));
        using KubernetesApi api = KubernetesApi.Connect(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = new Recorder() });
        Assert.Throws<ArgumentException>(() => api.Impersonating(impersonation));
    }

    [Fact]
    public void An_empty_user_is_refused()
        => Assert.Throws<ArgumentException>(() => Client(new Recorder(), new Impersonation("")));
}
