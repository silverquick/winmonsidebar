using System.Globalization;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「GPU」セクション。表示するのは先頭のアダプター。</summary>
public sealed class GpuSectionViewModel : SectionViewModel
{
    private float[]? _sparklineSpare;
    private float[]? _temperatureSparklineSpare;
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない

    internal GpuSectionViewModel(SidebarContext context)
        : base(context, "gpu")
    {
    }

    private string _adapterNameText = string.Empty;
    public string AdapterNameText { get => _adapterNameText; private set => SetProperty(ref _adapterNameText, value); }

    private string _usageText = "0%";
    public string UsageText { get => _usageText; private set => SetProperty(ref _usageText, value); }

    private string _coreClockText = "—";
    public string CoreClockText { get => _coreClockText; private set => SetProperty(ref _coreClockText, value); }

    private double _gaugeValue;
    public double GaugeValue { get => _gaugeValue; private set => SetProperty(ref _gaugeValue, value); }

    private float[] _sparkline = Array.Empty<float>();
    public float[] Sparkline { get => _sparkline; private set => SetProperty(ref _sparkline, value); }

    private double _engine3DValue;
    public double Engine3DValue { get => _engine3DValue; private set => SetProperty(ref _engine3DValue, value); }

    private double _copyValue;
    public double CopyValue { get => _copyValue; private set => SetProperty(ref _copyValue, value); }

    private double _videoValue;
    public double VideoValue { get => _videoValue; private set => SetProperty(ref _videoValue, value); }

    private double _computeValue;
    public double ComputeValue { get => _computeValue; private set => SetProperty(ref _computeValue, value); }

    // GPU 温度・ホットスポット温度は StatRow 1 行（"温度 / HS"）に統合して表示する。
    private string _temperatureHotspotText = "—";
    public string TemperatureHotspotText { get => _temperatureHotspotText; private set => SetProperty(ref _temperatureHotspotText, value); }

    private string _fanText = "—";
    public string FanText { get => _fanText; private set => SetProperty(ref _fanText, value); }

    private string _powerText = "—";
    public string PowerText { get => _powerText; private set => SetProperty(ref _powerText, value); }

    private string _memoryClockText = "—";
    public string MemoryClockText { get => _memoryClockText; private set => SetProperty(ref _memoryClockText, value); }

    private string _vramText = string.Empty;
    public string VramText { get => _vramText; private set => SetProperty(ref _vramText, value); }

    private double _vramGaugeValue;
    public double VramGaugeValue { get => _vramGaugeValue; private set => SetProperty(ref _vramGaugeValue, value); }

    private float[] _temperatureSparkline = Array.Empty<float>();
    public float[] TemperatureSparkline { get => _temperatureSparkline; private set => SetProperty(ref _temperatureSparkline, value); }

