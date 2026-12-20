using System.Net;
using System.Net.Sockets;
using Evariops.Kubernetes.Pods;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>The drain of the pod, in the host (PLAN L7).</summary>
public sealed class DrainTests : IAsyncDisposable
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        Assert.True(condition());
    }

    private WebApplication Build(Action<WebApplicationBuilder> server)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.Logging.ClearProviders();
        server(builder);
        builder.Services.AddDrain();
        WebApplication app = builder.Build();
        app.UseDrain();
        app.MapOperatorEndpoints();
        app.MapGet("/work", async context =>
        {
            _entered.TrySetResult();
            await _release.Task;
            await context.Response.WriteAsync("done");
        });
        app.MapGet("/redo", static async context => await context.RequestServices.GetRequiredService<DrainCoordinator>()
            .AbandonOnDrainAsync(async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }, context.RequestAborted));
        return app;
    }

    private static Task<HttpContext> SendAsync(TestServer server, string path, IPAddress? remote = null, IPAddress? local = null)
        => server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = path;
            context.Connection.RemoteIpAddress = remote;
            context.Connection.LocalIpAddress = local;
        }, Ct);

    private static async Task<string> BodyOf(HttpContext context)
    {
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync(Ct);
    }

    [Fact]
    public async Task The_prestop_hook_drains_the_requests_in_flight_while_the_probes_answer()
    {
        _app = Build(static builder => builder.WebHost.UseTestServer());
        await _app.StartAsync(Ct);
        TestServer server = _app.GetTestServer();
        DrainCoordinator coordinator = _app.Services.GetRequiredService<DrainCoordinator>();
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(server, "/readyz")).Response.StatusCode);

        Task<HttpContext> work = SendAsync(server, "/work");
        await _entered.Task;
        Task<HttpContext> redo = SendAsync(server, "/redo");
        await WaitUntil(() => coordinator.InFlight == 2);

        // Anyone else than this host is refused: a drain cannot be undone.
        Assert.Equal(StatusCodes.Status403Forbidden, (await SendAsync(server, "/prestop", IPAddress.Parse("10.0.0.9"), IPAddress.Parse("10.0.0.7"))).Response.StatusCode);
        Assert.False(coordinator.IsDraining);

        Task<HttpContext> prestop = SendAsync(server, "/prestop", IPAddress.Loopback);
        await WaitUntil(() => coordinator.IsRefusing);
        HttpContext readiness = await SendAsync(server, "/readyz");
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, readiness.Response.StatusCode);
        Assert.Contains("the pod is draining", await BodyOf(readiness), StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(server, "/healthz")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await SendAsync(server, "/work")).Response.StatusCode);
        // The work that can be redone is abandoned: 503, the client goes elsewhere.
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (await redo).Response.StatusCode);
        await Task.Delay(20, Ct);
        Assert.False(prestop.IsCompleted);

        _release.SetResult();
        Assert.Equal(StatusCodes.Status200OK, (await work).Response.StatusCode);
        HttpContext drained = await prestop;
        Assert.Equal(StatusCodes.Status200OK, drained.Response.StatusCode);
        Assert.Equal("drained\n", await BodyOf(drained));
    }

    [Fact]
    public async Task The_kubelet_of_a_pod_on_the_host_network_may_drain_it()
    {
        _app = Build(static builder => builder.WebHost.UseTestServer());
        await _app.StartAsync(Ct);

        // On the host's network, the kubelet connects from the address the connection was accepted on.
        HttpContext prestop = await SendAsync(_app.GetTestServer(), "/prestop", IPAddress.Parse("10.0.0.7"), IPAddress.Parse("::ffff:10.0.0.7"));

        Assert.Equal(StatusCodes.Status200OK, prestop.Response.StatusCode);
        Assert.True(_app.Services.GetRequiredService<DrainCoordinator>().IsRefusing);
    }

    [Fact]
    public async Task Sigterm_without_a_hook_starts_the_drain()
    {
        _app = Build(static builder => builder.WebHost.UseTestServer());
        await _app.StartAsync(Ct);
        DrainCoordinator coordinator = _app.Services.GetRequiredService<DrainCoordinator>();

        await _app.StopAsync(Ct);

        await WaitUntil(() => coordinator.IsRefusing);
        Assert.True(coordinator.Abandoned.IsCancellationRequested);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task The_drain_verb_asks_the_operator_of_the_pod_over_the_loopback()
    {
        int port = FreePort();
        _app = Build(builder => builder.WebHost.UseUrls($"http://127.0.0.1:{port}"));
        await _app.StartAsync(Ct);
        WebApplicationBuilder hook = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        hook.Logging.ClearProviders();
        await using WebApplication verb = hook.Build();

        Assert.Equal(0, await verb.RunOperatorAsync(["drain", $"http://127.0.0.1:{port}/prestop"]));
        Assert.True(_app.Services.GetRequiredService<DrainCoordinator>().IsRefusing);

        // Nobody listens: the hook fails, and the kubelet goes on to SIGTERM.
        Assert.Equal(1, await verb.RunOperatorAsync(["drain", $"http://127.0.0.1:{FreePort()}/prestop"]));
    }
}
