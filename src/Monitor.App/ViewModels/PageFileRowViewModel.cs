using System.Globalization;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>ページファイル一覧の1行分。都度イミュータブルに作り直す（<see cref="MemoryModuleRowViewModel"/> と同じ方針）。</summary>
public sealed class PageFileRowViewModel
{
    public PageFileRowViewModel(PageFileInfo p, bool unavailable = false)
    {
        if (unavailable) { GaugeValue = double.NaN; PathText = PercentText = UsageText = PeakText = "—"; return; }
        PathText = string.IsNullOrWhiteSpace(p.Path) ? "—" : p.Path;
        PercentText = ByteFormatter.Percent(p.UsagePercent);
        GaugeValue = Math.Clamp(p.UsagePercent, 0.0, 100.0);
        UsageText = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"{ToGb(p.UsedBytes):F2} / {ToGb(p.TotalBytes):F2} GB");
        PeakText = TextInterner.Format(CultureInfo.InvariantCulture, $"ピーク {ToGb(p.PeakBytes):F2} GB");
    }

    public string PathText { get; }

    public string PercentText { get; }

    public double GaugeValue { get; }

    public string UsageText { get; }

    public string PeakText { get; }

    private static double ToGb(ulong bytes) => bytes / 1024.0 / 1024.0 / 1024.0;
}