    // GPU 温度の警告レベル。TemperatureHotspotText はコア温度とホットスポット温度を1行に統合しているため、
    // 値用のレベルもコア/ホットスポットそれぞれの判定の高い方にする。このセクションで判定している警告は
    // この2つだけなので、セクション見出し用（AlertLevel）も同じ値になる。
    private AlertLevel _temperatureAlertLevel;
    public AlertLevel TemperatureAlertLevel { get => _temperatureAlertLevel; private set => SetProperty(ref _temperatureAlertLevel, value); }

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Apply(latest.Gpu);
        }
    }

    internal void Apply(GpuSnapshot gpu)
    {
        if (IsUnavailable(MetricSources.Gpu))
        {
            PulseSuppressed = NextPulseSuppressed(true, ref _wasUnavailable);
            Summary = AdapterNameText = UsageText = CoreClockText = TemperatureHotspotText = FanText = PowerText = MemoryClockText = VramText = "—";
            GaugeValue = Engine3DValue = CopyValue = VideoValue = ComputeValue = VramGaugeValue = double.NaN;
            Sparkline = TemperatureSparkline = Array.Empty<float>(); TemperatureAlertLevel = AlertLevel = AlertLevel.None;
            return;
        }

        GpuAdapterSnapshot adapter = gpu.Adapters.Count > 0 ? gpu.Adapters[0] : GpuAdapterSnapshot.Empty;

        PulseSuppressed = NextPulseSuppressed(adapter.TemperatureC is null && adapter.HotspotTemperatureC is null, ref _wasUnavailable);

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        AlertLevel coreLevel = AlertEvaluator.GpuCoreTemperature(Context.Thresholds, adapter.TemperatureC);
        AlertLevel hotspotLevel = AlertEvaluator.GpuHotspotTemperature(Context.Thresholds, adapter.HotspotTemperatureC);
        TemperatureAlertLevel = MaxLevel(coreLevel, hotspotLevel);
        AlertLevel = TemperatureAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        Summary = JoinSummary(
            ByteFormatter.Percent(gpu.TotalUsagePercent),
            adapter.TemperatureC is double summaryTemp ? ByteFormatter.Temperature(summaryTemp) : null,
            adapter.PowerWatts is double summaryPower ? ByteFormatter.WholeWatts(summaryPower) : null);

        if (!IsExpanded)
        {
            return;
        }

        AdapterNameText = string.IsNullOrWhiteSpace(adapter.Name) ? "GPU" : adapter.Name;
        UsageText = ByteFormatter.Percent(gpu.TotalUsagePercent);
        CoreClockText = FormatClockOrDash(adapter.CoreClockMhz);
        GaugeValue = gpu.TotalUsagePercent;
        Sparkline = Context.NextSparkline(MetricSeries.GpuTotal, _sparkline, ref _sparklineSpare);
        Engine3DValue = adapter.Engine3DPercent;
        CopyValue = adapter.EngineCopyPercent;
        VideoValue = adapter.EngineVideoPercent;
        ComputeValue = adapter.EngineComputePercent;

        TemperatureHotspotText = FormatTemperaturePair(adapter.TemperatureC, adapter.HotspotTemperatureC);
        FanText = FormatFan(adapter.FanPercent, adapter.FanRpm);
        PowerText = FormatPower(adapter.PowerWatts, adapter.PowerLimitWatts);
        MemoryClockText = FormatClockOrDash(adapter.MemoryClockMhz);

        VramText = TextInterner.Concat(
            ByteFormatter.Bytes(adapter.DedicatedUsedBytes), " / ", ByteFormatter.Bytes(adapter.DedicatedTotalBytes));
        VramGaugeValue = adapter.DedicatedTotalBytes > 0
            ? (double)adapter.DedicatedUsedBytes / adapter.DedicatedTotalBytes * 100.0
            : 0.0;

        TemperatureSparkline = Context.NextSparkline(MetricSeries.GpuTemperature, _temperatureSparkline, ref _temperatureSparklineSpare);
    }

    private static string FormatClockOrDash(double? mhz) => mhz is double v && v > 0 ? ByteFormatter.Clock(v) : "—";

    /// <summary>GPU コア温度とホットスポット温度を "62 / 71 °C" のように1つのStatRowへ統合する。
    /// 単位は末尾に1回だけ付ける。片方だけ取得できない場合は
    /// <see cref="ByteFormatter.Temperature"/> と同じ表記（値単独 or "—"）にフォールバックし、
    /// "62 / — °C" のような不自然な表示にはしない。</summary>
    private static string FormatTemperaturePair(double? primary, double? hotspot)
    {
        if (primary is not double t)
        {
            // 本体温度が取れなければホットスポットだけを表示する（両方 null なら "—"）。
            return ByteFormatter.Temperature(hotspot);
        }

        if (hotspot is not double hs)
        {
            return ByteFormatter.Temperature(t);
        }

        return TextInterner.Format(CultureInfo.InvariantCulture, $"{t:F0} / {hs:F0} °C");
    }

    private static string FormatFan(double? percent, int? rpm)
    {
        string? p = percent is double pv ? ByteFormatter.Percent(pv) : null;
        string? r = rpm is int rv ? ByteFormatter.Rpm(rv) : null;

        if (p is null && r is null)
        {
            return "—";
        }

        if (p is null)
        {
            return r!;
        }

        if (r is null)
        {
            return p!;
        }

        return TextInterner.Concat(p, SummarySeparator, r);
    }

    private static string FormatPower(double? watts, double? limitWatts)
    {
        if (watts is not double w)
        {
            return "—";
        }

        return limitWatts is double lim
            ? TextInterner.Format(CultureInfo.InvariantCulture, $"{w:F1} / {lim:F1} W")
            : TextInterner.Format(CultureInfo.InvariantCulture, $"{w:F1} W");
    }
}
