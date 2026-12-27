using Evariops.Kubernetes.Operators;
using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>
/// An action that keeps failing the same way stops being retried at pass speed (PLAN L5). Carried over from spdk-csi's
/// FutileActionBreakerTests, with the incidents that motivated each case.
/// <para>
/// A nexus re-creation ran against a live writer for an hour, failing identically every pass.
/// The per-node circuit breaker could not see it: the node was answering perfectly well, because
/// a refusal IS an answer. Only the caller knows that this action, against this target, is going
/// nowhere.
/// </para>
/// <para>
/// On the bench, the blind spot of the failure-only grille: a DetachMember was
/// Applied ×308 in 7 minutes against a phantom member (the data plane flattens an idempotent
/// re-delete to success), so RecordFailure never fired and the breaker never engaged. An Applied
/// streak on the same action×target is itself the proof of no-effect: the decider only
/// re-decides an identical action because the observed facts did not change.
/// </para>
/// </summary>
public sealed class FutileActionBreakerTests
{
    private const string Key = "AttachFull|vol-1/node-a";

    /// <summary>A-RT-2: one entry per action×target, never removed — the table grew with every
    /// target the cluster ever had. A pair neither cooling nor touched for an hour is forgotten;
    /// a cooling one is kept.</summary>
    [Fact]
    public void A_step_back_of_the_wall_clock_does_not_stretch_a_cooldown()
    {
        var time = new ManualTimeProvider();
        var clock = new SteppedClock(time);
        var breaker = new FutileActionBreaker(clock);
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);
        Assert.True(breaker.IsCoolingDown(Key));

        clock.StepWall(TimeSpan.FromHours(-1));
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void AQuietPair_IsForgotten_ACoolingOneIsNot()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        breaker.RecordFailure("Detach|vol-gone/node-a");

