using System.Globalization;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「CPU」セクション。展開状態に合わせて Hub のコアごとの詳細の計測を切り替える。</summary>
public sealed class CpuSectionViewModel : SectionViewModel
{
    private float[]? _sparklineSpare;
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない

    internal CpuSectionViewModel(SidebarContext context)
        : base(context, "cpu")
    {
        Context.Hub.SetCpuDetailSamplingEnabled(IsExpanded);
    }

    private string _modelText = string.Empty;
    public string ModelText { get => _modelText; private set => SetProperty(ref _modelText, value); }

    private string _usageText = "0%";
    public string UsageText { get => _usageText; private set => SetProperty(ref _usageText, value); }

    private string _currentClockText = string.Empty;
    public string CurrentClockText { get => _currentClockText; private set => SetProperty(ref _currentClockText, value); }

    private double _gaugeValue;
    public double GaugeValue { get => _gaugeValue; private set => SetProperty(ref _gaugeValue, value); }

    private float[] _sparkline = Array.Empty<float>();
    public float[] Sparkline { get => _sparkline; private set => SetProperty(ref _sparkline, value); }

    private IReadOnlyList<double> _coreValues = Array.Empty<double>();
    public IReadOnlyList<double> CoreValues { get => _coreValues; private set => SetProperty(ref _coreValues, value); }

    private string _coreCountText = string.Empty;
    public string CoreCountText { get => _coreCountText; private set => SetProperty(ref _coreCountText, value); }

    private string _temperatureText = "—";
    public string TemperatureText { get => _temperatureText; private set => SetProperty(ref _temperatureText, value); }

    private string _powerText = "—";
    public string PowerText { get => _powerText; private set => SetProperty(ref _powerText, value); }

    // CPU 温度の警告レベル。このセクションで判定している警告はこれ1つだけなので、
    // 値用（TemperatureAlertLevel）とセクション見出し用（AlertLevel）は常に同じ値になる。
    private AlertLevel _temperatureAlertLevel;
    public AlertLevel TemperatureAlertLevel { get => _temperatureAlertLevel; private set => SetProperty(ref _temperatureAlertLevel, value); }

    private protected override void OnExpandedChanged(bool expanded)
    {
        Context.Hub.SetCpuDetailSamplingEnabled(expanded);

        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Apply(latest.Cpu, latest.Thermal);
        }
    }

    internal void Apply(CpuSnapshot cpu, ThermalSnapshot thermal)
    {
        if (IsUnavailable(MetricSources.Cpu))
        {
            PulseSuppressed = NextPulseSuppressed(true, ref _wasUnavailable);
            Summary = ModelText = UsageText = CurrentClockText = CoreCountText = TemperatureText = PowerText = "—";
            GaugeValue = double.NaN; CoreValues = Array.Empty<double>(); Sparkline = Array.Empty<float>();
            TemperatureAlertLevel = AlertLevel = AlertLevel.None;
            return;
        }

        if (IsUnavailable(MetricSources.Thermal)) thermal = ThermalSnapshot.Empty;
        double effectiveClock = cpu.CurrentClockMhz > 0 ? cpu.CurrentClockMhz : cpu.BaseClockMhz;

        // CpuSnapshot.PackageTemperatureC/PackagePowerWatts は CpuProvider の範囲外で常に null。
        // 実体は ThermalSnapshot（LibreHardwareMonitor、管理者時のみ）から合成する。
        double? packageTemp = cpu.PackageTemperatureC ?? thermal.CpuPackageTemperatureC;

        // 温度が取れない間（Thermal の取得不能を含む）と、その復帰の最初の更新は発報としない（レベルより先に更新する）。
        PulseSuppressed = NextPulseSuppressed(packageTemp is null, ref _wasUnavailable);

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        TemperatureAlertLevel = AlertEvaluator.CpuTemperature(Context.Thresholds, packageTemp);
        AlertLevel = TemperatureAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        Summary = JoinSummary(
            ByteFormatter.Percent(cpu.TotalUsagePercent),
            effectiveClock > 0 ? ByteFormatter.Clock(effectiveClock) : null,
            packageTemp is double summaryTemp ? ByteFormatter.Temperature(summaryTemp) : null);

        if (!IsExpanded)
        {
            return;
        }

        ModelText = string.IsNullOrWhiteSpace(cpu.ModelName) ? "CPU" : cpu.ModelName;
        UsageText = ByteFormatter.Percent(cpu.TotalUsagePercent);
        GaugeValue = cpu.TotalUsagePercent;
        CoreValues = cpu.PerCoreUsagePercent;
        Sparkline = Context.NextSparkline(MetricSeries.CpuTotal, _sparkline, ref _sparklineSpare);

        CurrentClockText = effectiveClock > 0 ? ByteFormatter.Clock(effectiveClock) : "—";

        CoreCountText = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"{cpu.PhysicalCoreCount}C / {cpu.LogicalCoreCount}T · ベース {ByteFormatter.Clock(cpu.BaseClockMhz)}");

        double? packagePower = cpu.PackagePowerWatts ?? thermal.CpuPackagePowerWatts;
        TemperatureText = ByteFormatter.Temperature(packageTemp);
        PowerText = ByteFormatter.Watts(packagePower);
    }
}
