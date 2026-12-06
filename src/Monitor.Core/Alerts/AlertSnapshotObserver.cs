using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// 公開されたスナップショット（各レーンの最新の値を合成した結果）から、セクション単位の警告レベルを評価し、遷移を
/// <see cref="AlertTransitionLog"/> で 1 行にする（B-13）。評価と記録は 1 か所で、ロック 1 つの下で行う。
/// 呼び出し側（<see cref="MetricsHub"/>）は、スナップショットを確定するロックの中から呼ぶので、公開の順と観測の順は
/// 一致する。取得不能（<see cref="MetricSources"/>）のあいだは、そのセクションの前のレベルを保つ。
/// 同じレベルの間は何も確保しない（添字で走査し、原因は値型）。
/// </summary>
public sealed class AlertSnapshotObserver
{
    private readonly AlertTransitionLog _log = new();
    private readonly List<string> _lines = new();
    private readonly object _gate = new();
    private readonly AlertThresholdSet _thresholds;

    private readonly NetworkLinkAlertTracker? _networkTracker;
    private readonly ProcessCpuAlertTracker? _processTracker;

    /// <param name="thresholds">警告の閾値（既定は <see cref="AlertThresholdSet.Default"/>）。</param>
    /// <param name="networkTracker">リンク切断の警告の詳細（アダプター名）を読むトラッカー。</param>
    /// <param name="processTracker">CPU 張り付きの警告の詳細（プロセス）を読むトラッカー。</param>
    public AlertSnapshotObserver(
        AlertThresholdSet? thresholds = null, NetworkLinkAlertTracker? networkTracker = null, ProcessCpuAlertTracker? processTracker = null)
    {
        _thresholds = thresholds ?? AlertThresholdSet.Default;
        _networkTracker = networkTracker;
        _processTracker = processTracker;
    }

    /// <summary>スナップショットを評価し、遷移があれば記録する 1 行ずつの文字列を返す（無ければ null）。</summary>
    public string[]? Observe(MetricsSnapshot snapshot)
    {
        lock (_gate)
        {
            _lines.Clear();
            ObserveCpu(snapshot);
            ObserveGpu(snapshot);
            ObserveMemory(snapshot);
            ObserveThermal(snapshot);
            ObserveStorage(snapshot);
            ObserveNetwork(snapshot);
            ObserveProcess(snapshot);
            return _lines.Count == 0 ? null : _lines.ToArray();
        }
    }

    private void Add(string? line)
    {
        if (line is not null)
        {
            _lines.Add(line);
        }
    }

    private static bool IsUnavailable(MetricsSnapshot s, MetricSources source) => (s.UnavailableSources & source) != 0;

