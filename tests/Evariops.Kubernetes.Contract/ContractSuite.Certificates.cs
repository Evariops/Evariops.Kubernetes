using System.Text;
using Evariops.Kubernetes.Certificates;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Contract;

/// <summary>The certificates' cases (PLAN L8a): an authority kept in a Secret, and the leaves it writes.</summary>
public static partial class ContractSuite
{
    private static async Task SecretBackedAuthorityCase(ContractContext c)
    {
        var keeper = new SecretBackedAuthority(c.Api, new SecretBackedAuthorityOptions
        {
            Namespace = c.Namespace,
            SecretName = "peers-ca",
            Subject = "CN=contract peers",
        });
        using CertificateAuthority authority = await keeper.EnsureAsync(c.CancellationToken);
        using CertificateAuthority again = await keeper.EnsureAsync(c.CancellationToken);
        Check.Equal(authority.Certificate.Thumbprint, again.Certificate.Thumbprint, "the authority read back");

        var request = new LeafRequest("CN=peers") { DnsNames = ["*.peers.svc"] };
        Check.True(await keeper.EnsureLeafAsync(c.Namespace, "peers-tls", request, c.CancellationToken), "a leaf issued");
        Check.True(!await keeper.EnsureLeafAsync(c.Namespace, "peers-tls", request, c.CancellationToken), "a good leaf kept");

        V1Secret leaf = (await c.Api.GetAsync<V1Secret>(c.Namespace, "peers-tls", c.CancellationToken))!;
        Check.Equal("kubernetes.io/tls", leaf.Type, "the leaf's type");
        Check.Equal(authority.Pem.CertificatePem, Encoding.UTF8.GetString(leaf.Data!["ca.crt"]), "the leaf's ca.crt");
        Check.True(!authority.Renews(Encoding.UTF8.GetString(leaf.Data["tls.crt"]), TimeProvider.System.GetUtcNow()), "the leaf is the authority's");

        // A Secret of another type under the leaf's name is renewed in place by a guarded merge patch.
        leaf.Data["tls.crt"] = Encoding.UTF8.GetBytes("garbage");
        await c.Api.ReplaceAsync(leaf, cancellationToken: c.CancellationToken);
        Check.True(await keeper.EnsureLeafAsync(c.Namespace, "peers-tls", request, c.CancellationToken), "an unreadable leaf issued again");
        V1Secret renewed = (await c.Api.GetAsync<V1Secret>(c.Namespace, "peers-tls", c.CancellationToken))!;
        Check.True(!authority.Renews(Encoding.UTF8.GetString(renewed.Data!["tls.crt"]), TimeProvider.System.GetUtcNow()), "the new leaf is the authority's");
    }
}
