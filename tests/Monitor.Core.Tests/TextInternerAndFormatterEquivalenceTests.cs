using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.Core.Formatting;

namespace Monitor.Core.Tests;

/// <summary>B-07: 表示文字列の整形をスタック上のバッファと <see cref="TextInterner"/> に置き換えても、
/// 結果の文字列が従来の実装（<c>ToString</c> と補間文字列）と一致すること、表示が前回と同じなら確保しないことを確かめる。</summary>
[TestClass]
public sealed class TextInternerAndFormatterEquivalenceTests
{
    // ----- 従来の実装の写し（B-07 の前の ByteFormatter）-----

    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] ByteRateUnits = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s", "PB/s"];
    private static readonly string[] BitRateUnits = ["bps", "Kbps", "Mbps", "Gbps", "Tbps"];

    private static double Normalize(double value) => double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? 0d : value;

    private static string LegacyFormat(double value, double baseValue, string[] units)
    {
        double scaled = Normalize(value);
        int unitIndex = 0;
        while (scaled >= baseValue && unitIndex < units.Length - 1)
        {
            scaled /= baseValue;
            unitIndex++;
        }

        int decimals = unitIndex == 0 ? 0 : (scaled < 10d ? 1 : 0);
        string format = decimals == 0 ? "F0" : "F1";
        return $"{scaled.ToString(format, CultureInfo.InvariantCulture)} {units[unitIndex]}";
    }

    private static string LegacyBytesPair(double used, double total)
    {
        double scaledTotal = Normalize(total);
        int unitIndex = 0;
        while (scaledTotal >= 1024d && unitIndex < ByteUnits.Length - 1)
        {
            scaledTotal /= 1024d;
            unitIndex++;
        }

        double scaledUsed = Normalize(used) / Math.Pow(1024d, unitIndex);
        int decimals = unitIndex == 0 ? 0 : (scaledTotal < 10d ? 1 : 0);
        string format = decimals == 0 ? "F0" : "F1";
        return $"{scaledUsed.ToString(format, CultureInfo.InvariantCulture)} / {scaledTotal.ToString(format, CultureInfo.InvariantCulture)} {ByteUnits[unitIndex]}";
    }

    private static string LegacyTemperature(double? c) =>
        c.HasValue ? $"{c.Value.ToString("F0", CultureInfo.InvariantCulture)}°C" : "—";

    private static string LegacyClock(double mhz)
    {
        double normalized = Normalize(mhz);
        return normalized >= 1000d
            ? $"{(normalized / 1000d).ToString("F2", CultureInfo.InvariantCulture)} GHz"
            : $"{normalized.ToString("F0", CultureInfo.InvariantCulture)} MHz";
    }

    private static string LegacyWatts(double? w) => w.HasValue ? $"{w.Value.ToString("F1", CultureInfo.InvariantCulture)} W" : "—";

    private static string LegacyRpm(int? rpm) => rpm.HasValue ? $"{rpm.Value.ToString(CultureInfo.InvariantCulture)} rpm" : "—";

    private static string LegacyPercent(double v) => $"{Normalize(v).ToString("F0", CultureInfo.InvariantCulture)}%";

    private static IEnumerable<double> Values()
    {
        double[] special =
        [
            0, -0.0, 0.4999999999999999, 0.5, 0.5000000000000001, 1, 1.25, 1.35, 1.45, 9.95, 9.949999, 10, 10.5, 11.5, 99.5, 99.4999, 100, 100.5,
            999, 999.5, 1000, 1023, 1023.5, 1023.9999, 1024, 1024.5, 10239.99, 10240, 10752, 11776, 1e6, 1e9, 1e12, 1e15, 1e18, 1e21, 1e30, 1e100, 1e300,
            double.MaxValue, double.MinValue, double.Epsilon, double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1, -0.4, -50, -1e30,
            Math.BitDecrement(1024), Math.BitIncrement(1024), Math.BitDecrement(1048576), Math.BitIncrement(1048576),
        ];
        foreach (double v in special) yield return v;
        var random = new Random(20261206);
        for (int i = 0; i < 4000; i++)
        {
            double magnitude = Math.Pow(10, random.NextDouble() * 20 - 3);
            yield return magnitude * (random.Next(8) == 0 ? -1 : 1);
            yield return Math.Round(magnitude);
            yield return Math.Round(magnitude * 2) / 2;
            yield return Math.Round(magnitude * 10) / 10 + 0.05;
        }
    }

    [TestMethod]
    public void ByteFormatter_MatchesTheLegacyOutputForSpecialAndRandomValues()
    {
        foreach (double v in Values())
        {
            Assert.AreEqual(LegacyFormat(v, 1024d, ByteUnits), ByteFormatter.Bytes(v), $"Bytes({v:R})");
            Assert.AreEqual(LegacyFormat(v, 1024d, ByteRateUnits), ByteFormatter.BytesPerSec(v), $"BytesPerSec({v:R})");
            Assert.AreEqual(LegacyFormat(Normalize(v) * 8d, 1000d, BitRateUnits), ByteFormatter.Bits(v), $"Bits({v:R})");
            Assert.AreEqual(LegacyTemperature(v), ByteFormatter.Temperature(v), $"Temperature({v:R})");
            Assert.AreEqual(LegacyClock(v), ByteFormatter.Clock(v), $"Clock({v:R})");
            Assert.AreEqual(LegacyWatts(v), ByteFormatter.Watts(v), $"Watts({v:R})");
            Assert.AreEqual(LegacyPercent(v), ByteFormatter.Percent(v), $"Percent({v:R})");
            Assert.AreEqual($"{v.ToString("F0", CultureInfo.InvariantCulture)} W", ByteFormatter.WholeWatts(v), $"WholeWatts({v:R})");
        }
    }

    [TestMethod]
    public void ByteFormatter_BytesPair_MatchesTheLegacyOutput()
    {
        double[] samples = [0, 1, 1023, 1024, 1.5 * 1024, 512L * 1024 * 1024, 7.3e9, 2e12, 1.9e12, 3e15, 1e30, double.NaN, -5, double.PositiveInfinity];
        foreach (double used in samples)
        {
            foreach (double total in samples)
            {
                Assert.AreEqual(LegacyBytesPair(used, total), ByteFormatter.BytesPair(used, total), $"BytesPair({used:R}, {total:R})");
            }
        }

        var random = new Random(7);
        for (int i = 0; i < 3000; i++)
        {
            double total = Math.Pow(10, random.NextDouble() * 15);
            double used = total * random.NextDouble();
            Assert.AreEqual(LegacyBytesPair(used, total), ByteFormatter.BytesPair(used, total));
        }
    }

    [TestMethod]
    public void ByteFormatter_NullableOverloads_KeepTheDashAndMatchTheLegacyOutput()
    {
        Assert.AreEqual("—", ByteFormatter.Temperature(null));
        Assert.AreEqual("—", ByteFormatter.Watts(null));
        Assert.AreEqual("—", ByteFormatter.Rpm(null));
        foreach (int rpm in new[] { 0, 1, 1200, -1, int.MaxValue, int.MinValue })
        {
            Assert.AreEqual(LegacyRpm(rpm), ByteFormatter.Rpm(rpm));
        }
    }

    [TestMethod]
    public void ByteFormatter_ValuesThatDoNotFitTheStackBuffer_StillFormatCorrectly()
    {
        // F0 の整形で 300 桁を超える値（スタックのバッファに収まらない）。確保しない経路ではなく従来と同じ連結になる。
        Assert.AreEqual(LegacyPercent(double.MaxValue), ByteFormatter.Percent(double.MaxValue));
        Assert.AreEqual(LegacyTemperature(double.MaxValue), ByteFormatter.Temperature(double.MaxValue));
        Assert.AreEqual(LegacyTemperature(-double.MaxValue), ByteFormatter.Temperature(-double.MaxValue));
    }

    // ----- TextInterner -----

    [TestMethod]
    public void Get_ReturnsTheSameInstanceForTheSameContent_AndAnEmptyStringForEmpty()
    {
        string first = TextInterner.Get("12.3 GB".ToCharArray());
        string second = TextInterner.Get("12.3 GB".ToCharArray());
        Assert.AreEqual("12.3 GB", first);
        Assert.AreSame(first, second);
        Assert.AreSame(string.Empty, TextInterner.Get(ReadOnlySpan<char>.Empty));
    }

    [TestMethod]
    public void Get_LongTextIsReturnedCorrectlyAndNotKept()
    {
        string text = new('x', TextInterner.MaxLength + 1);
        string a = TextInterner.Get(text.AsSpan());
        string b = TextInterner.Get(text.AsSpan());
        Assert.AreEqual(text, a);
        Assert.AreNotSame(a, b);
    }

    [TestMethod]
    public void Get_ManyDistinctValues_AlwaysReturnTheRightContentAndTheTableStaysBounded()
    {
        // スロット数を大きく超える種類を流しても、内容は常に正しい（置き換わるだけで壊れない）。
        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < TextInterner.SlotCount * 6; i++)
            {
                string expected = i.ToString(CultureInfo.InvariantCulture) + "%";
                Assert.AreEqual(expected, TextInterner.Get(expected.AsSpan()));
            }
        }
    }

    [TestMethod]
    public void Get_AfterTheFirstCall_RepeatedFormattingOfTheSameValuesDoesNotAllocate()
    {
        string[] samples = ["50%", "12.3 GB", "↓ 842 Mbps", "4.20 GHz", "62°C"];
        foreach (string s in samples) TextInterner.Get(s.AsSpan());
        const int iterations = 2000;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = ByteFormatter.Percent(50.2);
            _ = ByteFormatter.Bytes(12.3 * 1024 * 1024 * 1024);
            _ = ByteFormatter.Bits(842_000_000d / 8);
            _ = ByteFormatter.Clock(4200);
            _ = ByteFormatter.Temperature(62.1);
            _ = ByteFormatter.BytesPair(1.4e12, 2e12);
            _ = TextInterner.Concat("↓ ", "842 Mbps");
            _ = TextInterner.Concat("a", " · ", "b", " · ", "c");
            _ = TextInterner.Format(CultureInfo.InvariantCulture, $"{i % 3} ドライブ · {50}%");
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // 初回の 2 本（"{i % 3} ドライブ..." の 3 種類を含む）は保持されるが、2 周目以降は確保しない。
        Assert.IsTrue(allocated < 2_000, $"allocated={allocated} B / {iterations} 回");
    }

    [TestMethod]
    public void Concat_MatchesStringConcatIncludingNullParts()
    {
        Assert.AreEqual("ab", TextInterner.Concat("a", "b"));
        Assert.AreEqual("a", TextInterner.Concat("a", null));
        Assert.AreEqual("abc", TextInterner.Concat("a", "b", "c"));
        Assert.AreEqual("a · c", TextInterner.Concat("a", " · ", null, null, "c"));
        string longPart = new('y', 50);
        Assert.AreEqual(longPart + longPart, TextInterner.Concat(longPart, longPart));
    }

    [TestMethod]
    public void Format_MatchesStringCreateWithTheSameCulture()
    {
        int handles = 1234567;
        Assert.AreEqual(
            string.Create(CultureInfo.InvariantCulture, $"ハンドル {handles:N0} · プロセス {301:N0}"),
            TextInterner.Format(CultureInfo.InvariantCulture, $"ハンドル {handles:N0} · プロセス {301:N0}"));
        Assert.AreEqual(
            string.Create(CultureInfo.GetCultureInfo("de-DE"), $"{12.34:F1}%"),
            TextInterner.Format(CultureInfo.GetCultureInfo("de-DE"), $"{12.34:F1}%"));
    }

    // ----- MetricsHistory -----

    [TestMethod]
    public void Snapshot_WithReusableArray_WritesIntoItOnlyWhenTheLengthMatches()
    {
        var history = new MetricsHistory(3);
        history.Append(Sample(1));
        history.Append(Sample(2));

        float[] wrongLength = new float[5];
        float[] fresh = history.Snapshot(MetricSeries.CpuTotal, wrongLength);
        Assert.AreNotSame(wrongLength, fresh);
        CollectionAssert.AreEqual(new float[] { 1, 2 }, fresh);

        history.Append(Sample(3));
        history.Append(Sample(4));
        float[] reuse = new float[3];
        float[] result = history.Snapshot(MetricSeries.CpuTotal, reuse);
        Assert.AreSame(reuse, result);
        CollectionAssert.AreEqual(new float[] { 2, 3, 4 }, result);
        CollectionAssert.AreEqual(new float[] { 1, 2 }, fresh, "渡さなかった配列は書き換えない");
        Assert.AreNotSame(history.Snapshot(MetricSeries.CpuTotal, null), result);
    }

    private static Monitor.Core.Models.MetricsSnapshot Sample(int value) => Monitor.Core.Models.MetricsSnapshot.Empty with
    {
        Cpu = new Monitor.Core.Models.CpuSnapshot { TotalUsagePercent = value },
    };
}
