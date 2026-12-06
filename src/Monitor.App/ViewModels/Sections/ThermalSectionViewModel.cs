using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「温度・ファン」セクション。見出しの警告は冷却異常。</summary>
public sealed class ThermalSectionViewModel : SectionViewModel
{
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    // 温度は低頻度プロバイダが返す同じインスタンスを fast tick にそのまま載せている。参照が変わった時だけ反映する。
    private ThermalSnapshot? _lastThermal;

    internal ThermalSectionViewModel(SidebarContext context)
        : base(context, "thermal")
    {
    }

    private bool _isElevated;
    public bool IsElevated { get => _isElevated; private set => SetProperty(ref _isElevated, value); }

    private bool _isDataAvailable;
    public bool IsDataAvailable { get => _isDataAvailable; private set => SetProperty(ref _isDataAvailable, value); }

    private string _cpuPackageText = "—";
    public string CpuPackageText { get => _cpuPackageText; private set => SetProperty(ref _cpuPackageText, value); }

    private string _cpuPowerText = "—";
    public string CpuPowerText { get => _cpuPowerText; private set => SetProperty(ref _cpuPowerText, value); }

    private string _motherboardText = "—";
    public string MotherboardText { get => _motherboardText; private set => SetProperty(ref _motherboardText, value); }

    private string _vrmText = "—";
    public string VrmText { get => _vrmText; private set => SetProperty(ref _vrmText, value); }

    private IReadOnlyList<SensorRowViewModel> _coreTemperatures = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> CoreTemperatures { get => _coreTemperatures; private set => SetProperty(ref _coreTemperatures, value); }

    private IReadOnlyList<SensorRowViewModel> _otherTemperatures = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> OtherTemperatures { get => _otherTemperatures; private set => SetProperty(ref _otherTemperatures, value); }

    private IReadOnlyList<SensorRowViewModel> _fans = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> Fans { get => _fans; private set => SetProperty(ref _fans, value); }

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Refresh(latest.Thermal);
        }
    }

    internal override void OnAvailabilityChanged(MetricSources changed)
    {
        if ((changed & MetricSources.Thermal) != 0) _lastThermal = null;
    }

    /// <summary>温度のスナップショットの参照が変わったときだけ反映する（冷却異常の警告は折りたたみ中も更新）。</summary>
    internal void ApplyIfChanged(ThermalSnapshot thermal)
    {
        if (!ReferenceEquals(thermal, _lastThermal))
        {
            Refresh(thermal);
        }
    }

    private void Refresh(ThermalSnapshot thermal)
    {
        Apply(thermal);
        _lastThermal = thermal;
    }

    private void Apply(ThermalSnapshot thermal)
    {
        PulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Thermal), ref _wasUnavailable);
        if (IsUnavailable(MetricSources.Thermal))
        {
            Summary = CpuPackageText = CpuPowerText = MotherboardText = VrmText = "—";
            AlertLevel = AlertLevel.None;
            IsElevated = thermal.IsElevated;
            IsDataAvailable = thermal.IsAvailable;
            // 保持しているセンサーの行数・表示条件は変えない。
            CoreTemperatures = BuildSensorRows(thermal.CpuCoreTemperatures, _ => "—");
            OtherTemperatures = BuildSensorRows(thermal.OtherTemperatures, _ => "—");
            Fans = BuildSensorRows(thermal.Fans, _ => "—");
            return;
        }
        AlertLevel = AlertEvaluator.CoolingFault(Context.Thresholds, thermal.CpuPackageTemperatureC, thermal.MotherboardTemperatureC, thermal.Fans);

        if (!thermal.IsElevated)
        {
            Summary = "管理者権限が必要";
        }
        else
        {
            string? cpuPart = thermal.CpuPackageTemperatureC is double cpuTemp
                ? TextInterner.Concat("CPU ", ByteFormatter.Temperature(cpuTemp))
                : null;
            string? mbPart = thermal.MotherboardTemperatureC is double mbTemp
                ? TextInterner.Concat("M/B ", ByteFormatter.Temperature(mbTemp))
                : null;
            Summary = cpuPart is null ? (mbPart ?? "センサー無し") : JoinSummary(cpuPart, mbPart, null);
        }

        if (!IsExpanded)
        {
            return;
        }

        IsElevated = thermal.IsElevated;
        IsDataAvailable = thermal.IsAvailable;

        CpuPackageText = ByteFormatter.Temperature(thermal.CpuPackageTemperatureC);
        CpuPowerText = ByteFormatter.Watts(thermal.CpuPackagePowerWatts);
        MotherboardText = ByteFormatter.Temperature(thermal.MotherboardTemperatureC);
        VrmText = ByteFormatter.Temperature(thermal.VrmTemperatureC);

        CoreTemperatures = BuildSensorRows(thermal.CpuCoreTemperatures, v => ByteFormatter.Temperature(v));
        OtherTemperatures = BuildSensorRows(thermal.OtherTemperatures, v => ByteFormatter.Temperature(v));
        Fans = BuildSensorRows(thermal.Fans, v => ByteFormatter.Rpm((int)Math.Round(v)));
    }

    private static IReadOnlyList<SensorRowViewModel> BuildSensorRows(IReadOnlyList<SensorReading> readings, Func<double, string> formatValue)
    {
        if (readings.Count == 0)
        {
            return Array.Empty<SensorRowViewModel>();
        }

        var rows = new SensorRowViewModel[readings.Count];
        for (int i = 0; i < readings.Count; i++)
        {
            rows[i] = new SensorRowViewModel(readings[i].Name, formatValue(readings[i].Value));
        }

        return rows;
    }
}
