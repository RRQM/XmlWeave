using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace XmlWeave;

/// <summary>Allocation-free, invariant XML scalar lexical conversions for generated serializers.</summary>
public static class XmlWeaveScalar
{
    /// <summary>Formats a boolean using the XML true/false lexical representation.</summary>
    public static ReadOnlySpan<char> Format(bool value, Span<char> destination)
    {
        ReadOnlySpan<char> text = value ? "true" : "false";
        if (!text.TryCopyTo(destination)) throw new ArgumentException("Scalar destination is too small.", nameof(destination));
        return destination[..text.Length];
    }

    /// <summary>Formats a supported scalar into caller-owned storage using XML lexical conventions.</summary>
    public static ReadOnlySpan<char> Format<T>(T value, Span<char> destination) where T : ISpanFormattable
    {
        if (typeof(T) == typeof(bool)) return Format(Unsafe.As<T, bool>(ref value), destination);
        if (typeof(T) == typeof(TimeSpan)) return FormatDuration(Unsafe.As<T, TimeSpan>(ref value), destination);
        ReadOnlySpan<char> special = default;
        if (typeof(T) == typeof(double))
        {
            double number = Unsafe.As<T, double>(ref value);
            special = double.IsPositiveInfinity(number) ? "INF" : double.IsNegativeInfinity(number) ? "-INF" : double.IsNaN(number) ? "NaN" : default;
        }
        else if (typeof(T) == typeof(float))
        {
            float number = Unsafe.As<T, float>(ref value);
            special = float.IsPositiveInfinity(number) ? "INF" : float.IsNegativeInfinity(number) ? "-INF" : float.IsNaN(number) ? "NaN" : default;
        }
        if (!special.IsEmpty)
        {
            if (!special.TryCopyTo(destination)) throw new ArgumentException("Scalar destination is too small.", nameof(destination));
            return destination[..special.Length];
        }
        ReadOnlySpan<char> format = typeof(T) == typeof(DateTime) ? "yyyy-MM-ddTHH:mm:ss.FFFFFFFK"
            : typeof(T) == typeof(DateTimeOffset) ? (Unsafe.As<T, DateTimeOffset>(ref value).Offset == TimeSpan.Zero
                ? "yyyy-MM-ddTHH:mm:ss.FFFFFFF'Z'" : "yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz")
            : typeof(T) == typeof(DateOnly) || typeof(T) == typeof(TimeOnly) ? "O"
            : typeof(T) == typeof(float) || typeof(T) == typeof(double) ? "R" : default;
        if (!value.TryFormat(destination, out int written, format, CultureInfo.InvariantCulture))
            throw new ArgumentException("Scalar destination is too small.", nameof(destination));
        return destination[..written];
    }

