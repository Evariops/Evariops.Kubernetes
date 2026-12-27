using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>The status writer against the fake API server (PLAN L4).</summary>
public sealed class StatusWriterTests : IDisposable
{
    private const string Ns = "shop";
    private readonly ManualTimeProvider _time = new();
    private readonly FakeApiServer _server;
    private readonly KubernetesApi _api;

    public StatusWriterTests()
    {
        _server = new FakeApiServer(_time);
        _server.Register<Gadget>();
        _api = _server.CreateClient(o => o with { ReadRetries = 0 });
    }

    public void Dispose()
    {
        _api.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int StatusWrites() => _server.Writes.Count(w => w.Subresource == "status");

    private async Task<Gadget> CreateAsync() => await _api.CreateAsync(Gadget.Of(Ns, "a"), cancellationToken: Ct);

    private static Gadget With(Gadget read, string phase, Action<GadgetStatus>? more = null)
    {
        Gadget copy = read.DeepCopy();
        copy.Status ??= new GadgetStatus();
        copy.Status.Phase = phase;
        more?.Invoke(copy.Status);
        return copy;
    }

    [Fact]
    public async Task A_new_status_is_written_and_the_same_one_is_not_sent_again()
    {
        var writer = new StatusWriter<Gadget>(_api);
        Gadget read = await CreateAsync();

        StatusWriteResult<Gadget> first = await writer.WriteAsync(read, With(read, "Running"), Ct);
        Assert.Equal(StatusWrite.Written, first.Outcome);
        Assert.Equal("Running", _server.Get<Gadget>(Ns, "a")!.Status!.Phase);

        // A pass that read the cache before its own write landed: same status, nothing sent.
        StatusWriteResult<Gadget> again = await writer.WriteAsync(read, With(read, "Running"), Ct);
        Assert.Equal(StatusWrite.Skipped, again.Outcome);
        Assert.Equal(1, StatusWrites());

        // A status equal to the stored one is not sent either, even from a new writer.
        Assert.Equal(StatusWrite.Skipped, (await new StatusWriter<Gadget>(_api).WriteAsync(first.Resource, With(first.Resource, "Running"), Ct)).Outcome);
        Assert.Equal(1, StatusWrites());
    }

    // The writer remembered what it had written, not that it was no longer there: a status changed by hand stayed so.
    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task A_status_another_changed_is_written_again(string? fieldManager)
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = fieldManager });
        Gadget read = await CreateAsync();
        await writer.WriteAsync(read, With(read, "Running"), Ct);
        Gadget theirs = _server.Get<Gadget>(Ns, "a")!;
        theirs.Status!.Phase = "Edited";
        await _api.ReplaceStatusAsync(theirs, cancellationToken: Ct);

        Gadget next = _server.Get<Gadget>(Ns, "a")!;
        Assert.Equal(StatusWrite.Written, (await writer.WriteAsync(next, With(next, "Running"), Ct)).Outcome);
        Assert.Equal("Running", _server.Get<Gadget>(Ns, "a")!.Status!.Phase);
    }

    [Fact]
    public async Task A_change_outside_the_status_does_not_make_a_write()
    {
        var writer = new StatusWriter<Gadget>(_api);
        Gadget read = await CreateAsync();
        await writer.WriteAsync(read, With(read, "Running"), Ct);
        for (int i = 0; i < 3; i++)
        {
            Gadget stored = _server.Get<Gadget>(Ns, "a")!;
            stored.Metadata!.Annotations = new() { ["note"] = i.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            stored = await _api.ReplaceAsync(stored, cancellationToken: Ct);
            Assert.Equal(StatusWrite.Skipped, (await writer.WriteAsync(stored, With(stored, "Running"), Ct)).Outcome);
        }
        Assert.Equal(1, StatusWrites());
    }

    // The cache still holds the first status when the pass wants it back: equal to what was read, it is not what is stored.
    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task A_cache_behind_the_last_write_does_not_hide_a_status_to_write(string? fieldManager)
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = fieldManager });
        Gadget read = await CreateAsync();
        Gadget first = (await writer.WriteAsync(read, With(read, "Running"), Ct)).Resource;
        await writer.WriteAsync(first, With(first, "Degraded"), Ct);

        Assert.Equal(StatusWrite.Written, (await writer.WriteAsync(first, With(first, "Running"), Ct)).Outcome);
        Assert.Equal("Running", _server.Get<Gadget>(Ns, "a")!.Status!.Phase);
    }

    // The status was lost without a word: nothing told it from the one read.
    [Fact]
    public async Task A_status_written_in_the_instance_read_is_refused()
    {
        var writer = new StatusWriter<Gadget>(_api);
        Gadget read = await CreateAsync();
        read.Status = new GadgetStatus { Phase = "Running" };

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(async () => await writer.WriteAsync(read, read, Ct));
        Assert.Contains("DeepCopy", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_copy_shares_nothing_with_the_original()
    {
        Gadget read = await CreateAsync();
        read.Metadata!.Labels = new() { ["a"] = "1" };
        Gadget copy = read.DeepCopy();
        copy.Metadata!.Labels!["a"] = "2";
        copy.Spec!.Size = 9;
        Assert.Equal(("1", 1), (read.Metadata.Labels["a"], read.Spec!.Size));
        Assert.Equal((read.Metadata.Uid, read.Metadata.ResourceVersion), (copy.Metadata.Uid, copy.Metadata.ResourceVersion));
    }

    [Fact]
    public void Two_statuses_whose_names_and_texts_run_into_each_other_hash_apart()
    {
        var writer = new StatusWriter<Gadget>(_api);
        Assert.NotEqual(writer.StatusHash("""{"status":{"a":"b:\""}}"""u8), writer.StatusHash("""{"status":{"a":"b","":""}}"""u8));
    }

    [Fact]
    public async Task A_member_excluded_from_the_hash_does_not_make_a_write()
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { ExcludedFromHash = ["lastTransitionTime"] });
        Gadget read = await CreateAsync();
        Gadget written = (await writer.WriteAsync(read, With(read, "Running", s => s.Conditions =
            [new V1Condition { Type = "Ready", Status = "True", Reason = "Up", LastTransitionTime = _time.GetUtcNow() }]), Ct)).Resource;

        _time.Advance(TimeSpan.FromMinutes(1));
        StatusWriteResult<Gadget> moved = await writer.WriteAsync(written, With(written, "Running", s => s.Conditions![0].LastTransitionTime = _time.GetUtcNow()), Ct);

        Assert.Equal(StatusWrite.Skipped, moved.Outcome);
        Assert.Equal(1, StatusWrites());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task A_conflict_from_a_change_outside_the_status_is_written_over_when_the_status_is_still_ours(string? fieldManager)
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = fieldManager });
        Gadget read = await CreateAsync();
        Gadget ours = (await writer.WriteAsync(read, With(read, "Starting"), Ct)).Resource;
        // An annotation moves the version under the next pass.
        Gadget annotated = _server.Get<Gadget>(Ns, "a")!;
        annotated.Metadata!.Annotations = new() { ["note"] = "x" };
        await _api.ReplaceAsync(annotated, cancellationToken: Ct);

        StatusWriteResult<Gadget> result = await writer.WriteAsync(ours, With(ours, "Running"), Ct);

        Assert.Equal(StatusWrite.Written, result.Outcome);
        Gadget stored = _server.Get<Gadget>(Ns, "a")!;
        Assert.Equal("Running", stored.Status!.Phase);
        Assert.Equal("x", stored.Metadata!.Annotations!["note"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task A_conflict_from_another_status_writer_is_reported(string? fieldManager)
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = fieldManager });
        Gadget read = await CreateAsync();
        Gadget ours = (await writer.WriteAsync(read, With(read, "Starting"), Ct)).Resource;
        Gadget theirs = _server.Get<Gadget>(Ns, "a")!;
        theirs.Status!.Phase = "Degraded";
        await _api.ReplaceStatusAsync(theirs, cancellationToken: Ct);

        StatusWriteResult<Gadget> result = await writer.WriteAsync(ours, With(ours, "Running"), Ct);

        Assert.Equal(StatusWrite.Conflict, result.Outcome);
        Assert.Equal("Degraded", result.Resource.Status!.Phase);
        Assert.Equal("Degraded", _server.Get<Gadget>(Ns, "a")!.Status!.Phase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task Another_writers_section_is_never_written(string? fieldManager)
    {
        await CreateAsync();
        Gadget agent = _server.Get<Gadget>(Ns, "a")!;
        agent.Status = new GadgetStatus { Conditions = [new V1Condition { Type = "Probed", Status = "True", Reason = "Agent" }] };
        agent = await _api.ReplaceStatusAsync(agent, cancellationToken: Ct);
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { OthersFields = ["conditions"], FieldManager = fieldManager });

        // The controller's copy holds a stale view of the agent's section: written, it would undo the agent's.
        StatusWriteResult<Gadget> result = await writer.WriteAsync(agent, With(agent, "Running",
            s => s.Conditions = [new V1Condition { Type = "Probed", Status = "False", Reason = "Stale" }]), Ct);

        Assert.Equal(StatusWrite.Written, result.Outcome);
        Gadget stored = _server.Get<Gadget>(Ns, "a")!;
        Assert.Equal("Running", stored.Status!.Phase);
        Assert.Equal("Agent", Assert.Single(stored.Status.Conditions!).Reason);
    }

    [Fact]
    public async Task The_other_writers_section_moving_is_not_a_conflict()
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { OthersFields = ["conditions"] });
        Gadget read = await CreateAsync();
        Gadget ours = (await writer.WriteAsync(read, With(read, "Starting"), Ct)).Resource;
        Gadget agent = _server.Get<Gadget>(Ns, "a")!;
        agent.Status!.Conditions = [new V1Condition { Type = "Probed", Status = "True", Reason = "Agent" }];
        await _api.ReplaceStatusAsync(agent, cancellationToken: Ct);

        StatusWriteResult<Gadget> result = await writer.WriteAsync(ours, With(ours, "Running"), Ct);

        Assert.Equal(StatusWrite.Written, result.Outcome);
        Gadget stored = _server.Get<Gadget>(Ns, "a")!;
        Assert.Equal("Running", stored.Status!.Phase);
        Assert.Equal("Agent", Assert.Single(stored.Status.Conditions!).Reason);
    }

    [Fact]
    public async Task Server_side_apply_writes_the_status_under_the_field_manager()
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = "gadgets" });
        Gadget read = await CreateAsync();

        StatusWriteResult<Gadget> result = await writer.WriteAsync(read, With(read, "Running"), Ct);

        Assert.Equal(StatusWrite.Written, result.Outcome);
        FakeWrite write = Assert.Single(_server.Writes, w => w.Subresource == "status");
        Assert.Equal(("apply", "gadgets"), (write.Verb, write.FieldManager));
        Assert.Equal("Running", _server.Get<Gadget>(Ns, "a")!.Status!.Phase);
        Assert.Equal(StatusWrite.Skipped, (await writer.WriteAsync(read, With(read, "Running"), Ct)).Outcome);
    }

    [Fact]
    public async Task A_field_another_manager_owns_is_a_conflict_with_server_side_apply()
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = "gadgets", Force = false });
        Gadget read = await CreateAsync();
        _server.Inject(FakeFault.Respond(System.Net.HttpStatusCode.Conflict, "PATCH", "gadgets"));

        StatusWriteResult<Gadget> result = await writer.WriteAsync(read, With(read, "Running"), Ct);

        Assert.Equal(StatusWrite.Conflict, result.Outcome);
        Assert.Null(_server.Get<Gadget>(Ns, "a")!.Status?.Phase);
        // Not remembered as written: the next pass writes it.
        Assert.Equal(StatusWrite.Written, (await writer.WriteAsync(read, With(read, "Running"), Ct)).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gadgets")]
    public async Task A_resource_recreated_under_its_name_is_not_taken_for_the_one_written(string? fieldManager)
    {
        var writer = new StatusWriter<Gadget>(_api, new StatusWriterOptions { FieldManager = fieldManager });
        Gadget read = await CreateAsync();
        Gadget first = (await writer.WriteAsync(read, With(read, "Running"), Ct)).Resource;
        await _api.DeleteAsync<Gadget>(Ns, "a", cancellationToken: Ct);
        Gadget again = await CreateAsync();

        // A pass that computed the old one's status: refused by the version, the new one untouched.
        Assert.Equal(StatusWrite.Conflict, (await writer.WriteAsync(first, With(first, "Stale"), Ct)).Outcome);
        Assert.Null(_server.Get<Gadget>(Ns, "a")!.Status?.Phase);

        Assert.Equal(StatusWrite.Written, (await writer.WriteAsync(again, With(again, "Running"), Ct)).Outcome);
        writer.Forget(new ResourceKey(Ns, "a"));
        Gadget stored = _server.Get<Gadget>(Ns, "a")!;
        Assert.Equal(StatusWrite.Skipped, (await writer.WriteAsync(stored, With(stored, "Running"), Ct)).Outcome);
    }

    [Fact]
    public void A_condition_moves_its_transition_time_only_when_its_status_changes()
    {
        var conditions = new List<V1Condition>();
        DateTimeOffset start = _time.GetUtcNow();

        Assert.True(Conditions.Set(conditions, "Ready", Conditions.False, "Starting", "starting", 1, start));
        Assert.False(Conditions.Set(conditions, "Ready", Conditions.False, "Starting", "starting", 1, start.AddMinutes(1)));
        Assert.True(Conditions.Set(conditions, "Ready", Conditions.False, "Waiting", "waiting", 2, start.AddMinutes(2)));
        Assert.Equal(start, conditions[0].LastTransitionTime!.Value.Value);
        Assert.True(Conditions.Set(conditions, "Ready", Conditions.True, "Up", null, 2, start.AddMinutes(3)));
        Assert.Equal(start.AddMinutes(3), conditions[0].LastTransitionTime!.Value.Value);
        Assert.True(Conditions.IsTrue(conditions, "Ready"));
        Assert.Equal(2, conditions[0].ObservedGeneration);
        Assert.True(Conditions.Remove(conditions, "Ready"));
        Assert.Empty(conditions);
    }
}
