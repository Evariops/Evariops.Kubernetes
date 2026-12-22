using Evariops.Kubernetes.Coordination;
using Evariops.Kubernetes.Models;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Coordination;

public sealed class LeadershipTermTests
{
    private static readonly DateTimeOffset Created = new(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_term_is_the_creation_second_then_the_transitions()
    {
        LeadershipTerm term = LeadershipTerm.Of(Created, 42);

        Assert.Equal((Created.ToUnixTimeSeconds() << 20) + 42, term.Value);
        Assert.Equal(Created, term.LeaseCreated);
        Assert.Equal(42, term.Transitions);
    }

    [Fact]
    public void Terms_grow_with_the_transitions_and_a_recreated_lease_starts_above_every_term_before_it()
    {
        LeadershipTerm old = LeadershipTerm.Of(Created, 900_000);
        LeadershipTerm next = LeadershipTerm.Of(Created, 900_001);
        LeadershipTerm recreated = LeadershipTerm.Of(Created.AddSeconds(1), 0);

        Assert.True(old < next);
        Assert.True(next < recreated);
        Assert.True(recreated > old);
        Assert.True(old <= LeadershipTerm.Of(Created, 900_000) && old >= LeadershipTerm.Of(Created, 900_000));
        Assert.NotEqual(old, next);
    }

    [Fact]
    public void A_term_is_read_from_a_lease_as_the_spdk_agents_read_it()
    {
        var lease = new V1Lease
        {
            Metadata = new V1ObjectMeta { CreationTimestamp = Created },
            Spec = new V1LeaseSpec { LeaseTransitions = 7 },
        };

        // spdk-csi's TermOf: (creation seconds << 20) + transitions, one encoding between operator and agents (PLAN A6).
        Assert.Equal((Created.ToUnixTimeSeconds() << 20) + 7, LeadershipTerm.Of(lease).Value);
        Assert.Equal(0, LeadershipTerm.Of(new V1Lease()).Value);
    }

    [Fact]
    public void A_term_travels_as_decimal_digits()
    {
        LeadershipTerm term = LeadershipTerm.Of(Created, 3);

        Assert.True(LeadershipTerm.TryParse(term.ToString(), out LeadershipTerm read));
        Assert.Equal(term, read);
        Assert.Equal(term.ToString(), $"{term}");
        Assert.False(LeadershipTerm.TryParse("-1", out _));
        Assert.False(LeadershipTerm.TryParse(" 1", out _));
        Assert.False(LeadershipTerm.TryParse((string?)null, out _));
    }

    [Fact]
    public void A_receiver_keeps_the_highest_term_and_refuses_an_older_one()
    {
        var guard = new LeadershipTermGuard();

        Assert.Null(guard.Highest);
        Assert.Equal(TermVerdict.Admitted, guard.Judge(null));
        Assert.Equal(TermVerdict.Admitted, guard.Judge(new LeadershipTerm(5)));
        Assert.Equal(TermVerdict.Admitted, guard.Judge(new LeadershipTerm(5)));
        Assert.Equal(TermVerdict.Admitted, guard.Judge(new LeadershipTerm(6)));
        Assert.Equal(TermVerdict.Stale, guard.Judge(new LeadershipTerm(5)));
        Assert.Equal(TermVerdict.Missing, guard.Judge(null));
        Assert.Equal(new LeadershipTerm(6), guard.Highest);
    }

    [Fact]
    public async Task A_receiver_judged_from_many_threads_ends_on_the_highest_term()
    {
        var guard = new LeadershipTermGuard();
        await Task.WhenAll(Enumerable.Range(0, 64).Select(i => Task.Run(() => guard.Judge(new LeadershipTerm(i)), TestContext.Current.CancellationToken)));

        Assert.Equal(new LeadershipTerm(63), guard.Highest);
    }

    [Fact]
    public async Task A_fake_leadership_grants_and_revokes_terms_by_hand()
    {
        var leadership = new FakeLeadership();
        Assert.False(leadership.IsLeader);
        Task waiting = leadership.WaitForLeadershipAsync(TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);

        LeadershipTerm first = leadership.Grant();
        CancellationToken ended = leadership.LeadershipEnded;
        // The wait completes by a continuation, which may run just after Grant returns.
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(leadership.IsLeader);
        Assert.Equal(first, leadership.Term);
        Assert.NotNull(leadership.LeaderSince);

        leadership.Revoke();
        Assert.True(ended.IsCancellationRequested);
        Assert.False(leadership.IsLeader);
        Assert.Null(leadership.Term);
        // As an elector that lost its lease: ended for good, and no loop finds this leadership again.
        Assert.True(leadership.LeadershipEnded.IsCancellationRequested);
        Assert.False(leadership.WaitForLeadershipAsync(TestContext.Current.CancellationToken).IsCompleted);

        LeadershipTerm second = leadership.Grant();
        Assert.False(leadership.LeadershipEnded.IsCancellationRequested);
        Assert.True(second > first);
        Assert.Equal(new LeadershipTerm(40), leadership.Grant(new LeadershipTerm(40)));
        Assert.Equal(new LeadershipTerm(41), leadership.Grant());
    }
}

public sealed class LeaseSilenceTests
{
    [Fact]
    public void A_lease_is_silent_from_its_first_sighting_and_again_from_each_change()
    {
        var time = new ManualTimeProvider();
        var silence = new LeaseSilence(time);

        Assert.Equal(TimeSpan.Zero, silence.Observe("l", "1"));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(10), silence.Observe("l", "1"));
        Assert.False(silence.Expired("l", "1", TimeSpan.FromSeconds(15)));
        Assert.Equal(TimeSpan.Zero, silence.Observe("l", "2"));
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.True(silence.Expired("l", "2", TimeSpan.FromSeconds(15)));
        Assert.Equal(1, silence.Count);
    }

    [Fact]
    public void An_older_read_asks_without_moving_the_measure_back()
    {
        var time = new ManualTimeProvider();
        var silence = new LeaseSilence(time);
        silence.Observe("l", "1");
        time.Advance(TimeSpan.FromSeconds(3));
        silence.Observe("l", "2");
        time.Advance(TimeSpan.FromSeconds(4));

        Assert.Null(silence.SilenceAt("l", "1"));
        Assert.Equal(TimeSpan.FromSeconds(4), silence.SilenceAt("l", "2"));
        Assert.Equal(TimeSpan.FromSeconds(4), silence.Observe("l", "2"));

        silence.Forget("l");
        Assert.Null(silence.SilenceAt("l", "2"));
        Assert.Equal(0, silence.Count);
    }
}
