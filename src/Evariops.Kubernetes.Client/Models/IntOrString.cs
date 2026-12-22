using System.Globalization;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Models;

/// <summary>
/// An <c>intstr.IntOrString</c>: a port number or a port name, a count or a percentage. It reads and writes the JSON it
/// came as, a number or a string.
/// </summary>
public readonly struct IntOrString : ISimdJsonSerializable<IntOrString>, IEquatable<IntOrString>
{
    private readonly string? _string;
    private readonly int _int;

    /// <summary>An integer.</summary>
    /// <param name="value">The integer.</param>
    public IntOrString(int value)
    {
        _int = value;
        _string = null;
    }

    /// <summary>A string.</summary>
    /// <param name="value">The string.</param>
    public IntOrString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _string = value;
        _int = 0;
    }

    /// <summary>Whether the value is an integer.</summary>
    public bool IsInt => _string is null;

    /// <summary>The integer; 0 when the value is a string.</summary>
    public int IntValue => _int;

    /// <summary>The string; <see langword="null"/> when the value is an integer.</summary>
    public string? StringValue => _string;

    /// <summary>An integer.</summary>
    /// <param name="value">The integer.</param>
    public static implicit operator IntOrString(int value) => new(value);

    /// <summary>A string.</summary>
    /// <param name="value">The string.</param>
    public static implicit operator IntOrString(string value) => new(value);

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out IntOrString value)
    {
        if (reader.TokenType == SimdJsonTokenType.Number && reader.TryGetInt32(out int number))
        {
            value = new IntOrString(number);
            return true;
        }
        if (reader.TokenType == SimdJsonTokenType.String)
        {
            value = new IntOrString(reader.GetString());
            return true;
        }
        value = default;
        return reader.Fail(SimdJsonValueKind.String, nameof(IntOrString));
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, IntOrString value)
    {
        if (value._string is null)
        {
            writer.WriteNumber(value._int);
        }
        else
        {
            writer.WriteString(value._string);
        }
    }

    /// <inheritdoc/>
    public bool Equals(IntOrString other) => _int == other._int && string.Equals(_string, other._string, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is IntOrString other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _string is null ? _int : StringComparer.Ordinal.GetHashCode(_string);

    /// <summary>Whether two values are equal, of the same kind.</summary>
    public static bool operator ==(IntOrString left, IntOrString right) => left.Equals(right);

    /// <summary>Whether two values differ.</summary>
    public static bool operator !=(IntOrString left, IntOrString right) => !left.Equals(right);

    /// <summary>The value as text.</summary>
    /// <returns>The integer or the string.</returns>
    public override string ToString() => _string ?? _int.ToString(CultureInfo.InvariantCulture);
}
