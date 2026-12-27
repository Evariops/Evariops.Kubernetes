using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Evariops.Kubernetes.Models;

namespace Evariops.Kubernetes.Coordination;

/// <summary>
/// The fencing token of a leadership (PLAN L3, invariant 5): the creation second of the lease in the high bits, its
/// <c>leaseTransitions</c> in the low <see cref="TransitionBits"/>. Each acquisition counts one more transition, so a
/// leader that paused past its mandate carries a term lower than its successor's, and a receiver that keeps the highest
/// term it has seen refuses it (<see cref="LeadershipTermGuard"/>).
/// </summary>
/// <remarks>
/// <para>The transitions alone start again at 0 when the lease is recreated (deleted by hand, a namespace reinstalled),
/// and every receiver would refuse the new leader. A recreated lease is younger, so its terms are higher than any term
/// before it, as long as it is not recreated within the second the other was created in. Past 2^20 transitions, they
/// carry into the seconds: the terms of one lease still rise, and stay below those of a lease created after it while
/// it counts fewer transitions than 2^20 per second of its life, which an acquisition at most a second takes.
/// <see cref="Transitions"/> and <see cref="LeaseCreated"/> are then off, never the order.</para>
/// <para>The API server does not check terms: an order to the API is guarded by its precondition
/// (<c>resourceVersion</c>, <c>uid</c>), not by the term.</para>
/// </remarks>
public readonly struct LeadershipTerm : IEquatable<LeadershipTerm>, IComparable<LeadershipTerm>, ISpanFormattable
{
    /// <summary>The low bits that count the transitions of one lease.</summary>
    public const int TransitionBits = 20;

    private const long TransitionMask = (1L << TransitionBits) - 1;

    /// <summary>A term from its value, as <see cref="Value"/> gives it.</summary>
    /// <param name="value">The value; not negative.</param>
    public LeadershipTerm(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Value = value;
    }

    /// <summary>The term, as it travels: compare terms, not their parts.</summary>
    public long Value { get; }

    /// <summary>The creation second of the lease, as the term encodes it.</summary>
    public DateTimeOffset LeaseCreated => DateTimeOffset.FromUnixTimeSeconds(Value >> TransitionBits);

    /// <summary>The transitions of the lease, as the term encodes them.</summary>
    public int Transitions => (int)(Value & TransitionMask);

    /// <summary>The term of a lease as read: its creation and its transitions.</summary>
    /// <param name="lease">The lease.</param>
    /// <returns>The term.</returns>
    public static LeadershipTerm Of(V1Lease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return Of(lease.Metadata?.CreationTimestamp?.Value ?? DateTimeOffset.UnixEpoch, lease.Spec?.LeaseTransitions ?? 0);
    }

    /// <summary>The term of a lease created at <paramref name="leaseCreated"/>, after <paramref name="transitions"/> transitions.</summary>
    /// <param name="leaseCreated">The lease's creation.</param>
    /// <param name="transitions">Its transitions.</param>
    /// <returns>The term.</returns>
    public static LeadershipTerm Of(DateTimeOffset leaseCreated, int transitions)
    {
        long seconds = leaseCreated.ToUnixTimeSeconds();
        return new LeadershipTerm((seconds < 0 ? 0 : seconds << TransitionBits) + (transitions < 0 ? 0 : transitions));
    }

    /// <summary>Reads a term as <see cref="ToString()"/> writes it: decimal digits.</summary>
    /// <param name="text">The text.</param>
    /// <param name="term">The term.</param>
    /// <returns>Whether the text is a term.</returns>
    public static bool TryParse([NotNullWhen(true)] string? text, out LeadershipTerm term) => TryParse(text.AsSpan(), out term);

    /// <summary>Reads a term as <see cref="ToString()"/> writes it: decimal digits.</summary>
    /// <param name="text">The text.</param>
    /// <param name="term">The term.</param>
    /// <returns>Whether the text is a term.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, out LeadershipTerm term)
    {
        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
        {
            term = new LeadershipTerm(value);
            return true;
        }
        term = default;
        return false;
    }

    /// <inheritdoc/>
    public bool Equals(LeadershipTerm other) => Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is LeadershipTerm other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(LeadershipTerm other) => Value.CompareTo(other.Value);

    /// <summary>The term in decimal, as it travels in a header or an annotation.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <inheritdoc/>
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        => Value.TryFormat(destination, out charsWritten, default, CultureInfo.InvariantCulture);

    /// <summary>Whether two terms are equal.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool operator ==(LeadershipTerm left, LeadershipTerm right) => left.Equals(right);

    /// <summary>Whether two terms differ.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(LeadershipTerm left, LeadershipTerm right) => !left.Equals(right);

    /// <summary>Whether a term is older.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether <paramref name="left"/> is older.</returns>
    public static bool operator <(LeadershipTerm left, LeadershipTerm right) => left.Value < right.Value;

    /// <summary>Whether a term is newer.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether <paramref name="left"/> is newer.</returns>
    public static bool operator >(LeadershipTerm left, LeadershipTerm right) => left.Value > right.Value;

    /// <summary>Whether a term is older or the same.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether <paramref name="left"/> is older or the same.</returns>
    public static bool operator <=(LeadershipTerm left, LeadershipTerm right) => left.Value <= right.Value;

    /// <summary>Whether a term is newer or the same.</summary>
    /// <param name="left">A term.</param>
    /// <param name="right">A term.</param>
    /// <returns>Whether <paramref name="left"/> is newer or the same.</returns>
    public static bool operator >=(LeadershipTerm left, LeadershipTerm right) => left.Value >= right.Value;
}

/// <summary>What a receiver decides of the term an order carries.</summary>
public enum TermVerdict
{
    /// <summary>The term is the highest seen, or newer: the order is admitted.</summary>
    Admitted,

    /// <summary>A newer term was seen: the order comes from a leader that was replaced.</summary>
    Stale,

    /// <summary>The order carries no term, and a term was seen: it comes from a sender that does not lead.</summary>
    Missing,
}

/// <summary>
/// The receiver's side of fencing (PLAN invariant 5): an agent keeps the highest term it has seen and refuses a lower
/// one, so that a leader that paused past its mandate cannot act once its successor has. An order without a term is
/// admitted until a term has been seen, so that a sender of a version without terms is not refused during a rollout.
/// The highest term lives in memory: a restarted receiver admits the next term it sees.
/// </summary>
public sealed class LeadershipTermGuard
{
    private long _highest = -1;

    /// <summary>The highest term seen; <see langword="null"/> before the first.</summary>
    public LeadershipTerm? Highest => Interlocked.Read(ref _highest) is var highest and >= 0 ? new LeadershipTerm(highest) : null;

    /// <summary>Judges the term an order carries, and keeps it when it is the highest seen.</summary>
    /// <param name="term">The term; <see langword="null"/> when the order carries none.</param>
    /// <returns>The verdict.</returns>
    public TermVerdict Judge(LeadershipTerm? term)
    {
        if (term is not { } presented)
        {
            return Interlocked.Read(ref _highest) >= 0 ? TermVerdict.Missing : TermVerdict.Admitted;
        }
        while (true)
        {
            long seen = Interlocked.Read(ref _highest);
            if (presented.Value < seen)
            {
                return TermVerdict.Stale;
            }
            if (presented.Value == seen || Interlocked.CompareExchange(ref _highest, presented.Value, seen) == seen)
            {
                return TermVerdict.Admitted;
            }
        }
    }
}
