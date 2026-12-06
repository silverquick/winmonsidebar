using System.Text.Json.Serialization;

namespace Monitor.Core.Alerts;

// settings.json の "AlertThresholds"（B-06）。どの項目も省略でき、省略した項目は既定値（AlertThresholds）を使う。
// 値の検証（範囲外は丸め、注意と危険が逆転した組は既定値に戻す）は AlertThresholdSet.FromOverrides が行う。
// ここは読み込んだ値をそのまま持つだけで、評価のたびには参照されない（起動時に 1 回、AlertThresholdSet へ解決する）。

/// <summary>注意・危険の 2 段階の閾値。</summary>
public sealed class LevelOverride
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Caution { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Critical { get; set; }

    /// <summary>数値でない値（NaN・無限大。JSON の 1e309 など）を未指定に戻す。保存で書き出せない値を持ち続けないため。</summary>
    public void DropNonFinite()
    {
        Caution = AlertThresholdOverrides.Finite(Caution);
        Critical = AlertThresholdOverrides.Finite(Critical);
    }
}

/// <summary>ドライブ空き容量。使用率と絶対空き容量の AND で判定する（既定は 90% かつ 32GB 未満で注意、95% かつ 10GB 未満で危険）。</summary>
public sealed class DriveCapacityOverride
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? UsedPercentCaution { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FreeGbCaution { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? UsedPercentCritical { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? FreeGbCritical { get; set; }

    /// <summary>数値でない値（NaN・無限大。JSON の 1e309 など）を未指定に戻す。保存で書き出せない値を持ち続けないため。</summary>
    public void DropNonFinite()
    {
        UsedPercentCaution = AlertThresholdOverrides.Finite(UsedPercentCaution);
        FreeGbCaution = AlertThresholdOverrides.Finite(FreeGbCaution);
        UsedPercentCritical = AlertThresholdOverrides.Finite(UsedPercentCritical);
        FreeGbCritical = AlertThresholdOverrides.Finite(FreeGbCritical);
    }
}

/// <summary>ディスクの媒体（HDD / SSD / NVMe）ごとの閾値。温度はドライブが申告した値が無いときの既定値、
/// Busy は高 Busy 継続警告の閾値と継続時間。</summary>
public sealed class DiskMediaOverride
{
    /// <summary>ドライブの申告値が無いときの注意温度（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TemperatureCaution { get; set; }

    /// <summary>ドライブの申告値が無いときの危険温度（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TemperatureCritical { get; set; }

    /// <summary>注意になる Busy（%）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyCautionPercent { get; set; }

    /// <summary>注意になるまでに <see cref="BusyCautionPercent"/> 以上が続く時間（秒）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyCautionSeconds { get; set; }

    /// <summary>危険になる Busy（%）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyCriticalPercent { get; set; }

    /// <summary>危険になるまでに <see cref="BusyCriticalPercent"/> 以上が続く時間（秒）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyCriticalSeconds { get; set; }

    /// <summary>解除に数え始める Busy（%）。これ未満が <see cref="BusyRecoverySeconds"/> 続くと解除する。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyRecoveryPercent { get; set; }

    /// <summary>解除までに <see cref="BusyRecoveryPercent"/> 未満が続く時間（秒）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BusyRecoverySeconds { get; set; }

    /// <summary>数値でない値（NaN・無限大。JSON の 1e309 など）を未指定に戻す。保存で書き出せない値を持ち続けないため。</summary>
    public void DropNonFinite()
    {
        TemperatureCaution = AlertThresholdOverrides.Finite(TemperatureCaution);
        TemperatureCritical = AlertThresholdOverrides.Finite(TemperatureCritical);
        BusyCautionPercent = AlertThresholdOverrides.Finite(BusyCautionPercent);
        BusyCautionSeconds = AlertThresholdOverrides.Finite(BusyCautionSeconds);
        BusyCriticalPercent = AlertThresholdOverrides.Finite(BusyCriticalPercent);
        BusyCriticalSeconds = AlertThresholdOverrides.Finite(BusyCriticalSeconds);
        BusyRecoveryPercent = AlertThresholdOverrides.Finite(BusyRecoveryPercent);
        BusyRecoverySeconds = AlertThresholdOverrides.Finite(BusyRecoverySeconds);
    }
}

/// <summary>プロセスの CPU 張り付き警告（B-12）。</summary>
public sealed class ProcessCpuOverride
{
    /// <summary>true にすると警告する（既定は false）。有効にすると、折りたたんでもプロセスを計測する（計測のヒープ確保が増える）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enabled { get; set; }

    /// <summary>1 コア分を 100 とした CPU 使用率（%）。これ以上が <see cref="Seconds"/> 続いたら注意。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CorePercent { get; set; }

    /// <summary>注意になるまでに <see cref="CorePercent"/> 以上が続く時間（秒）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Seconds { get; set; }

    /// <summary>数値でない値（NaN・無限大。JSON の 1e309 など）を未指定に戻す。保存で書き出せない値を持ち続けないため。</summary>
    public void DropNonFinite()
    {
        CorePercent = AlertThresholdOverrides.Finite(CorePercent);
        Seconds = AlertThresholdOverrides.Finite(Seconds);
    }
}

/// <summary>ネットワークのリンク切断警告（B-12）。</summary>
public sealed class NetworkLinkOverride
{
    /// <summary>false にすると警告しない。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Enabled { get; set; }
}

/// <summary>settings.json の警告閾値の上書き。省略した項目は既定値。</summary>
public sealed class AlertThresholdOverrides
{
    /// <summary>ドライブ空き容量。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DriveCapacityOverride? Drive { get; set; }

    /// <summary>メモリのコミット量（使用中 / 上限、%）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelOverride? MemoryCommitPercent { get; set; }

    /// <summary>CPU の温度（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelOverride? CpuTemperature { get; set; }

    /// <summary>GPU コアの温度（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelOverride? GpuCoreTemperature { get; set; }

    /// <summary>GPU ホットスポットの温度（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelOverride? GpuHotspotTemperature { get; set; }

    /// <summary>冷却異常の判定に使うマザーボード温度の注意閾値（°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MotherboardTemperatureCaution { get; set; }

    /// <summary>ドライブが警告温度だけを申告するときの、危険温度の補い（警告温度 + この値、°C）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DiskTemperatureCriticalMargin { get; set; }

    /// <summary>HDD の閾値。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiskMediaOverride? Hdd { get; set; }

    /// <summary>SATA などの SSD の閾値。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiskMediaOverride? Ssd { get; set; }

    /// <summary>NVMe の閾値。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DiskMediaOverride? Nvme { get; set; }

    /// <summary>プロセスの CPU 張り付き警告。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProcessCpuOverride? ProcessCpu { get; set; }

    /// <summary>ネットワークのリンク切断警告。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NetworkLinkOverride? NetworkLink { get; set; }

    internal static double? Finite(double? value) => value is double v && double.IsFinite(v) ? v : null;

    /// <summary>数値でない値（NaN・無限大）を、入れ子の項目も含めて未指定に戻す。</summary>
    public void DropNonFinite()
    {
        MotherboardTemperatureCaution = Finite(MotherboardTemperatureCaution);
        DiskTemperatureCriticalMargin = Finite(DiskTemperatureCriticalMargin);
        Drive?.DropNonFinite();
        MemoryCommitPercent?.DropNonFinite();
        CpuTemperature?.DropNonFinite();
        GpuCoreTemperature?.DropNonFinite();
        GpuHotspotTemperature?.DropNonFinite();
        Hdd?.DropNonFinite();
        Ssd?.DropNonFinite();
        Nvme?.DropNonFinite();
        ProcessCpu?.DropNonFinite();
    }
}