        time.Advance(TimeSpan.FromMinutes(65));
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);

        Assert.True(breaker.IsCoolingDown(Key));
        Assert.Equal(1, breaker.Tracked);
    }

    [Fact]
    public void OccasionalFailuresNeverBrake()
    {
        // Retries exist for a reason. Braking on the first failure would turn a transient blip
        // into a delayed repair.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        breaker.RecordFailure(Key);
        breaker.RecordFailure(Key);

        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void RepeatedIdenticalFailures_Brake()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);

        Assert.True(breaker.IsCoolingDown(Key));
    }

    /// <summary>N78: the end of a brake is the moment its next probe may go through, and a caller
    /// schedules its re-look from it — so it must be readable, and read nothing outside a brake.</summary>
    [Fact]
    public void TheRemainingCooldown_IsReadable_AndNullOutsideABrake()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        breaker.RecordFailure(Key, maxCooldown: TimeSpan.FromSeconds(15));
        Assert.Null(breaker.CooldownRemaining(Key));

        for (var i = 1; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key, maxCooldown: TimeSpan.FromSeconds(15));
        Assert.Equal(TimeSpan.FromSeconds(15), breaker.CooldownRemaining(Key));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(5), breaker.CooldownRemaining(Key));

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(breaker.CooldownRemaining(Key));
        Assert.Null(breaker.CooldownRemaining("AttachFull|never-seen/node-a"));
    }

    [Fact]
    public void AnAppliedClearsTheFailureGrudge()
    {
        // The pair is healthy again: the next failure starts from zero, not from a grudge.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);

        breaker.RecordApplied(Key);

        Assert.False(breaker.IsCoolingDown(Key));
        breaker.RecordFailure(Key);
        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void CooldownExpires_AndLetsExactlyOneProbeThrough()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);
        Assert.True(breaker.IsCoolingDown(Key));

        time.Advance(TimeSpan.FromMinutes(1));

        // The world may have changed — a permanently futile action costs one attempt per
        // cooldown instead of one per pass, which is the entire point.
        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void BackoffGrows_SoAPermanentlyFutileActionCostsLessOverTime()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(breaker.IsCoolingDown(Key)); // probe allowed
        breaker.RecordFailure(Key);               // and it failed again

        Assert.True(breaker.IsCoolingDown(Key));
        time.Advance(TimeSpan.FromSeconds(45));
        Assert.True(breaker.IsCoolingDown(Key)); // the second cooldown is longer than the first
    }

    /// <summary>N70 — turing, 2026-10-01: the attaches of a member whose path was silenced failed
    /// for 90 s and climbed the ladder to 60 s; the path came back at 15:31:58 and the next attempt
    /// came at 15:33:11, 73 s of redundancy lost to the brake. Nothing the control plane observes
    /// says a path is back, so the cooldown of an action that restores redundancy stays short.</summary>
    [Fact]
    public void ACappedCooldown_NeverClimbsPastItsCap()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        var cap = TimeSpan.FromSeconds(15);

        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key, "EIO", cap);
        for (var probe = 0; probe < 5; probe++)
        {
            Assert.True(breaker.IsCoolingDown(Key));
            time.Advance(cap);
            Assert.False(breaker.IsCoolingDown(Key)); // each probe comes within the cap
            breaker.RecordFailure(Key, "EIO", cap);
        }
    }

    [Fact]
    public void DifferentTargetsBrakeIndependently()
    {
        // Two volumes failing the same way are two problems, not one.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        var other = FutileActionBreaker.KeyFor("AttachFull", "vol-2/node-a");

        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++) breaker.RecordFailure(Key);

        Assert.True(breaker.IsCoolingDown(Key));
        Assert.False(breaker.IsCoolingDown(other));
    }

    // ── Applied without effect ─────────────────────────────────────────────────────────

    [Fact]
    public void AnAppliedStreak_Brakes()
    {
        // ×308 DetachMember Applied in 7 minutes, nothing moving: the streak IS the failure.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.AppliedThreshold; i++)
        {
            Assert.False(breaker.IsCoolingDown(Key)); // pass-speed dispatch, ~1s apart
            breaker.RecordApplied(Key);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void AFewRepeatedApplied_NeverBrake()
    {
        // Observation lag is legitimate: the facts read this pass may predate the previous
        // Applied. A repeat or two must not be punished.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.AppliedThreshold - 1; i++)
        {
            breaker.RecordApplied(Key);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void AppliedInSeparateEpisodes_NeverBrake()
    {
        // The same volume/node pair legitimately re-attaches across distinct incidents. Two
        // Applied far apart are two convergence episodes, not a loop — the streak restarts.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.AppliedThreshold * 2; i++)
        {
            breaker.RecordApplied(Key);
            time.Advance(TimeSpan.FromMinutes(11)); // beyond the repeat window
        }

        Assert.False(breaker.IsCoolingDown(Key));
    }

    [Fact]
    public void AppliedNoEffectBackoffGrows_AcrossProbes()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.AppliedThreshold; i++)
        {
            breaker.RecordApplied(Key);
            time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.True(breaker.IsCoolingDown(Key));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.False(breaker.IsCoolingDown(Key)); // probe allowed
        breaker.RecordApplied(Key);               // still no effect: dispatched identically again

        Assert.True(breaker.IsCoolingDown(Key));  // re-engages IMMEDIATELY, not after 8 more
        time.Advance(TimeSpan.FromSeconds(45));
        Assert.True(breaker.IsCoolingDown(Key));  // and the second cooldown is longer
    }

    [Fact]
    public void AFailureBreaksTheAppliedStreak()
    {
        // A modeled failure means the world answered differently — "the same success over and
        // over" is no longer the story, so the no-effect count restarts.
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);

        for (var i = 0; i < FutileActionBreaker.AppliedThreshold - 1; i++)
        {
            breaker.RecordApplied(Key);
            time.Advance(TimeSpan.FromSeconds(1));
        }
        breaker.RecordFailure(Key);
        breaker.RecordApplied(Key);

        Assert.False(breaker.IsCoolingDown(Key));
    }

    /// <summary>N107: three attaches failed against a target whose SPDK was restarting, and the
    /// pair cooled 15 s; the new process served ~1 s later, and the attach waited out the brake. What
    /// failed against one process says nothing of the next: a history recorded against another is
    /// forgotten, and the first failure against the new one starts a ladder of its own.</summary>
    [Fact]
    public void AHistoryRecordedAgainstAnotherProcessOfTheTarget_IsForgotten()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++)
            breaker.RecordFailure(Key, "SPDK -5", TimeSpan.FromSeconds(15), incarnation: "spdk-a");

        Assert.True(breaker.IsCoolingDown(Key, "spdk-a"));
        Assert.False(breaker.IsCoolingDown(Key, "spdk-b"));

        breaker.RecordFailure(Key, "SPDK -5", TimeSpan.FromSeconds(15), incarnation: "spdk-b");
        Assert.False(breaker.IsCoolingDown(Key, "spdk-b"));
    }

    /// <summary>A caller that does not know the target's process keeps the history as it is: an
    /// unknown process is not another one.</summary>
    [Fact]
    public void AnUnknownProcess_KeepsTheHistory()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        for (var i = 0; i < FutileActionBreaker.FailureThreshold; i++)
            breaker.RecordFailure(Key, "SPDK -5", incarnation: "spdk-a");

        Assert.True(breaker.IsCoolingDown(Key));
        Assert.True(breaker.IsCoolingDown(Key, null));
    }

    /// <summary>An Applied streak is a history too: one recorded against the previous process does
    /// not carry over to the next.</summary>
    [Fact]
    public void AnAppliedStreakAgainstAnotherProcess_StartsOver()
    {
        var time = new ManualTimeProvider();
        var breaker = new FutileActionBreaker(time);
        for (var i = 0; i < FutileActionBreaker.AppliedThreshold - 1; i++)
            breaker.RecordApplied(Key, "spdk-a");

        breaker.RecordApplied(Key, "spdk-b");

        Assert.False(breaker.IsCoolingDown(Key, "spdk-b"));
    }
}