    private void ObserveCpu(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Cpu))
        {
            return;
        }

        // CPU 温度は Thermal（LHM）由来のことが多い。Thermal が取得不能で CPU 側にも値が無いときは判定できない。
        bool thermalUnavailable = IsUnavailable(s, MetricSources.Thermal);
        double? temperature = s.Cpu.PackageTemperatureC ?? (thermalUnavailable ? null : s.Thermal.CpuPackageTemperatureC);
        Add(_log.Update(
            AlertSection.Cpu, AlertEvaluator.CpuTemperature(_thresholds, temperature), s.Cpu.PackageTemperatureC is not null || !thermalUnavailable,
            new AlertCause(AlertCauseKind.CpuTemperature, 0, null, temperature ?? double.NaN)));
    }

    private void ObserveGpu(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Gpu))
        {
            return;
        }

        GpuAdapterSnapshot adapter = s.Gpu.Adapters.Count > 0 ? s.Gpu.Adapters[0] : GpuAdapterSnapshot.Empty;
        AlertLevel core = AlertEvaluator.GpuCoreTemperature(_thresholds, adapter.TemperatureC);
        AlertLevel hotspot = AlertEvaluator.GpuHotspotTemperature(_thresholds, adapter.HotspotTemperatureC);
        // 機種によって持たない温度（ホットスポットなど）は None として扱う。取得できている値だけで判定する。
        bool useHotspot = hotspot > core;
        Add(_log.Update(
            AlertSection.Gpu, useHotspot ? hotspot : core, true,
            useHotspot
                ? new AlertCause(AlertCauseKind.GpuHotspotTemperature, 0, null, adapter.HotspotTemperatureC ?? double.NaN)
                : new AlertCause(AlertCauseKind.GpuCoreTemperature, 0, null, adapter.TemperatureC ?? double.NaN)));
    }

    private void ObserveMemory(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Memory) || s.Memory.CommitLimitBytes == 0)
        {
            return;
        }

        Add(_log.Update(
            AlertSection.Memory, AlertEvaluator.MemoryCommit(_thresholds, s.Memory.CommittedBytes, s.Memory.CommitLimitBytes), true,
            new AlertCause(AlertCauseKind.MemoryCommit, 0, null, (double)s.Memory.CommittedBytes / s.Memory.CommitLimitBytes * 100.0)));
    }

    private void ObserveThermal(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Thermal))
        {
            return;
        }

        ThermalSnapshot t = s.Thermal;
        double? cpu = t.CpuPackageTemperatureC;
        double? board = t.MotherboardTemperatureC;
        // マザーボード温度を持たない構成は None として扱い、ファンの回転など現在の値だけで解除を確定できる。
        AlertLevel level = AlertEvaluator.CoolingFault(_thresholds, cpu, board, t.Fans);
        bool cpuHot = cpu is double c && c >= _thresholds.CpuTempCautionC;
        Add(_log.Update(
            AlertSection.Thermal, level, true,
            cpuHot
                ? new AlertCause(AlertCauseKind.CoolingFaultCpu, 0, null, cpu!.Value)
                : new AlertCause(AlertCauseKind.CoolingFaultMotherboard, 0, null, board ?? double.NaN)));
    }

    private void ObserveNetwork(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Network))
        {
            return;
        }

        // リンク切断の判定は Hub のサンプルごとに NetworkLinkAlertTracker が付けたレベル（スナップショットの NetworkAlertLevel）を使う（状態を持つため、ここでは再判定しない）。
        Add(_log.Update(
            AlertSection.Network, s.NetworkAlertLevel, true,
            new AlertCause(AlertCauseKind.NetworkLinkDown, 0, _networkTracker?.LastInUse, double.NaN)));
    }

    private void ObserveProcess(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Processes))
        {
            return;
        }

        ProcessAlertInfo? info = _processTracker?.Current;
        Add(_log.Update(
            AlertSection.Process, s.ProcessAlertLevel, true,
            info is null ? default : new AlertCause(AlertCauseKind.ProcessCpu, info.Pid, info.Name, info.CorePercent)));
    }

    private void ObserveStorage(MetricsSnapshot s)
    {
        bool diskUnavailable = IsUnavailable(s, MetricSources.Disk);
        bool volumesUnavailable = IsUnavailable(s, MetricSources.Volumes);
        bool thermalUnavailable = IsUnavailable(s, MetricSources.Thermal);
        ThermalSnapshot thermal = thermalUnavailable ? ThermalSnapshot.Empty : s.Thermal;
        AlertLevel best = AlertLevel.None;
        AlertCause cause = default;
        bool networkUnknown = false;

        if (!diskUnavailable)
        {
            IReadOnlyList<DiskDeviceSnapshot> devices = s.Disk.Devices;
            for (int i = 0; i < devices.Count; i++)
            {
                DiskDeviceSnapshot d = devices[i];
                double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
                AlertLevel temperatureLevel = AlertEvaluator.DiskTemperature(_thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, _thresholds.ForDisk(d.BusType, d.IsSsd));
                if (temperatureLevel > best)
                {
                    best = temperatureLevel;
                    cause = new AlertCause(AlertCauseKind.DiskTemperature, d.PhysicalDriveNumber, d.Model, temperature ?? double.NaN);
                }

                if (d.BusyAlertLevel > best)
                {
                    best = d.BusyAlertLevel;
                    cause = new AlertCause(AlertCauseKind.DiskBusy, d.PhysicalDriveNumber, d.Model, d.BusyPercent);
                }
            }
        }

        if (!volumesUnavailable)
        {
            IReadOnlyList<VolumeSnapshot> volumes = s.Volumes;
            for (int i = 0; i < volumes.Count; i++)
            {
                VolumeSnapshot v = volumes[i];
                if (v.Kind == VolumeKind.Network)
                {
                    // 認証系エラー・容量取得不能は切断と確定できないので、警告の対象にしない。
                    networkUnknown |= v.IsAuthFailed;
                    AlertLevel level = v.IsAuthFailed ? AlertLevel.None : AlertEvaluator.NetworkDriveDisconnected(v.IsReady);
                    if (level > best)
                    {
                        best = level;
                        cause = new AlertCause(AlertCauseKind.NetworkDrive, 0, v.DriveLetter, double.NaN);
                    }
                }
                else if (v.IsReady && v.TotalBytes > 0)
                {
                    AlertLevel level = AlertEvaluator.DriveCapacity(_thresholds, v.UsedPercent, v.FreeBytes);
                    if (level > best)
                    {
                        best = level;
                        cause = new AlertCause(AlertCauseKind.VolumeCapacity, 0, v.DriveLetter, v.UsedPercent);
                    }
                }
            }
        }

        // 一部の計測が取得不能のあいだは、取れている値でレベルが上がる場合だけ確定し、下がる場合は前のレベルを保つ。
        Add(_log.Update(AlertSection.Storage, best, !diskUnavailable && !volumesUnavailable && !thermalUnavailable && !networkUnknown, cause));
    }
}
