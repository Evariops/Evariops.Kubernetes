using System.Buffers.Text;

namespace Evariops.Kubernetes.Models;

/// <summary>Reads and writes RFC 3339 timestamps in UTF-8, without allocating.</summary>
internal static class Rfc3339
{
    /// <summary>The longest text <see cref="TryFormat"/> writes: <c>2006-01-02T15:04:05.000000Z</c>.</summary>
    public const int MaxLength = 27;

    /// <summary>
    /// Reads <c>yyyy-MM-ddTHH:mm:ss[.fraction](Z|±HH:MM)</c>, the forms the API server writes and accepts. The fraction
    /// keeps up to seven digits (ticks); more are read and dropped. Any offset of RFC 3339 is read, up to <c>±23:59</c>; an
    /// instant out of the years 1 to 9999 in UTC is not one .NET can hold, and is refused.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> text, out DateTimeOffset value)
    {
        value = default;
        if (text.Length < 20 || text[4] != '-' || text[7] != '-' || (text[10] | 0x20) != 't' || text[13] != ':' || text[16] != ':')
        {
            return false;
        }
        if (!TryDigits(text[..4], out int year) || !TryDigits(text.Slice(5, 2), out int month) || !TryDigits(text.Slice(8, 2), out int day)
            || !TryDigits(text.Slice(11, 2), out int hour) || !TryDigits(text.Slice(14, 2), out int minute) || !TryDigits(text.Slice(17, 2), out int second))
        {
            return false;
        }
        int index = 19;
        long ticks = 0;
        if (text[index] == '.')
        {
            index++;
            int digits = 0;
            while (index < text.Length && (uint)(text[index] - '0') <= 9)
            {
                if (digits < 7)
                {
                    ticks = ticks * 10 + (text[index] - '0');
                }
                digits++;
                index++;
            }
            if (digits == 0)
            {
                return false;
            }
            for (int i = digits; i < 7; i++)
            {
                ticks *= 10;
            }
        }
        if (index >= text.Length)
        {
            return false;
        }
        long offset; // in ticks: DateTimeOffset stops at 14 hours, RFC 3339 does not
        if ((text[index] | 0x20) == 'z' && index == text.Length - 1)
        {
            offset = 0;
        }
        else if ((text[index] == '+' || text[index] == '-') && index + 6 == text.Length && text[index + 3] == ':'
            && TryDigits(text.Slice(index + 1, 2), out int offsetHours) && TryDigits(text.Slice(index + 4, 2), out int offsetMinutes)
            && offsetHours <= 23 && offsetMinutes <= 59)
        {
            offset = offsetHours * TimeSpan.TicksPerHour + offsetMinutes * TimeSpan.TicksPerMinute;
            if (text[index] == '-')
            {
                offset = -offset;
            }
        }
        else
        {
            return false;
        }
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 60)
        {
            return false;
        }
        if (second == 60)
        {
            second = 59; // a leap second, which DateTime cannot hold
        }
        long utc = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc).Ticks + ticks - offset;
        if (utc < 0 || utc > DateTime.MaxValue.Ticks)
        {
            return false;
        }
        value = new DateTimeOffset(utc, TimeSpan.Zero);
        return true;
    }

    /// <summary>Writes the UTC time with 0 (seconds) or 6 (microseconds) fraction digits.</summary>
    public static bool TryFormat(DateTimeOffset value, int fractionDigits, Span<byte> destination, out int written)
    {
        written = 0;
        int length = fractionDigits == 0 ? 20 : 21 + fractionDigits;
        if (destination.Length < length)
        {
            return false;
        }
        DateTime utc = value.UtcDateTime;
        Write4(destination, utc.Year);
        destination[4] = (byte)'-';
        Write2(destination[5..], utc.Month);
        destination[7] = (byte)'-';
        Write2(destination[8..], utc.Day);
        destination[10] = (byte)'T';
        Write2(destination[11..], utc.Hour);
        destination[13] = (byte)':';
        Write2(destination[14..], utc.Minute);
        destination[16] = (byte)':';
        Write2(destination[17..], utc.Second);
        int index = 19;
        if (fractionDigits > 0)
        {
            destination[index++] = (byte)'.';
            long fraction = utc.Ticks % TimeSpan.TicksPerSecond;
            for (int i = fractionDigits; i < 7; i++)
            {
                fraction /= 10;
            }
            for (int i = fractionDigits - 1; i >= 0; i--)
            {
                destination[index + i] = (byte)('0' + (int)(fraction % 10));
                fraction /= 10;
            }
            index += fractionDigits;
        }
        destination[index++] = (byte)'Z';
        written = index;
        return true;
    }

    private static bool TryDigits(ReadOnlySpan<byte> text, out int value)
        => Utf8Parser.TryParse(text, out value, out int consumed) && consumed == text.Length && text[0] != '-' && text[0] != '+';

    private static void Write2(Span<byte> destination, int value)
    {
        destination[0] = (byte)('0' + value / 10);
        destination[1] = (byte)('0' + value % 10);
    }

    private static void Write4(Span<byte> destination, int value)
    {
        Write2(destination, value / 100);
        Write2(destination[2..], value % 100);
    }
}
