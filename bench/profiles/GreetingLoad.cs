using System.Diagnostics;
using System.Globalization;
using System.Net;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Profiles;

/// <summary>
/// The load of samples/AotOperator under evprof (operator.sh): <c>create</c> makes greetings in the namespace
/// <c>greetings</c> and waits until the operator has written each one's status; <c>update</c> changes each one's message
/// and waits for the status of its new generation. Only against a local API server.
/// </summary>
internal static class GreetingLoad
{
    private const string Namespace = "greetings";
    private const int InFlight = 16;

    public static async Task<int> RunAsync(string kubeconfig, string step, int count)
    {
        KubernetesApiOptions options = Kubeconfig.LoadFile(kubeconfig).ToOptions("test") with { RateLimit = null, FieldManager = "profiles-load" };
        string host = options.Server.IdnHost;
        if (!(host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address))))
        {
            Console.Error.WriteLine($"Refusing to load {options.Server}: only a local API server.");
            return 2;
        }
        using var api = KubernetesApi.Connect(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        CancellationToken ct = timeout.Token;
        long started = Stopwatch.GetTimestamp();
        long generation;
        switch (step)
        {
            case "create":
                if (await api.GetAsync<V1Namespace>(null, Namespace, ct) is null)
                {
                    await api.CreateAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = Namespace } }, cancellationToken: ct);
                }
                await ForEachAsync(count, i => CreateAsync(api, Name(i), ct));
                generation = 1;
                break;
            case "update":
                await ForEachAsync(count, async i =>
                {
                    using var patch = new JsonPatchBuilder().Replace("/spec/message", "hello again");
                    await api.PatchAsync<Greeting>(Namespace, Name(i), patch.Build(), cancellationToken: ct);
                });
                generation = 2;
                break;
            default:
                Console.Error.WriteLine("usage: profiles greetings <kubeconfig> create|update <count>");
                return 2;
        }
        long written = Stopwatch.GetTimestamp();
        int observed = 0;
        while (true)
        {
            KubernetesList<Greeting> list = await api.ListAllAsync<Greeting>(Namespace, cancellationToken: ct);
            observed = 0;
            foreach (Greeting greeting in list.Items)
            {
                if (greeting.Status is { Phase: "Written", ObservedGeneration: long seen } && seen >= generation)
                {
                    observed++;
                }
            }
            if (observed >= count)
            {
                break;
            }
            await Task.Delay(100, ct);
        }
        long reconciled = Stopwatch.GetTimestamp();
        // Each ConfigMap the operator wrote comes back as a change of a child it owns, and queues its greeting once more:
        // one more apply each, which changes nothing, at the client's default rate (20 requests a second). The step ends
        // once those passes are done, so that each window holds the passes of its own step, and the steady one none.
        await Task.Delay(TimeSpan.FromSeconds(count / 20.0 + 2), ct);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"greetings {step}: {count} written in {Stopwatch.GetElapsedTime(started, written).TotalMilliseconds:0} ms, their statuses after {Stopwatch.GetElapsedTime(started, reconciled).TotalMilliseconds:0} ms"));
        return 0;
    }

    private static string Name(int i) => "greeting-" + i.ToString(CultureInfo.InvariantCulture);

    // The CRD is installed by the operator once it leads: a create before it is refused (404), and tried again.
    private static async Task CreateAsync(KubernetesApi api, string name, CancellationToken ct)
    {
        var greeting = new Greeting
        {
            Metadata = new V1ObjectMeta { Name = name, Namespace = Namespace },
            Spec = new GreetingSpec { Message = "hello" },
        };
        while (true)
        {
            try
            {
                await api.CreateAsync(greeting, cancellationToken: ct);
                return;
            }
            catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                await Task.Delay(200, ct);
            }
            catch (KubernetesApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
            {
                return;
            }
        }
    }

    private static async Task ForEachAsync(int count, Func<int, Task> action)
    {
        int next = -1;
        var workers = new Task[InFlight];
        for (int w = 0; w < workers.Length; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                for (int i = Interlocked.Increment(ref next); i < count; i = Interlocked.Increment(ref next))
                {
                    await action(i);
                }
            });
        }
        await Task.WhenAll(workers);
    }
}
