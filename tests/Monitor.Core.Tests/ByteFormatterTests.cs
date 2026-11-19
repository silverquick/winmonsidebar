using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Formatting;

namespace Monitor.Core.Tests;

[TestClass]
public sealed class ByteFormatterTests
{
    [TestMethod]
    [DataRow(0, "0 B")]
    [DataRow(1023, "1023 B")]
    [DataRow(1024, "1.0 KB")]
    [DataRow(1025, "1.0 KB")]
    [DataRow(1048576, "1.0 MB")]
    [DataRow(1073741824, "1.0 GB")]
    [DataRow(1099511627776d, "1.0 TB")]
    [DataRow(1125899906842624d, "1.0 PB")]
    [DataRow(1152921504606846976d, "1024 PB")]
    public void Bytes_UsesBinaryUnitsAndCapsAtPetabytes(double bytes, string expected)
    {
        Assert.AreEqual(expected, ByteFormatter.Bytes(bytes));
        Assert.AreEqual(expected + "/s", ByteFormatter.BytesPerSec(bytes));
    }

    [TestMethod]
    public void Bytes_ImmediatelyBelowAndAboveEachUnitBoundary_SelectsUnitBeforeRounding()
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double boundary = 1;
        for (int unit = 1; unit < units.Length; unit++)
        {
            boundary *= 1024;
            double below = Math.BitDecrement(boundary);
            double above = Math.BitIncrement(boundary);
            Assert.AreEqual($"1024 {units[unit - 1]}", ByteFormatter.Bytes(below));
            Assert.AreEqual($"1.0 {units[unit]}", ByteFormatter.Bytes(above));
        }
    }

    [TestMethod]
    [DataRow(1.25, "1 B")]
    [DataRow(1.75, "2 B")]
    [DataRow(1280, "1.2 KB")]
    [DataRow(1792, "1.8 KB")]
    [DataRow(10112, "9.9 KB")]
    [DataRow(10240, "10 KB")]
    [DataRow(10752, "10 KB")]
    [DataRow(11776, "12 KB")]
    public void Bytes_RoundsToEvenAndChangesPrecisionAtTen(double bytes, string expected) =>
        Assert.AreEqual(expected, ByteFormatter.Bytes(bytes));

    [TestMethod]
    [DataRow(124.875, "999 bps")]
    [DataRow(125, "1.0 Kbps")]
    [DataRow(125000, "1.0 Mbps")]
    [DataRow(125000000, "1.0 Gbps")]
    [DataRow(125000000000d, "1.0 Tbps")]
    [DataRow(125000000000000d, "1000 Tbps")]
    public void Bits_ConvertsBytesToBitsAndUsesDecimalUnits(double bytesPerSec, string expected) =>
        Assert.AreEqual(expected, ByteFormatter.Bits(bytesPerSec));

    [TestMethod]
    [DataRow(-1d)]
    [DataRow(double.NaN)]
    [DataRow(double.PositiveInfinity)]
    [DataRow(double.NegativeInfinity)]
    public void InvalidNonnegativeValues_NormalizeToZero(double value)
    {
        Assert.AreEqual("0 B", ByteFormatter.Bytes(value));
        Assert.AreEqual("0 B/s", ByteFormatter.BytesPerSec(value));
        Assert.AreEqual("0 bps", ByteFormatter.Bits(value));
        Assert.AreEqual("0 / 0 B", ByteFormatter.BytesPair(value, value));
        Assert.AreEqual("0 MHz", ByteFormatter.Clock(value));
        Assert.AreEqual("0%", ByteFormatter.Percent(value));
    }

    [TestMethod]
    [DataRow(512, 1023, "512 / 1023 B")]
    [DataRow(512, 1024, "0.5 / 1.0 KB")]
    [DataRow(1536, 2048, "1.5 / 2.0 KB")]
    [DataRow(1536, 10240, "2 / 10 KB")]
    [DataRow(1024, 1048576, "0.0 / 1.0 MB")]
    public void BytesPair_TotalDeterminesSharedUnitAndPrecision(double used, double total, string expected) =>
        Assert.AreEqual(expected, ByteFormatter.BytesPair(used, total));

    [TestMethod]
    public void OtherFormats_RoundAndDisplayMissingSensors()
    {
        Assert.AreEqual("—", ByteFormatter.Temperature(null));
        Assert.AreEqual("—", ByteFormatter.Watts(null));
        Assert.AreEqual("—", ByteFormatter.Rpm(null));
        Assert.AreEqual("50°C", ByteFormatter.Temperature(50.5));
        Assert.AreEqual("80.2 W", ByteFormatter.Watts(80.25));
        Assert.AreEqual("1420 rpm", ByteFormatter.Rpm(1420));
        Assert.AreEqual("72%", ByteFormatter.Percent(72.5));
        Assert.AreEqual("999 MHz", ByteFormatter.Clock(999));
        Assert.AreEqual("1.00 GHz", ByteFormatter.Clock(1000));
        Assert.AreEqual("3.75 GHz", ByteFormatter.Clock(3750));
    }

    [TestMethod]
    public void Formats_UseInvariantCulture()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.AreEqual("1.5 KB", ByteFormatter.Bytes(1536));
            Assert.AreEqual("1.5 KB/s", ByteFormatter.BytesPerSec(1536));
            Assert.AreEqual("1.5 Kbps", ByteFormatter.Bits(187.5));
            Assert.AreEqual("1.5 / 2.0 KB", ByteFormatter.BytesPair(1536, 2048));
            Assert.AreEqual("3.75 GHz", ByteFormatter.Clock(3750));
            Assert.AreEqual("80.5 W", ByteFormatter.Watts(80.5));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}
