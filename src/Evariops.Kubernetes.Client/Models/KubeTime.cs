using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Models;

/// <summary>
/// A <c>metav1.Time</c>: an instant at the second, in UTC, written as RFC 3339 (<c>2026-12-19T10:00:00Z</c>). The
/// value is truncated to the second when it is built, so that what is written reads back equal, which a status hash or
/// a comparison of two objects relies on.
/// </summary>
public readonly struct KubeTime : ISimdJsonSerializable<KubeTime>, IEquatable<KubeTime>, IComparable<KubeTime>
{
    private readonly DateTimeOffset _value;

    /// <summary>An instant, truncated to the second and converted to UTC.</summary>
    /// <param name="value">The instant.</param>
    public KubeTime(DateTimeOffset value)
        => _value = new DateTimeOffset(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    /// <summary>The instant, in UTC.</summary>
    public DateTimeOffset Value => _value;

    /// <summary>Converts an instant.</summary>
    /// <param name="value">The instant.</param>
    public static implicit operator KubeTime(DateTimeOffset value) => new(value);

    /// <summary>The instant.</summary>
    /// <param name="value">The time.</param>
    public static implicit operator DateTimeOffset(KubeTime value) => value._value;

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out KubeTime value)
    {
        if (reader.TokenType == SimdJsonTokenType.String && Rfc3339.TryParse(reader.GetUtf8String(), out DateTimeOffset parsed))
        {
            value = new KubeTime(parsed);
            return true;
        }
        value = default;
        return reader.Fail(SimdJsonValueKind.String, nameof(KubeTime));
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, KubeTime value)
    {
        Span<byte> text = stackalloc byte[Rfc3339.MaxLength];
        Rfc3339.TryFormat(value._value, 0, text, out int written);
        writer.WriteString(text[..written]);
    }

    /// <inheritdoc/>
    public bool Equals(KubeTime other) => _value.UtcTicks == other._value.UtcTicks;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is KubeTime other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.UtcTicks.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(KubeTime other) => _value.UtcTicks.CompareTo(other._value.UtcTicks);

    /// <summary>Whether two times are the same instant.</summary>
    public static bool operator ==(KubeTime left, KubeTime right) => left.Equals(right);

    /// <summary>Whether two times are different instants.</summary>
    public static bool operator !=(KubeTime left, KubeTime right) => !left.Equals(right);

    /// <summary>Whether the first time is earlier.</summary>
    public static bool operator <(KubeTime left, KubeTime right) => left.CompareTo(right) < 0;

    /// <summary>Whether the first time is later.</summary>
    public static bool operator >(KubeTime left, KubeTime right) => left.CompareTo(right) > 0;

    /// <summary>Whether the first time is earlier or the same.</summary>
    public static bool operator <=(KubeTime left, KubeTime right) => left.CompareTo(right) <= 0;

    /// <summary>Whether the first time is later or the same.</summary>
    public static bool operator >=(KubeTime left, KubeTime right) => left.CompareTo(right) >= 0;

    /// <summary>The time as RFC 3339.</summary>
    /// <returns><c>2026-12-19T10:00:00Z</c>.</returns>
    public override string ToString() => _value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
