namespace Monitor.Core.Alerts;

/// <summary>ディスクの媒体。閾値の既定値と設定の上書きを媒体ごとに持つ（B-06）。</summary>
public enum DiskMedia
{
    Hdd,
    Ssd,
    Nvme,
}

/// <summary>1 つの媒体のディスクに適用する閾値。</summary>
public sealed class DiskMediaThresholds
{
    internal DiskMediaThresholds(
        double temperatureCaution, double temperatureCritical,
        double busyCautionPercent, TimeSpan busyCautionDuration,
        double busyCriticalPercent, TimeSpan busyCriticalDuration,
        double busyRecoveryPercent, TimeSpan busyRecoveryDuration)
    {
        TemperatureCautionC = temperatureCaution;
        TemperatureCriticalC = temperatureCritical;
        BusyCautionPercent = busyCautionPercent;
        BusyCautionDuration = busyCautionDuration;
        BusyCriticalPercent = busyCriticalPercent;
        BusyCriticalDuration = busyCriticalDuration;
        BusyRecoveryPercent = busyRecoveryPercent;
        BusyRecoveryDuration = busyRecoveryDuration;
    }

    /// <summary>ドライブの申告値が無いときの注意温度（°C）。</summary>
    public double TemperatureCautionC { get; }

    /// <summary>ドライブの申告値が無いときの危険温度（°C）。</summary>
    public double TemperatureCriticalC { get; }

    public double BusyCautionPercent { get; }
    public TimeSpan BusyCautionDuration { get; }
    public double BusyCriticalPercent { get; }
    public TimeSpan BusyCriticalDuration { get; }
    public double BusyRecoveryPercent { get; }
    public TimeSpan BusyRecoveryDuration { get; }
}

/// <summary>
/// 評価に使う警告閾値（読み取り専用）。起動時に settings.json の上書き（<see cref="AlertThresholdOverrides"/>）を既定値
/// （<see cref="AlertThresholds"/>）に重ねて 1 回だけ作り、評価のたびの辞書の引き直しや確保はしない（B-06）。
/// 値の検証: 数値でない値（NaN・無限大）は無視して既定値にし、範囲外は範囲へ丸める。注意と危険が逆転した組
/// （注意 &gt; 危険など）は、その組を既定値へ戻す。
/// </summary>
public sealed class AlertThresholdSet
{
    // 丸めの範囲。実用上ありえない値（負の温度・100% 超の使用率・数時間の継続時間）を弾く。
    private const double MinTemperatureC = 0.0;
    private const double MaxTemperatureC = 150.0;
    private const double MinPercent = 1.0;
    private const double MaxPercent = 100.0;
    private const double MaxFreeGb = 1_000_000.0;
    private const double MinSeconds = 1.0;
    private const double MaxSeconds = 3600.0;
    private const double MaxTemperatureMarginC = 100.0;
    private const double MinProcessCorePercent = 10.0;
    private const double MaxProcessCorePercent = 6400.0;
    private const double MinProcessSeconds = 5.0;

    private readonly DiskMediaThresholds _hdd;
    private readonly DiskMediaThresholds _ssd;
    private readonly DiskMediaThresholds _nvme;

