using System.Globalization;

namespace Monitor.Core.Formatting;

/// <summary>
/// バイト数・転送速度を人間が読みやすい文字列へ整形する。
/// 毎秒呼ばれるので、整形はスタック上のバッファに行い、結果は <see cref="TextInterner"/> で使い回す（B-07）。
/// 表示が前回と同じなら確保せず、バッファに収まらない極端な値だけ従来どおり文字列を作る。
/// </summary>
public static class ByteFormatter
{
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB", "PB"];
    private static readonly string[] ByteRateUnits = ["B/s", "KB/s", "MB/s", "GB/s", "TB/s", "PB/s"];
    private static readonly string[] BitRateUnits = ["bps", "Kbps", "Mbps", "Gbps", "Tbps"];

    /// <summary>例: "1.2 GB"。</summary>
    public static string Bytes(double value) => Format(value, 1024d, ByteUnits);

    /// <summary>例: "1.2 MB/s"。</summary>
    public static string BytesPerSec(double value) => Format(value, 1024d, ByteRateUnits);

    /// <summary>使用量/合計量を単位を共有して整形する。例: "1.4 / 2.0 TB"。
    /// <see cref="Bytes"/> をそれぞれ独立に2回呼ぶと単位が値ごとに選ばれてしまい "1.4 TB / 2.0 TB" のように
    /// 単位が重複表示される。合計側の値で単位（桁）を決め、使用量も同じ単位に合わせて整形する。</summary>
    public static string BytesPair(double used, double total)
    {
        double scaledTotal = Normalize(total);
        int unitIndex = 0;

        while (scaledTotal >= 1024d && unitIndex < ByteUnits.Length - 1)
        {
            scaledTotal /= 1024d;
            unitIndex++;
        }

        double scaledUsed = Normalize(used) / Math.Pow(1024d, unitIndex);

        // Format と同じ小数桁ルール: 生バイト(unitIndex==0)は整数、換算後は10未満なら小数1桁、それ以外は0桁。
        int decimals = unitIndex == 0 ? 0 : (scaledTotal < 10d ? 1 : 0);
        string format = decimals == 0 ? "F0" : "F1";

        Span<char> buffer = stackalloc char[BufferLength];
        int written = 0;
        if (scaledUsed.TryFormat(buffer, out int usedLength, format, CultureInfo.InvariantCulture))
        {
            written = usedLength;
            if (TryAppend(buffer, ref written, " / ")
                && AppendFormatted(buffer, ref written, scaledTotal, format)
                && TryAppend(buffer, ref written, " ")
                && TryAppend(buffer, ref written, ByteUnits[unitIndex]))
            {
                return TextInterner.Get(buffer[..written]);
            }
        }

        return $"{scaledUsed.ToString(format, CultureInfo.InvariantCulture)} / {scaledTotal.ToString(format, CultureInfo.InvariantCulture)} {ByteUnits[unitIndex]}";
    }

    /// <summary>バイト/秒を bps 換算して整形する。例: "842 Mbps"。</summary>
    public static string Bits(double bytesPerSec)
    {
        double bitsPerSec = Normalize(bytesPerSec) * 8d;
        return Format(bitsPerSec, 1000d, BitRateUnits);
    }

    /// <summary>例: "51°C"。null なら "—"。</summary>
    public static string Temperature(double? c) =>
        c.HasValue ? WithSuffix(c.Value, "F0", "°C") : "—";

    /// <summary>1000以上なら "3.70 GHz"、未満なら "850 MHz"。</summary>
    public static string Clock(double mhz)
    {
        double normalized = Normalize(mhz);
        return normalized >= 1000d
            ? WithSuffix(normalized / 1000d, "F2", " GHz")
            : WithSuffix(normalized, "F0", " MHz");
    }

    /// <summary>例: "80.7 W"。null なら "—"。</summary>
    public static string Watts(double? w) =>
        w.HasValue ? WithSuffix(w.Value, "F1", " W") : "—";

    /// <summary>小数なしのワット。例: "81 W"（GPU の折りたたみ要約用）。</summary>
    public static string WholeWatts(double w) => WithSuffix(w, "F0", " W");

    /// <summary>例: "1420 rpm"。null なら "—"。</summary>
    public static string Rpm(int? rpm)
    {
        if (!rpm.HasValue)
        {
            return "—";
        }

        Span<char> buffer = stackalloc char[BufferLength];
        int written = 0;
        if (rpm.Value.TryFormat(buffer, out int length, default, CultureInfo.InvariantCulture))
        {
            written = length;
            if (TryAppend(buffer, ref written, " rpm"))
            {
                return TextInterner.Get(buffer[..written]);
            }
        }

        return $"{rpm.Value.ToString(CultureInfo.InvariantCulture)} rpm";
    }

    /// <summary>例: "72%"。</summary>
    public static string Percent(double v) => WithSuffix(Normalize(v), "F0", "%");

    private static string Format(double value, double baseValue, string[] units)
    {
        double scaled = Normalize(value);
        int unitIndex = 0;

        while (scaled >= baseValue && unitIndex < units.Length - 1)
        {
            scaled /= baseValue;
            unitIndex++;
        }

        // 先頭の単位（未換算の生の値）は小数を出さず、換算後は 10 未満なら小数1桁、それ以外は0桁。
        int decimals = unitIndex == 0 ? 0 : (scaled < 10d ? 1 : 0);
        string format = decimals == 0 ? "F0" : "F1";

        return WithSuffix(scaled, format, " ", units[unitIndex]);
    }

    /// <summary>スタック上のバッファの長さ。ここに収まらない（桁数の極端に大きい）値は文字列を直接作る。</summary>
    private const int BufferLength = 64;

    /// <summary><paramref name="value"/> を <paramref name="format"/> で整形し、<paramref name="suffix1"/> と
    /// <paramref name="suffix2"/> を続けた文字列。確保しない経路が基本で、収まらない値だけ従来と同じ連結で作る。</summary>
    private static string WithSuffix(double value, string format, string suffix1, string suffix2 = "")
    {
        Span<char> buffer = stackalloc char[BufferLength];
        if (value.TryFormat(buffer, out int written, format, CultureInfo.InvariantCulture)
            && TryAppend(buffer, ref written, suffix1)
            && TryAppend(buffer, ref written, suffix2))
        {
            return TextInterner.Get(buffer[..written]);
        }

        return string.Concat(value.ToString(format, CultureInfo.InvariantCulture), suffix1, suffix2);
    }

    private static bool AppendFormatted(Span<char> buffer, ref int written, double value, string format)
    {
        if (!value.TryFormat(buffer[written..], out int length, format, CultureInfo.InvariantCulture))
        {
            return false;
        }

        written += length;
        return true;
    }

    private static bool TryAppend(Span<char> buffer, ref int written, string text)
    {
        if (!text.AsSpan().TryCopyTo(buffer[written..]))
        {
            return false;
        }

        written += text.Length;
        return true;
    }

    private static double Normalize(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
        {
            return 0d;
        }

        return value;
    }
}
