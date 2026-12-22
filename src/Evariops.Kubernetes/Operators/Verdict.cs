namespace Evariops.Kubernetes.Operators;

/// <summary>
/// What a decision says (PLAN L5): one action, or nothing, with the blocker that says why and what lifts it. The blocker
/// is the application's type: an enumeration of its domain, a record, anything that compares by value. A struct: a
/// decision that does nothing allocates nothing when its blocker does not.
/// </summary>
/// <remarks>
/// Two verdicts are equal when they say the same: the same action, or the same blocker and detail. Their
/// <see cref="RequeueAfter"/> is not compared: only a change of what is said is a transition of the key.
/// </remarks>
/// <typeparam name="TAction">The actions.</typeparam>
/// <typeparam name="TBlocker">The reasons to do nothing.</typeparam>
public readonly struct Verdict<TAction, TBlocker> : IEquatable<Verdict<TAction, TBlocker>>
{
    private Verdict(bool act, TAction? action, TBlocker? blocker, string? detail, TimeSpan? requeueAfter)
    {
        IsAct = act;
        Action = action;
        Blocker = blocker;
        Detail = detail;
        RequeueAfter = requeueAfter;
    }

    /// <summary>Whether the verdict is an action.</summary>
    public bool IsAct { get; }

    /// <summary>The action; set when <see cref="IsAct"/>.</summary>
    public TAction? Action { get; }

    /// <summary>Why nothing is done; set when not <see cref="IsAct"/>.</summary>
    public TBlocker? Blocker { get; }

    /// <summary>What the blocker waits for, in words: the volume, the node, the rank. <see langword="null"/> for none.</summary>
    public string? Detail { get; }

    /// <summary>When to look again although nothing woke the key: a blocker lifted by time, an action to check.</summary>
    public TimeSpan? RequeueAfter { get; }

    /// <summary>One action.</summary>
    /// <param name="action">The action.</param>
    /// <param name="requeueAfter">When to look again, to see its effect; the edges that it causes otherwise.</param>
    /// <returns>The verdict.</returns>
    public static Verdict<TAction, TBlocker> Act(TAction action, TimeSpan? requeueAfter = null) => new(true, action, default, null, requeueAfter);

    /// <summary>Nothing to do.</summary>
    /// <param name="blocker">Why.</param>
    /// <param name="detail">What it waits for, in words.</param>
    /// <param name="requeueAfter">When to look again: a blocker that time lifts.</param>
    /// <returns>The verdict.</returns>
    public static Verdict<TAction, TBlocker> NoOp(TBlocker blocker, string? detail = null, TimeSpan? requeueAfter = null) => new(false, default, blocker, detail, requeueAfter);

    /// <inheritdoc/>
    public bool Equals(Verdict<TAction, TBlocker> other)
        => IsAct == other.IsAct
            && (IsAct
                ? EqualityComparer<TAction>.Default.Equals(Action, other.Action)
                : EqualityComparer<TBlocker>.Default.Equals(Blocker, other.Blocker) && string.Equals(Detail, other.Detail, StringComparison.Ordinal));

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is Verdict<TAction, TBlocker> other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => IsAct ? HashCode.Combine(true, Action) : HashCode.Combine(false, Blocker, Detail);

    /// <summary><c>Act(…)</c>, <c>NoOp(blocker)</c> or <c>NoOp(blocker: detail)</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString()
        => IsAct ? $"Act({Action})" : Detail is null ? $"NoOp({Blocker})" : $"NoOp({Blocker}: {Detail})";

    /// <summary>Whether two verdicts say the same.</summary>
    /// <param name="left">A verdict.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool operator ==(Verdict<TAction, TBlocker> left, Verdict<TAction, TBlocker> right) => left.Equals(right);

    /// <summary>Whether two verdicts differ.</summary>
    /// <param name="left">A verdict.</param>
    /// <param name="right">Another.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(Verdict<TAction, TBlocker> left, Verdict<TAction, TBlocker> right) => !left.Equals(right);
}

/// <summary>What an action did.</summary>
public enum ActionResult
{
    /// <summary>It was done.</summary>
    Applied,

    /// <summary>It was refused as stale: a fence, a precondition on a version, a term that ended. The next pass sees.</summary>
    RefusedStale,

    /// <summary>It failed, in a way the application models: no exception, the next pass sees.</summary>
    Failed,
}

/// <summary>Why a pass ran: the passes are counted by cause, and a key woken by its resync alone has edges that do not fire.</summary>
public enum EdgeCause
{
    /// <summary>An object the key reads changed.</summary>
    Changed,

    /// <summary>Something outside the API server spoke: an agent, a stream, a callback.</summary>
    External,

    /// <summary>The reconciler's own action, to see its effect.</summary>
    SelfAction,

    /// <summary>The periodic resync, which catches a lost edge.</summary>
    Resync,

    /// <summary>A verdict's <c>RequeueAfter</c>.</summary>
    Scheduled,

    /// <summary>The retry of a pass that threw, after its backoff.</summary>
    Retry,
}

/// <summary>What else a traced pass met.</summary>
public enum PassNote
{
    /// <summary>Nothing: the verdict was published.</summary>
    None,

    /// <summary>The leadership ended before the action: nothing done, nothing published.</summary>
    LeadershipLostBeforeAct,

    /// <summary>The leadership ended before the publication: the action done, nothing published.</summary>
    LeadershipLostBeforePublish,

    /// <summary>The pass threw: <see cref="VerdictTraceEntry{TAction, TBlocker}.Failure"/>.</summary>
    Failed,

    /// <summary>The leadership ended during the pass, which was cancelled: its action may have been taken.</summary>
    LeadershipLost,
}

/// <summary>One pass of a key, in its trace: when, why, what was decided on what, and what it did.</summary>
/// <typeparam name="TAction">The actions.</typeparam>
/// <typeparam name="TBlocker">The reasons to do nothing.</typeparam>
/// <param name="At">When it ended.</param>
/// <param name="Cause">Why it ran.</param>
/// <param name="Verdict">What it decided; <see langword="null"/> when it threw first.</param>
/// <param name="Result">What the action did; <see langword="null"/> without action.</param>
/// <param name="Note">What else it met.</param>
/// <param name="Observation">The facts it decided on, as the reconciler summarizes them; <see langword="null"/> without a summary.</param>
/// <param name="Failure">What it threw.</param>
public readonly record struct VerdictTraceEntry<TAction, TBlocker>(
    DateTimeOffset At,
    EdgeCause Cause,
    Verdict<TAction, TBlocker>? Verdict,
    ActionResult? Result,
    PassNote Note,
    string? Observation,
    Exception? Failure)
{
    /// <summary>The passes this entry stands for: more than one for passes in a row that had the same cause and did nothing for the same reason; the last is described.</summary>
    public int Passes { get; init; } = 1;

    /// <summary>Whether the next pass says again what this one said, and neither did anything.</summary>
    internal bool IsSameRest(in VerdictTraceEntry<TAction, TBlocker> next)
        => Cause == next.Cause && Note == PassNote.None && next.Note == PassNote.None && Verdict is { IsAct: false } said && next.Verdict is { IsAct: false } says
            && said.Equals(says) && string.Equals(Observation, next.Observation, StringComparison.Ordinal);
}