    /// <summary>Parses an invariant XML scalar, including XML floating-point values and durations.</summary>
    public static T Parse<T>(ReadOnlySpan<char> value) where T : ISpanParsable<T>
    {
        value = TrimXmlWhitespace(value);
        if (typeof(T) == typeof(bool))
        {
            bool result = value.SequenceEqual("true") || value.SequenceEqual("1") ? true
                : value.SequenceEqual("false") || value.SequenceEqual("0") ? false
                : throw new FormatException("Invalid XML boolean.");
            return Unsafe.As<bool, T>(ref result);
        }
        if (typeof(T) == typeof(TimeSpan))
        {
            TimeSpan result = ParseDuration(value);
            return Unsafe.As<TimeSpan, T>(ref result);
        }
        if (typeof(T) == typeof(double))
        {
            double result = value.SequenceEqual("INF") ? double.PositiveInfinity
                : value.SequenceEqual("-INF") ? double.NegativeInfinity
                : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            return Unsafe.As<double, T>(ref result);
        }
        if (typeof(T) == typeof(float))
        {
            float result = value.SequenceEqual("INF") ? float.PositiveInfinity
                : value.SequenceEqual("-INF") ? float.NegativeInfinity
                : float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            return Unsafe.As<float, T>(ref result);
        }
        if (typeof(T) == typeof(DateTime))
        {
            DateTime result = DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            return Unsafe.As<DateTime, T>(ref result);
        }
        if (typeof(T) == typeof(DateTimeOffset))
        {
            DateTimeOffset result = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None);
            return Unsafe.As<DateTimeOffset, T>(ref result);
        }
        return T.Parse(value, CultureInfo.InvariantCulture);
    }

    private static ReadOnlySpan<char> TrimXmlWhitespace(ReadOnlySpan<char> value)
    {
        int start = 0, end = value.Length;
        while (start < end && value[start] is ' ' or '\t' or '\r' or '\n') start++;
        while (end > start && value[end - 1] is ' ' or '\t' or '\r' or '\n') end--;
        return value[start..end];
    }

    private static ReadOnlySpan<char> FormatDuration(TimeSpan value, Span<char> destination)
    {
        // Work unsigned so TimeSpan.MinValue can be formatted without negation overflow.
        long signedTicks = value.Ticks;
        ulong ticks = signedTicks < 0 ? (ulong)(-(signedTicks + 1)) + 1 : (ulong)signedTicks;
        int position = 0;
        if (signedTicks < 0) Append("-", destination, ref position);
        Append("P", destination, ref position);
        ulong days = ticks / TimeSpan.TicksPerDay;
        ticks %= TimeSpan.TicksPerDay;
        if (days != 0) AppendNumber(days, "D", destination, ref position);
        if (ticks != 0 || days == 0)
        {
            Append("T", destination, ref position);
            ulong hours = ticks / TimeSpan.TicksPerHour;
            ticks %= TimeSpan.TicksPerHour;
            ulong minutes = ticks / TimeSpan.TicksPerMinute;
            ticks %= TimeSpan.TicksPerMinute;
            if (hours != 0) AppendNumber(hours, "H", destination, ref position);
            if (minutes != 0) AppendNumber(minutes, "M", destination, ref position);
            if (ticks != 0 || (hours == 0 && minutes == 0))
            {
                AppendNumber(ticks / TimeSpan.TicksPerSecond, "", destination, ref position);
                ulong fraction = ticks % TimeSpan.TicksPerSecond;
                if (fraction != 0)
                {
                    Span<char> digits = stackalloc char[7];
                    fraction.TryFormat(digits, out _, "D7", CultureInfo.InvariantCulture);
                    int length = 7;
                    while (digits[length - 1] == '0') length--;
                    Append(".", destination, ref position);
                    Append(digits[..length], destination, ref position);
                }
                Append("S", destination, ref position);
            }
        }
        return destination[..position];
    }

    private static void Append(ReadOnlySpan<char> text, Span<char> destination, ref int position)
    {
        if (!text.TryCopyTo(destination[position..])) throw new ArgumentException("Scalar destination is too small.", nameof(destination));
        position += text.Length;
    }

    private static void AppendNumber(ulong number, ReadOnlySpan<char> suffix, Span<char> destination, ref int position)
    {
        if (!number.TryFormat(destination[position..], out int written, default, CultureInfo.InvariantCulture))
            throw new ArgumentException("Scalar destination is too small.", nameof(destination));
        position += written;
        Append(suffix, destination, ref position);
    }

    private static TimeSpan ParseDuration(ReadOnlySpan<char> value)
    {
        int index = 0;
        bool negative = index < value.Length && value[index] == '-';
        if (negative) index++;
        if (index == value.Length || value[index++] != 'P') throw new FormatException("Invalid XML duration.");
        bool time = false, any = false, timeComponent = false;
        int previous = 0;
        ulong years = 0, months = 0, days = 0, hours = 0, minutes = 0, seconds = 0, fraction = 0;
        checked
        {
            while (index < value.Length)
            {
                if (value[index] == 'T' && !time)
                {
                    time = true;
                    index++;
                    if (index == value.Length) throw new FormatException("Invalid XML duration.");
                }
                int start = index;
                ulong number = 0;
                while (index < value.Length && value[index] is >= '0' and <= '9')
                    number = number * 10 + (uint)(value[index++] - '0');
                bool digits = index != start;
                bool fractional = index < value.Length && value[index] == '.';
                if (fractional)
                {
                    index++;
                    int count = 0;
                    while (index < value.Length && value[index] is >= '0' and <= '9')
                    {
                        if (count < 7) fraction = fraction * 10 + (uint)(value[index] - '0');
                        count++;
                        index++;
                    }
                    if (!digits && count == 0) throw new FormatException("Invalid XML duration.");
                    for (; count < 7; count++) fraction *= 10;
                }
                else if (!digits) throw new FormatException("Invalid XML duration.");
                if (index == value.Length) throw new FormatException("Invalid XML duration.");
                char unit = value[index++];
                int order = !time ? unit switch { 'Y' => 1, 'M' => 2, 'D' => 3, _ => 0 }
                    : unit switch { 'H' => 4, 'M' => 5, 'S' => 6, _ => 0 };
                if (order <= previous || (fractional && order != 6)) throw new FormatException("Invalid XML duration.");
                previous = order;
                any = true;
                timeComponent |= time;
                switch (order)
                {
                    case 1: years = number; break;
                    case 2: months = number; break;
                    case 3: days = number; break;
                    case 4: hours = number; break;
                    case 5: minutes = number; break;
                    case 6: seconds = number; break;
                }
            }
            if (!any || (time && !timeComponent)) throw new FormatException("Invalid XML duration.");
            ulong totalDays = (years + months / 12) * 365 + months % 12 * 30 + days;
            ulong ticks = (((totalDays * 24 + hours) * 60 + minutes) * 60 + seconds) * TimeSpan.TicksPerSecond + fraction;
            ulong maximum = negative ? (ulong)long.MaxValue + 1 : (ulong)long.MaxValue;
            if (ticks > maximum) throw new OverflowException("XML duration exceeds TimeSpan range.");
            long result = negative ? (ticks == maximum ? long.MinValue : -(long)ticks) : (long)ticks;
            return new TimeSpan(result);
        }
    }
}

