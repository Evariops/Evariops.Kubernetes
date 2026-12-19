using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Evariops.Kubernetes.Authentication;
using Evariops.Kubernetes.Diagnostics;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Client.Tests.Diagnostics;

/// <summary>Spans and metrics are process-wide: these tests run alone.</summary>
[CollectionDefinition(nameof(Telemetry), DisableParallelization = true)]
public sealed class Telemetry;

[Collection(nameof(Telemetry))]
public sealed class TelemetryTests : IDisposable
{
    private readonly ManualTimeProvider _clock = new() { AutoAdvance = true };
    private readonly FakeApiServer _server;
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> _measurements = new();
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters;

    public TelemetryTests()
    {
        _server = new FakeApiServer(_clock);
        _activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == KubernetesTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue,
        };
        ActivitySource.AddActivityListener(_activities);
        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == KubernetesTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _meters.Start();
    }

    public void Dispose()
    {
        _activities.Dispose();
        _meters.Dispose();
        _server.Dispose();
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            copy[tag.Key] = tag.Value;
        }
        _measurements.Enqueue((instrument.Name, value, copy));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private KubernetesApi Client(IKubernetesLog? log = null, IAccessTokenSource? token = null, ClientRateLimit? rateLimit = null)
        => _server.CreateClient(o => o with
        {
            RequestTimeout = Timeout.InfiniteTimeSpan,
            Log = log ?? NullKubernetesLog.Instance,
            Token = token,
            RateLimit = rateLimit,
        });

    [Fact]
    public async Task A_call_is_one_span_named_after_its_verb_and_resource()
    {
        using KubernetesApi api = Client();
        _server.Seed(new V1Pod { Metadata = new V1ObjectMeta { Name = "p", Namespace = "default" } });
        _server.Inject(FakeFault.Respond(HttpStatusCode.ServiceUnavailable, "GET"));
        await api.GetAsync<V1Pod>("default", "p", Ct);
        await api.PatchStatusAsync<V1Pod>("default", "p", KubernetesPatch.FromJson(PatchType.Merge, """{"status":{"phase":"Running"}}"""), cancellationToken: Ct);
        await api.GetAsync<V1Pod>("default", "missing", Ct);

        Activity[] spans = [.. _spans];
        Assert.Equal(["k8s get pods", "k8s patch pods/status", "k8s get pods"], spans.Select(s => s.DisplayName));
        Assert.All(spans, s => Assert.Equal(ActivityKind.Client, s.Kind));
        Assert.Equal(1, spans[0].GetTagItem("k8s.retries"));
        Assert.Equal(200, spans[0].GetTagItem("http.response.status_code"));
        Assert.Equal("pods/status", spans[1].GetTagItem("k8s.resource"));
        Assert.Equal("PATCH", spans[1].GetTagItem("http.request.method"));
        Assert.Equal(ActivityStatusCode.Error, spans[2].Status);
        Assert.Equal("404", spans[2].GetTagItem("error.type"));
    }

    [Fact]
    public async Task A_failed_call_is_an_error_span_with_its_exception_type()
    {
        using KubernetesApi api = _server.CreateClient(o => o with { RequestTimeout = TimeSpan.FromSeconds(1), ReadRetries = 0 });
        _server.Inject(FakeFault.Hang("GET"));
        await Assert.ThrowsAsync<TimeoutException>(async () => await api.GetAsync<V1Pod>("default", "p", Ct));
        Activity span = Assert.Single(_spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(typeof(TimeoutException).FullName, span.GetTagItem("error.type"));
    }

    [Fact]
    public async Task Requests_retries_and_limiter_waits_are_measured()
    {
        using KubernetesApi api = Client(rateLimit: new ClientRateLimit(1, 1));
        _server.Inject(FakeFault.Respond(HttpStatusCode.InternalServerError, "GET"));
        await api.GetAsync<V1Pod>("default", "a", Ct); // 500, retried, 404
        await api.GetAsync<V1Pod>("default", "b", Ct); // waits a second for a token

        var durations = _measurements.Where(m => m.Instrument == "k8s.client.request.duration").ToList();
        Assert.Equal([500, 404, 404], durations.Select(m => m.Tags["http.response.status_code"]));
        Assert.All(durations, m => Assert.Equal("pods", m.Tags["k8s.resource"]));
        Assert.All(durations, m => Assert.Equal("GET", m.Tags["http.request.method"]));
        Assert.Single(_measurements, m => m.Instrument == "k8s.client.request.retries");
        var waits = _measurements.Where(m => m.Instrument == "k8s.client.rate_limiter.duration").Select(m => m.Value).ToList();
        Assert.Equal(3, waits.Count);
        Assert.Contains(waits, w => w >= 0.99);
    }

    [Fact]
    public async Task No_secret_reaches_a_log_a_span_or_an_exception()
    {
        var log = new CapturingLog();
        using KubernetesApi api = Client(log, new StaticTokenSource("tok-SECRET-0"));
        var secret = new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = "s", Namespace = "default" },
            StringData = new Dictionary<string, string> { ["password"] = "pw-SECRET-1" },
            Data = new Dictionary<string, byte[]> { ["key"] = Encoding.UTF8.GetBytes("key-SECRET-2") },
        };
        var errors = new List<Exception>();

        _server.Inject(FakeFault.Respond(HttpStatusCode.Unauthorized, "POST"));
        _server.Inject(FakeFault.Respond((HttpStatusCode)429, "POST", retryAfter: TimeSpan.FromSeconds(1)));
        await api.CreateAsync(secret, cancellationToken: Ct);
        _server.Inject(FakeFault.Respond(HttpStatusCode.InternalServerError, "GET"));
        await api.GetAsync<V1Secret>("default", "s", Ct);
        try
        {
            await api.CreateAsync(secret, cancellationToken: Ct);
        }
        catch (KubernetesApiException exception)
        {
            errors.Add(exception);
        }
        try
        {
            await api.PatchAsync<V1Secret>("default", "s", KubernetesPatch.FromJson(PatchType.Merge, """{"stringData":{"password":"pw-SECRET-3"},"metadata":{"annotations":{"~bad":"x"}}}"""), cancellationToken: Ct);
        }
        catch (KubernetesApiException exception)
        {
            errors.Add(exception);
        }

        Assert.Equal(2, errors.Count);
        Assert.NotEmpty(log.Messages);
        var everything = new List<string>();
        everything.AddRange(log.Messages);
        foreach (Activity span in _spans)
        {
            everything.Add(span.DisplayName);
            everything.Add(span.StatusDescription ?? "");
            foreach (KeyValuePair<string, object?> tag in span.TagObjects)
            {
                everything.Add(tag.Key + "=" + tag.Value);
            }
        }
        foreach (var measurement in _measurements)
        {
            foreach (KeyValuePair<string, object?> tag in measurement.Tags)
            {
                everything.Add(tag.Key + "=" + tag.Value);
            }
        }
        foreach (Exception error in errors)
        {
            everything.Add(error.ToString());
        }
        string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("key-SECRET-2"));
        Assert.All(everything, text =>
        {
            Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
            Assert.DoesNotContain(base64, text, StringComparison.Ordinal);
        });
    }

    private sealed class CapturingLog : IKubernetesLog
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public bool IsEnabled(KubernetesLogLevel level) => true;

        public void Write(KubernetesLogLevel level, string category, string message, Exception? exception)
            => Messages.Enqueue($"{level} {category} {message} {exception}");
    }
}
