using Evariops.Kubernetes.Contract;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Contract.Tests;

/// <summary>The contract suite, case by case, against the fake and against each real API server (PLAN T3).</summary>
public sealed class ContractTests(ApiServers servers)
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (ContractCase contractCase in ContractSuite.All)
        {
            if (contractCase.Target == ContractTarget.Both)
            {
                data.Add("fake", contractCase.Name);
            }
            foreach (string version in ApiServers.Versions)
            {
                data.Add(version, contractCase.Name);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Contract(string target, string name)
    {
        ContractCase contractCase = Find(name);
        CancellationToken ct = TestContext.Current.CancellationToken;
        string ns = "c-" + Guid.NewGuid().ToString("N")[..10];
        if (target == "fake")
        {
            using var fake = new FakeApiServer();
            fake.RegisterCustomResourceDefinitions([Widget.CustomResourceDefinition()]);
            using KubernetesApi api = fake.CreateClient();
            await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: ct);
            await contractCase.Run(new ContractContext(api, ns, IsReal: false, ct));
            return;
        }
        using (var real = new KubernetesApi(servers[target].Options))
        {
            await real.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = ns } }, cancellationToken: ct);
            await contractCase.Run(new ContractContext(real, ns, IsReal: true, ct));
        }
    }

    private static ContractCase Find(string name)
    {
        foreach (ContractCase contractCase in ContractSuite.All)
        {
            if (contractCase.Name == name)
            {
                return contractCase;
            }
        }
        throw new ArgumentException($"No contract case named '{name}'.", nameof(name));
    }
}
