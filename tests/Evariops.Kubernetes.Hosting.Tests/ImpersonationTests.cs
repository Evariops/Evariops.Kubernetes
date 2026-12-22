using System.Net;
using System.Security.Claims;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Evariops.Kubernetes.Hosting.Tests;

/// <summary>A client per request, acting as the request's user (PLAN L7).</summary>
public sealed class ImpersonationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers 404 to everything: no object, but the call went through.</summary>
    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }

    [Fact]
    public async Task A_request_acts_as_the_identity_its_user_maps_to_and_the_client_ends_with_it()
    {
        using var handler = new NotFound();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = ["--hostBuilder:reloadConfigOnChange=false"] });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(KubernetesApi.Connect(new KubernetesApiOptions { Server = new Uri("https://api.invalid"), Handler = handler, RateLimit = null }));
        // One fixed identity per role, never the person's own name.
        builder.Services.AddKubernetesImpersonation(static user => user.IsInRole("operator") ? new Impersonation("console:operator", ["acme:operators"]) : null);
        await using WebApplication app = builder.Build();
        app.Use(static (context, next) =>
        {
            string role = context.Request.Headers["X-Role"].ToString();
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, role)], "test"));
            return next(context);
        });
        KubernetesApi? seen = null;
        app.MapGet("/who", context =>
        {
            KubernetesApi? api = context.KubernetesAsUser();
            if (api is null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            Assert.Same(api, context.KubernetesAsUser());
            seen = api;
            return context.Response.WriteAsync(api.Options.Impersonate!.User + " " + api.Options.Impersonate.Groups![0]);
        });
        await app.StartAsync(Ct);
        using HttpClient client = app.GetTestClient();

        using (var request = new HttpRequestMessage(HttpMethod.Get, "/who") { Headers = { { "X-Role", "operator" } } })
        using (HttpResponseMessage response = await client.SendAsync(request, Ct))
        {
            Assert.Equal("console:operator acme:operators", await response.Content.ReadAsStringAsync(Ct));
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/who") { Headers = { { "X-Role", "viewer" } } })
        using (HttpResponseMessage response = await client.SendAsync(request, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        // The request's client ended with it; the application's goes on.
        bool disposed = false;
        for (int i = 0; i < 100 && !disposed; i++)
        {
            try
            {
                await seen!.GetAsync<V1ConfigMap>("default", "a", Ct);
                await Task.Delay(10, Ct);
            }
            catch (ObjectDisposedException)
            {
                disposed = true;
            }
        }
        Assert.True(disposed);
        Assert.Null(await app.Services.GetRequiredService<KubernetesApi>().GetAsync<V1ConfigMap>("default", "a", Ct));
    }
}