    private AlertThresholdSet(AlertThresholdOverrides? o)
    {
        DriveCapacityOverride? drive = o?.Drive;
        double usedCaution = Pick(drive?.UsedPercentCaution, AlertThresholds.DriveUsedPercentCaution, MinPercent, MaxPercent);
        double freeCaution = Pick(drive?.FreeGbCaution, AlertThresholds.DriveFreeGbCaution, 0, MaxFreeGb);
        double usedCritical = Pick(drive?.UsedPercentCritical, AlertThresholds.DriveUsedPercentCritical, MinPercent, MaxPercent);
        double freeCritical = Pick(drive?.FreeGbCritical, AlertThresholds.DriveFreeGbCritical, 0, MaxFreeGb);
        if (usedCaution > usedCritical || freeCaution < freeCritical)
        {
            // 注意が危険より厳しい（使用率が高い・空きが少ない）組は成り立たない。ドライブ容量の 4 つをすべて既定値へ戻す。
            usedCaution = AlertThresholds.DriveUsedPercentCaution;
            freeCaution = AlertThresholds.DriveFreeGbCaution;
            usedCritical = AlertThresholds.DriveUsedPercentCritical;
            freeCritical = AlertThresholds.DriveFreeGbCritical;
        }

        DriveUsedPercentCaution = usedCaution;
        DriveFreeGbCaution = freeCaution;
        DriveUsedPercentCritical = usedCritical;
        DriveFreeGbCritical = freeCritical;

        (CommitPercentCaution, CommitPercentCritical) = PickPair(
            o?.MemoryCommitPercent, AlertThresholds.CommitPercentCaution, AlertThresholds.CommitPercentCritical, MinPercent, MaxPercent);
        (CpuTempCautionC, CpuTempCriticalC) = PickPair(
            o?.CpuTemperature, AlertThresholds.CpuTempCautionC, AlertThresholds.CpuTempCriticalC, MinTemperatureC, MaxTemperatureC);
        (GpuCoreTempCautionC, GpuCoreTempCriticalC) = PickPair(
            o?.GpuCoreTemperature, AlertThresholds.GpuCoreTempCautionC, AlertThresholds.GpuCoreTempCriticalC, MinTemperatureC, MaxTemperatureC);
        (GpuHotspotTempCautionC, GpuHotspotTempCriticalC) = PickPair(
            o?.GpuHotspotTemperature, AlertThresholds.GpuHotspotTempCautionC, AlertThresholds.GpuHotspotTempCriticalC, MinTemperatureC, MaxTemperatureC);

        // マザーボードの注意温度の既定値は CPU の注意閾値と同じ（AlertThresholds の暫定採用）。CPU を上書きしたときは、
        // マザーボードを明示しない限り、既定値（85°C）のまま CPU の変更には追従しない。
        MotherboardTempCautionC = Pick(o?.MotherboardTemperatureCaution, AlertThresholds.MotherboardTempCautionC, MinTemperatureC, MaxTemperatureC);
        DiskTempCriticalFallbackMarginC = Pick(
            o?.DiskTemperatureCriticalMargin, AlertThresholds.DiskTempCriticalFallbackMarginC, 0, MaxTemperatureMarginC);

        ProcessCpuAlertEnabled = o?.ProcessCpu?.Enabled ?? false;
        ProcessCpuCorePercent = Pick(o?.ProcessCpu?.CorePercent, AlertThresholds.ProcessCpuCorePercent, MinProcessCorePercent, MaxProcessCorePercent);
        ProcessCpuDuration = TimeSpan.FromSeconds(Pick(
            o?.ProcessCpu?.Seconds, AlertThresholds.ProcessCpuDuration.TotalSeconds, MinProcessSeconds, MaxSeconds));
        NetworkLinkAlertEnabled = o?.NetworkLink?.Enabled ?? true;

        _hdd = ResolveMedia(o?.Hdd, AlertThresholds.DiskTempDefaultHddCautionC, AlertThresholds.DiskTempDefaultHddCriticalC);
        _ssd = ResolveMedia(o?.Ssd, AlertThresholds.DiskTempDefaultSsdCautionC, AlertThresholds.DiskTempDefaultSsdCriticalC);
        // NVMe の既定値は SSD と同じ（実機に NVMe 専用の基準値が無いため。値を分けたい利用者が上書きできる）。
        _nvme = ResolveMedia(o?.Nvme, AlertThresholds.DiskTempDefaultSsdCautionC, AlertThresholds.DiskTempDefaultSsdCriticalC);
    }

    /// <summary>設定の上書きが無い、既定値だけの閾値。</summary>
    public static AlertThresholdSet Default { get; } = new(null);

    /// <summary>設定の上書き（null なら既定値）から閾値を解決する。例外は投げない。</summary>
    public static AlertThresholdSet FromOverrides(AlertThresholdOverrides? overrides) =>
        overrides is null ? Default : new AlertThresholdSet(overrides);

    // ドライブ空き容量
    public double DriveUsedPercentCaution { get; }
    public double DriveFreeGbCaution { get; }
    public double DriveUsedPercentCritical { get; }
    public double DriveFreeGbCritical { get; }

    // メモリのコミット量
    public double CommitPercentCaution { get; }
    public double CommitPercentCritical { get; }

    // 温度
    public double CpuTempCautionC { get; }
    public double CpuTempCriticalC { get; }
    public double GpuCoreTempCautionC { get; }
    public double GpuCoreTempCriticalC { get; }
    public double GpuHotspotTempCautionC { get; }
    public double GpuHotspotTempCriticalC { get; }
    public double MotherboardTempCautionC { get; }
    public double DiskTempCriticalFallbackMarginC { get; }

    // プロセスの CPU 張り付き（B-12）
    /// <summary>true にすると警告し、折りたたんでもプロセスを計測する。既定は false（従来どおり、折りたたみ中は計測しない）。
    /// 有効にすると、折りたたみ中も 2 秒ごとに計測する（確保の増加は小さい。README の閾値表の注記 6）。</summary>
    public bool ProcessCpuAlertEnabled { get; }

