using System.Buffers.Text;
using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Kubernetes.Models;

/// <summary>How a <see cref="ResourceQuantity"/> is written.</summary>
public enum QuantityFormat
{
    /// <summary>Decimal suffixes: <c>500m</c>, <c>2k</c>, <c>1G</c>.</summary>
    DecimalSI,

    /// <summary>Binary suffixes: <c>512Mi</c>, <c>1Gi</c>. A value that is not an integer is written in decimal.</summary>
    BinarySI,

    /// <summary>A decimal exponent: <c>5e3</c>.</summary>
    DecimalExponent,
}

/// <summary>
/// A <c>resource.Quantity</c>: CPU, memory, storage. It is read and written without allocating, compared by value
/// (<c>1Gi</c> equals <c>1073741824</c>), and written in the canonical form the API server itself writes: an integer
/// with the largest suffix that keeps it exact, binary suffixes only for integers. It holds 28 digits, up to about 7.9e28;
/// the API server itself keeps binary quantities up to 2^63-1, and rounds those of a <c>ResourceList</c> up to the thousandth.
/// </summary>
public readonly struct ResourceQuantity : ISimdJsonSerializable<ResourceQuantity>, IEquatable<ResourceQuantity>, IComparable<ResourceQuantity>
{
    // The longest text TryFormat writes: a 29-digit mantissa, a sign and a suffix.
    private const int MaxLength = 40;

    private const int MaxDigits = 28; // the significant digits any decimal holds

    private readonly decimal _value;
    private readonly QuantityFormat _format;

    /// <summary>A quantity.</summary>
    /// <param name="value">The value, in the base unit (cores, bytes).</param>
    /// <param name="format">How the quantity is written.</param>
    public ResourceQuantity(decimal value, QuantityFormat format = QuantityFormat.DecimalSI)
    {
        _value = value;
        _format = format;
    }

    /// <summary>The value, in the base unit: cores for CPU, bytes for memory and storage.</summary>
    public decimal Value => _value;

    /// <summary>How the quantity is written.</summary>
    public QuantityFormat Format => _format;

    /// <summary>Reads a quantity: <c>100m</c>, <c>1.5Gi</c>, <c>2</c>, <c>5e3</c>.</summary>
    /// <param name="text">The quantity.</param>
    /// <returns>The quantity.</returns>
    /// <exception cref="FormatException">The text is not a quantity.</exception>
    public static ResourceQuantity Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out ResourceQuantity value) ? value : throw new FormatException($"'{text}' is not a Kubernetes quantity.");
    }

    /// <summary>Reads a quantity.</summary>
    /// <param name="text">The quantity.</param>
    /// <param name="value">The quantity read.</param>
    /// <returns>Whether the text is a quantity.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, out ResourceQuantity value)
    {
        value = default;
        if (text.Length == 0 || text.Length > 64)
        {
            return false;
        }
        Span<byte> utf8 = stackalloc byte[64];
        return Encoding.UTF8.TryGetBytes(text, utf8, out int written) && TryParse(utf8[..written], out value);
    }

    /// <summary>Reads a quantity from UTF-8.</summary>
    /// <param name="utf8Text">The quantity.</param>
    /// <param name="value">The quantity read.</param>
    /// <returns>Whether the text is a quantity.</returns>
    public static bool TryParse(ReadOnlySpan<byte> utf8Text, out ResourceQuantity value)
    {
        value = default;
        int index = 0;
        bool negative = false;
        if (index < utf8Text.Length && (utf8Text[index] == '+' || utf8Text[index] == '-'))
        {
            negative = utf8Text[index] == '-';
            index++;
        }
        decimal mantissa = 0;
        int digits = 0; // significant ones: a decimal holds 28
        int scale = 0;
        bool any = false;
        bool fraction = false;
        bool dropped = false;
        for (; index < utf8Text.Length; index++)
        {
            byte c = utf8Text[index];
            if (c == '.' && !fraction)
            {
                fraction = true;
                continue;
            }
            if ((uint)(c - '0') > 9)
            {
                break;
            }
            any = true;
            if (digits >= MaxDigits || scale >= MaxDigits)
            {
                if (fraction)
                {
                    dropped |= c != '0';
                    continue;
                }
                if (mantissa > (decimal.MaxValue - (c - '0')) / 10)
                {
                    return false; // a decimal holds a 29th digit when it fits, and TryFormat writes some
                }
            }
            mantissa = mantissa * 10 + (c - '0');
            if (mantissa != 0)
            {
                digits++;
            }
            if (fraction)
            {
                scale++;
            }
        }
        if (!any)
        {
            return false;
        }
        ReadOnlySpan<byte> suffix = utf8Text[index..];
        QuantityFormat format;
        decimal multiplier;
        try
        {
            if (dropped)
            {
                mantissa++; // what is left out counts up: the API server rounds a quantity away from zero
            }
            mantissa /= Pow10(scale);
            if (!TryReadSuffix(suffix, out format, out multiplier))
            {
                return false;
            }
            decimal result = checked(mantissa * multiplier);
            value = new ResourceQuantity(negative ? -result : result, format);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool TryReadSuffix(ReadOnlySpan<byte> suffix, out QuantityFormat format, out decimal multiplier)
    {
        format = QuantityFormat.DecimalSI;
        multiplier = 1;
        if (suffix.Length == 0)
        {
            return true;
        }
        if (suffix.Length == 2 && suffix[1] == 'i')
        {
            format = QuantityFormat.BinarySI;
            int power = suffix[0] switch { (byte)'K' => 1, (byte)'M' => 2, (byte)'G' => 3, (byte)'T' => 4, (byte)'P' => 5, (byte)'E' => 6, _ => 0 };
            if (power == 0)
            {
                return false;
            }
            for (int i = 0; i < power; i++)
            {
                multiplier *= 1024;
            }
            return true;
        }
        if (suffix.Length > 1 && (suffix[0] == 'e' || suffix[0] == 'E'))
        {
            format = QuantityFormat.DecimalExponent;
            if (!Utf8Parser.TryParse(suffix[1..], out int exponent, out int consumed) || consumed != suffix.Length - 1 || exponent is < -28 or > 28)
            {
                return false;
            }
            multiplier = exponent >= 0 ? Pow10(exponent) : 1m / Pow10(-exponent);
            return true;
        }
        if (suffix.Length == 1)
        {
            int exponent = suffix[0] switch
            {
                (byte)'n' => -9, (byte)'u' => -6, (byte)'m' => -3, (byte)'k' => 3, (byte)'M' => 6, (byte)'G' => 9, (byte)'T' => 12,
                (byte)'P' => 15, (byte)'E' => 18, _ => int.MinValue,
            };
            if (exponent == int.MinValue)
            {
                return false;
            }
            multiplier = exponent >= 0 ? Pow10(exponent) : 1m / Pow10(-exponent);
            return true;
        }
        return false;
    }

    /// <summary>Writes the quantity in its canonical form.</summary>
    /// <param name="destination">Where to write the UTF-8 text.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns>Whether the destination was large enough.</returns>
    public bool TryFormat(Span<byte> destination, out int written)
    {
        written = 0;
        decimal value = _value;
        if (value == 0)
        {
            if (destination.Length < 1)
            {
                return false;
            }
            destination[0] = (byte)'0';
            written = 1;
            return true;
        }
        if (_format == QuantityFormat.BinarySI && decimal.Truncate(value) == value)
        {
            ReadOnlySpan<byte> binary = "KMGTPE"u8;
            for (int power = 6; power >= 1; power--)
            {
                decimal unit = 1;
                for (int i = 0; i < power; i++)
                {
                    unit *= 1024;
                }
                if (decimal.Abs(value) >= unit && value % unit == 0)
                {
                    return TryWrite(destination, value / unit, binary[power - 1], (byte)'i', out written);
                }
            }
            return TryWrite(destination, value, 0, 0, out written);
        }

        // Decimal: the largest power of 1000 that leaves an integer, at the nanounit at most, rounding up beyond as
        // the API server does. A value too large for a decimal to count its nanounits is rounded up at the finest unit
        // it can count: what was read is always written, and reads back.
        decimal size = decimal.Abs(value);
        decimal parts = size <= decimal.MaxValue / 1_000_000_000m ? 1_000_000_000m
            : size <= decimal.MaxValue / 1_000_000m ? 1_000_000m
            : size <= decimal.MaxValue / 1000m ? 1000m : 1m;
        decimal count = value * parts;
        if (decimal.Truncate(count) != count)
        {
            count = value > 0 ? decimal.Ceiling(count) : decimal.Floor(count);
            value = count / parts;
        }
        // E is the largest suffix there is: from 1000E on, an exponent. API servers before 1.38 lose those zeros, and store 1.
        for (int exponent = 27; exponent >= -9; exponent -= 3)
        {
            decimal unit = exponent >= 0 ? Pow10(exponent) : 1m / Pow10(-exponent);
            if (value % unit != 0)
            {
                continue; // by the remainder: a small value divided by a large unit is rounded to 0
            }
            decimal mantissa = value / unit;
            if (_format == QuantityFormat.DecimalExponent || exponent > 18)
            {
                return TryWriteExponent(destination, mantissa, exponent, out written);
            }
            byte suffix = exponent switch
            {
                18 => (byte)'E', 15 => (byte)'P', 12 => (byte)'T', 9 => (byte)'G', 6 => (byte)'M', 3 => (byte)'k',
                0 => 0, -3 => (byte)'m', -6 => (byte)'u', _ => (byte)'n',
            };
            return TryWrite(destination, mantissa, suffix, 0, out written);
        }
        return false; // unreachable: every value is an integer number of one of these units by now
    }

    private static bool TryWrite(Span<byte> destination, decimal mantissa, byte suffix, byte suffix2, out int written)
    {
        written = 0;
        if (!Utf8Formatter.TryFormat(decimal.Truncate(mantissa), destination, out int length))
        {
            return false;
        }
        if (suffix != 0)
        {
            if (destination.Length < length + (suffix2 == 0 ? 1 : 2))
            {
                return false;
            }
            destination[length++] = suffix;
            if (suffix2 != 0)
            {
                destination[length++] = suffix2;
            }
        }
        written = length;
        return true;
    }

    private static bool TryWriteExponent(Span<byte> destination, decimal mantissa, int exponent, out int written)
    {
        written = 0;
        if (!Utf8Formatter.TryFormat(decimal.Truncate(mantissa), destination, out int length))
        {
            return false;
        }
        if (exponent != 0)
        {
            if (destination.Length <= length)
            {
                return false;
            }
            destination[length++] = (byte)'e';
            if (!Utf8Formatter.TryFormat(exponent, destination[length..], out int exponentLength))
            {
                return false;
            }
            length += exponentLength;
        }
        written = length;
        return true;
    }

    private static decimal Pow10(int exponent)
    {
        decimal result = 1;
        for (int i = 0; i < exponent; i++)
        {
            result *= 10;
        }
        return result;
    }

    /// <summary>Reads a quantity.</summary>
    /// <param name="text">The quantity.</param>
    public static implicit operator ResourceQuantity(string text) => Parse(text);

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out ResourceQuantity value)
    {
        if (reader.TokenType == SimdJsonTokenType.String && TryParse(reader.GetUtf8String(), out value))
        {
            return true;
        }
        if (reader.TokenType == SimdJsonTokenType.Number && reader.TryGetDecimal(out decimal number))
        {
            value = new ResourceQuantity(number);
            return true;
        }
        value = default;
        return reader.Fail(SimdJsonValueKind.String, nameof(ResourceQuantity));
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, ResourceQuantity value)
    {
        Span<byte> text = stackalloc byte[MaxLength];
        value.TryFormat(text, out int written);
        writer.WriteString(text[..written]);
    }

    /// <summary>Whether two quantities have the same value, whatever their format.</summary>
    /// <param name="other">The other quantity.</param>
    /// <returns>Whether the values are equal.</returns>
    public bool Equals(ResourceQuantity other) => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ResourceQuantity other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.GetHashCode();

    /// <inheritdoc/>
    public int CompareTo(ResourceQuantity other) => _value.CompareTo(other._value);

    /// <summary>Whether two quantities have the same value.</summary>
    public static bool operator ==(ResourceQuantity left, ResourceQuantity right) => left.Equals(right);

    /// <summary>Whether two quantities differ.</summary>
    public static bool operator !=(ResourceQuantity left, ResourceQuantity right) => !left.Equals(right);

    /// <summary>Whether the first quantity is smaller.</summary>
    public static bool operator <(ResourceQuantity left, ResourceQuantity right) => left.CompareTo(right) < 0;

    /// <summary>Whether the first quantity is larger.</summary>
    public static bool operator >(ResourceQuantity left, ResourceQuantity right) => left.CompareTo(right) > 0;

    /// <summary>Whether the first quantity is smaller or equal.</summary>
    public static bool operator <=(ResourceQuantity left, ResourceQuantity right) => left.CompareTo(right) <= 0;

    /// <summary>Whether the first quantity is larger or equal.</summary>
    public static bool operator >=(ResourceQuantity left, ResourceQuantity right) => left.CompareTo(right) >= 0;

    /// <summary>The quantity in its canonical form.</summary>
    /// <returns><c>500m</c>, <c>1Gi</c>.</returns>
    public override string ToString()
    {
        Span<byte> text = stackalloc byte[MaxLength];
        TryFormat(text, out int written);
        return Encoding.UTF8.GetString(text[..written]);
    }
}
