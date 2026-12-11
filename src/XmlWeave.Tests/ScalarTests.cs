using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Xml;
using Xunit;

namespace XmlWeave.Tests;

public class ScalarTests
{
    [Fact]
    public void BuiltInScalarsPreserveXmlConvertWireFormats()
    {
        Check(sbyte.MinValue, XmlConvert.ToString(sbyte.MinValue));
        Check(byte.MaxValue, XmlConvert.ToString(byte.MaxValue));
        Check(short.MinValue, XmlConvert.ToString(short.MinValue));
        Check(ushort.MaxValue, XmlConvert.ToString(ushort.MaxValue));
        Check(int.MinValue, XmlConvert.ToString(int.MinValue));
        Check(uint.MaxValue, XmlConvert.ToString(uint.MaxValue));
        Check(long.MinValue, XmlConvert.ToString(long.MinValue));
        Check(ulong.MaxValue, XmlConvert.ToString(ulong.MaxValue));
        Check(decimal.MaxValue, XmlConvert.ToString(decimal.MaxValue));
        Check(1.2300m, XmlConvert.ToString(1.2300m));
        foreach (float value in new[] { 0f, -0f, 1e-9f, float.Epsilon, float.MaxValue, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            Check(value, XmlConvert.ToString(value));
        foreach (double value in new[] { 0d, -0d, 1e-9d, double.Epsilon, double.MaxValue, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Check(value, XmlConvert.ToString(value));
        foreach (DateTime value in new[] { DateTime.MinValue, DateTime.MaxValue, DateTime.UnixEpoch, new DateTime(2024, 2, 29, 12, 34, 56, DateTimeKind.Local).AddTicks(1234567), new DateTime(2024, 2, 29, 12, 34, 56, DateTimeKind.Unspecified) })
        {
            Check(value, XmlConvert.ToString(value, XmlDateTimeSerializationMode.RoundtripKind));
            DateTime parsed = XmlWeaveScalar.Parse<DateTime>(XmlConvert.ToString(value, XmlDateTimeSerializationMode.RoundtripKind));
            Assert.Equal(value.Kind, parsed.Kind);
        }
        foreach (DateTimeOffset value in new[] { DateTimeOffset.MinValue, DateTimeOffset.MaxValue, DateTimeOffset.UnixEpoch, new DateTimeOffset(2024, 2, 29, 12, 34, 56, TimeSpan.FromHours(5.5)).AddTicks(1234567) })
            Check(value, XmlConvert.ToString(value));
        Check(Guid.Empty, XmlConvert.ToString(Guid.Empty));
        Guid guid = new("01234567-89ab-cdef-0123-456789abcdef");
        Check(guid, XmlConvert.ToString(guid));
        // DateOnly and TimeOnly have no XmlConvert overload; their established wire format is O.
        Check(new DateOnly(2024, 2, 29), "2024-02-29");
        Check(new TimeOnly(12, 34, 56).Add(TimeSpan.FromTicks(1234567)), "12:34:56.1234567");
        Check(DateOnly.MinValue, "0001-01-01");
        Check(TimeOnly.MaxValue, "23:59:59.9999999");
        Span<char> destination = stackalloc char[5];
        Assert.Equal(XmlConvert.ToString(true), XmlWeaveScalar.Format(true, destination).ToString());
        Assert.Equal(XmlConvert.ToString(false), XmlWeaveScalar.Format(false, destination).ToString());
        Assert.True(XmlWeaveScalar.Parse<bool>(" true "));
        Assert.True(XmlWeaveScalar.Parse<bool>("1"));
        Assert.False(XmlWeaveScalar.Parse<bool>("0"));
        Assert.False(XmlWeaveScalar.Parse<bool>("false"));
        Assert.Throws<FormatException>(() => XmlWeaveScalar.Parse<bool>("True"));
        // Generated chars and enums use their numeric representation, never char/enum formatters.
        Check((ushort)'\uFFFF', XmlConvert.ToString((ushort)'\uFFFF'));
        Check((short)ExampleEnum.Value, XmlConvert.ToString((short)ExampleEnum.Value));
    }

    [Fact]
    public void SeededDurationsAndExtremaMatchXmlConvert()
    {
        foreach (TimeSpan value in new[] { TimeSpan.MinValue, TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromTicks(1), TimeSpan.FromDays(1), TimeSpan.FromHours(1), TimeSpan.FromMinutes(1) })
            Check(value, XmlConvert.ToString(value));
        var random = new Random(123);
        for (int i = 0; i < 100; i++)
        {
            long ticks = random.NextInt64();
            if ((i & 1) != 0) ticks = -ticks;
            TimeSpan value = new(ticks);
            Check(value, XmlConvert.ToString(value));
        }
        foreach (string text in new[] { "P1Y2M3DT4H5M6.123456789S", "PT.5S", "PT1.S", "-P13M", "P1Y", " P0D ", "-PT0.0000001S" })
            Assert.Equal(XmlConvert.ToTimeSpan(text), XmlWeaveScalar.Parse<TimeSpan>(text));
        foreach (string text in new[] { "P", "PT", "P1DT", "PT1H1H", "P1S", "P1.5D", "P-1D", "PT.S", "P1D1Y", "P1Q" })
            Assert.Throws<FormatException>(() => XmlWeaveScalar.Parse<TimeSpan>(text));
        Assert.Throws<OverflowException>(() => XmlWeaveScalar.Parse<TimeSpan>("P999999999999999D"));
    }

    private enum ExampleEnum : short { Value = -123 }
    private static void Check<T>(T value, string expected) where T : ISpanFormattable, ISpanParsable<T>
    {
        Span<char> destination = stackalloc char[128];
        Assert.Equal(expected, XmlWeaveScalar.Format(value, destination).ToString());
        Assert.Equal(value, XmlWeaveScalar.Parse<T>(expected));
    }
}
