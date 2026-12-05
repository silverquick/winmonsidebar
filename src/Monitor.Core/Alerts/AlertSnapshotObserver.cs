using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// 公開されたスナップショットごとに全警告を評価し、遷移（発報・昇格・降格・解除）を <see cref="AlertTransitionLog"/> へ
/// 記録する（B-13）。UI の更新（遅れ得る）ではなくサンプルの経路から呼ぶので、UI の更新の間の発報・解除を取りこぼさない。
/// 同じレベルの間は何も確保しない（添字で走査し、キーは struct）。個別の計測が取得不能の間は、その対象の前のレベルを
/// 保ち、取得不能そのものを解除や再発報として記録しない。複数のレーンから呼ばれるので内部で排他する。
/// </summary>
public sealed class AlertSnapshotObserver
{
    private readonly AlertTransitionLog _log;
    private readonly object _gate = new();

    public AlertSnapshotObserver(Action<string> write)
    {
        _log = new AlertTransitionLog(write);
    }

    public void Observe(MetricsSnapshot snapshot)
    {
        lock (_gate)
        {
            ObserveCpu(snapshot);
            ObserveGpu(snapshot);
            ObserveMemory(snapshot);
            ObserveThermal(snapshot);
            ObserveDisks(snapshot);
            ObserveVolumes(snapshot);
        }
    }

    private static bool IsUnavailable(MetricsSnapshot s, MetricSources source) => (s.UnavailableSources & source) != 0;

    private static ThermalSnapshot ThermalOf(MetricsSnapshot s) =>
        IsUnavailable(s, MetricSources.Thermal) ? ThermalSnapshot.Empty : s.Thermal;

    private void ObserveCpu(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Cpu))
        {
            return;
        }

        double? temperature = s.Cpu.PackageTemperatureC ?? ThermalOf(s).CpuPackageTemperatureC;
        if (temperature is double value)
        {
            _log.Observe(AlertSource.Cpu, 0, null, default, AlertEvaluator.CpuTemperature(value), true, value, "°C");
        }
    }

    private void ObserveGpu(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Gpu))
        {
            return;
        }

        GpuAdapterSnapshot adapter = s.Gpu.Adapters.Count > 0 ? s.Gpu.Adapters[0] : GpuAdapterSnapshot.Empty;
        double? core = adapter.TemperatureC;
        double? hotspot = adapter.HotspotTemperatureC;
        if (core is null && hotspot is null)
        {
            return;
        }

        AlertLevel coreLevel = AlertEvaluator.GpuCoreTemperature(core);
        AlertLevel hotspotLevel = AlertEvaluator.GpuHotspotTemperature(hotspot);
        bool useHotspot = hotspot is not null && (core is null || hotspotLevel > coreLevel);
        _log.Observe(
            AlertSource.Gpu, 0, null, default, coreLevel >= hotspotLevel ? coreLevel : hotspotLevel,
            core is not null && hotspot is not null,
            (useHotspot ? hotspot : core) ?? double.NaN, "°C", useHotspot ? "hotspot" : "core");
    }

    private void ObserveMemory(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Memory) || s.Memory.CommitLimitBytes == 0)
        {
            return;
        }

        _log.Observe(
            AlertSource.Memory, 0, null, default,
            AlertEvaluator.MemoryCommit(s.Memory.CommittedBytes, s.Memory.CommitLimitBytes), true,
            (double)s.Memory.CommittedBytes / s.Memory.CommitLimitBytes * 100.0, "%");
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
        bool cpuHot = cpu is double c && c >= AlertThresholds.CpuTempCautionC;
        bool boardHot = board is double b && b >= AlertThresholds.MotherboardTempCautionC;
        // 発報の理由になったセンサーの値を出す（どちらも高温でなければ、取れている方）。
        double value = cpuHot ? cpu!.Value : boardHot ? board!.Value : cpu ?? board ?? double.NaN;
        string detail = cpuHot ? "cooling fault: CPU" : boardHot ? "cooling fault: motherboard" : "cooling fault";
        _log.Observe(
            AlertSource.Thermal, 0, null, default, AlertEvaluator.CoolingFault(cpu, board, t.Fans),
            t.Fans.Count > 0 && cpu is not null && board is not null, value, "°C", detail);
    }

    private void ObserveDisks(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Disk))
        {
            return;
        }

        ThermalSnapshot thermal = ThermalOf(s);
        IReadOnlyList<DiskDeviceSnapshot> devices = s.Disk.Devices;
        for (int i = 0; i < devices.Count; i++)
        {
            DiskDeviceSnapshot d = devices[i];
            var identity = new AlertIdentity(d.Model, d.BusType, d.CapacityBytes);
            double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
            _log.Observe(
                AlertSource.DiskTemperature, d.PhysicalDriveNumber, null, identity,
                AlertEvaluator.DiskTemperature(temperature, d.WarningTemperatureC, d.CriticalTemperatureC, d.IsSsd),
                temperature is not null, temperature ?? double.NaN, "°C", d.Model);
            _log.Observe(
                AlertSource.DiskBusy, d.PhysicalDriveNumber, null, identity, d.BusyAlertLevel, true,
                d.BusyPercent, "%", d.Model);
        }
    }

    private void ObserveVolumes(MetricsSnapshot s)
    {
        if (IsUnavailable(s, MetricSources.Volumes))
        {
            return;
        }

        IReadOnlyList<VolumeSnapshot> volumes = s.Volumes;
        for (int i = 0; i < volumes.Count; i++)
        {
            VolumeSnapshot v = volumes[i];
            if (v.Kind == VolumeKind.Network)
            {
                // 認証系エラー・容量取得不能は切断と確定できない。取得不能の間は前のレベルを保つ。
                bool known = !v.IsAuthFailed;
                _log.Observe(
                    AlertSource.NetworkDrive, 0, v.DriveLetter, new AlertIdentity(v.NetworkPath, null, 0),
                    known ? AlertEvaluator.NetworkDriveDisconnected(v.IsReady) : AlertLevel.None, known,
                    double.NaN, "", v.IsReady ? "connected" : "disconnected");
            }
            else if (v.IsReady && v.TotalBytes > 0)
            {
                _log.Observe(
                    AlertSource.VolumeCapacity, 0, v.DriveLetter, new AlertIdentity(v.Label, v.FileSystem, v.TotalBytes),
                    AlertEvaluator.DriveCapacity(v.UsedPercent, v.FreeBytes), true, v.UsedPercent, "%");
            }
        }
    }
}