    /// <summary>1 コア分を 100 とした CPU 使用率（%）。</summary>
    public double ProcessCpuCorePercent { get; }

    /// <summary>警告の維持の下限（閾値の <see cref="AlertThresholds.ProcessCpuReleaseRatio"/>）を、全体を 100 とした
    /// CPU 使用率に直した値。警告が無効なら 0（プロバイダは警告用の候補を集めない）。</summary>
    public double ProcessCpuReleaseTotalPercent(int logicalProcessors) =>
        ProcessCpuAlertEnabled ? ProcessCpuCorePercent * AlertThresholds.ProcessCpuReleaseRatio / Math.Max(1, logicalProcessors) : 0.0;

    /// <summary>この使用率以上が続いたら注意にする時間。</summary>
    public TimeSpan ProcessCpuDuration { get; }

    // ネットワークのリンク切断（B-12）
    public bool NetworkLinkAlertEnabled { get; }

    /// <summary>媒体ごとの閾値。</summary>
    public DiskMediaThresholds ForMedia(DiskMedia media) => media switch
    {
        DiskMedia.Nvme => _nvme,
        DiskMedia.Ssd => _ssd,
        _ => _hdd,
    };

    /// <summary>バス種別（<see cref="Models.DiskDeviceSnapshot.BusType"/>）と SSD 判定から媒体を決める。
    /// "NVMe" なら NVMe、そうでなく SSD なら SSD、それ以外は HDD。</summary>
    public static DiskMedia ClassifyMedia(string? busType, bool isSsd) =>
        string.Equals(busType, "NVMe", StringComparison.OrdinalIgnoreCase) ? DiskMedia.Nvme
        : isSsd ? DiskMedia.Ssd
        : DiskMedia.Hdd;

    /// <summary>ディスクに適用する閾値。</summary>
    public DiskMediaThresholds ForDisk(string? busType, bool isSsd) => ForMedia(ClassifyMedia(busType, isSsd));

    private static DiskMediaThresholds ResolveMedia(DiskMediaOverride? o, double defaultTempCaution, double defaultTempCritical)
    {
        double tempCaution = Pick(o?.TemperatureCaution, defaultTempCaution, MinTemperatureC, MaxTemperatureC);
        double tempCritical = Pick(o?.TemperatureCritical, defaultTempCritical, MinTemperatureC, MaxTemperatureC);
        if (tempCaution > tempCritical)
        {
            tempCaution = defaultTempCaution;
            tempCritical = defaultTempCritical;
        }

        double cautionPercent = Pick(o?.BusyCautionPercent, AlertThresholds.DiskBusyCautionPercent, MinPercent, MaxPercent);
        double criticalPercent = Pick(o?.BusyCriticalPercent, AlertThresholds.DiskBusyCriticalPercent, MinPercent, MaxPercent);
        double recoveryPercent = Pick(o?.BusyRecoveryPercent, AlertThresholds.DiskBusyRecoveryPercent, MinPercent, MaxPercent);
        if (cautionPercent > criticalPercent || recoveryPercent >= cautionPercent)
        {
            // 解除の閾値は注意より低くなければ、発報したあとに解除の条件を満たせない。3 つの閾値を既定値へ戻す。
            cautionPercent = AlertThresholds.DiskBusyCautionPercent;
            criticalPercent = AlertThresholds.DiskBusyCriticalPercent;
            recoveryPercent = AlertThresholds.DiskBusyRecoveryPercent;
        }

        return new DiskMediaThresholds(
            tempCaution, tempCritical,
            cautionPercent, Seconds(o?.BusyCautionSeconds, AlertThresholds.DiskBusyCautionDuration),
            criticalPercent, Seconds(o?.BusyCriticalSeconds, AlertThresholds.DiskBusyCriticalDuration),
            recoveryPercent, Seconds(o?.BusyRecoverySeconds, AlertThresholds.DiskBusyRecoveryDuration));
    }

    private static TimeSpan Seconds(double? value, TimeSpan fallback) =>
        TimeSpan.FromSeconds(Pick(value, fallback.TotalSeconds, MinSeconds, MaxSeconds));

    private static (double Caution, double Critical) PickPair(
        LevelOverride? o, double defaultCaution, double defaultCritical, double min, double max)
    {
        double caution = Pick(o?.Caution, defaultCaution, min, max);
        double critical = Pick(o?.Critical, defaultCritical, min, max);
        return caution > critical ? (defaultCaution, defaultCritical) : (caution, critical);
    }

    private static double Pick(double? value, double fallback, double min, double max) =>
        value is double v && double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
}
