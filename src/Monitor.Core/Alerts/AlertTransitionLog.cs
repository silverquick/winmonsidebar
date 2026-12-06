using System.Globalization;

namespace Monitor.Core.Alerts;

/// <summary>警告の遷移を記録する単位。セクション見出しの警告レベル（<c>AlertLevel</c>）と同じ単位にする。
/// 個別のディスクやセンサーごとには追跡しない（B-13 は最小限）。</summary>
public enum AlertSection
{
    Cpu,
    Gpu,
    Memory,
    Storage,
    Thermal,
    Network,
    Process,
}

/// <summary>セクションのレベルを決めている項目の種別。</summary>
public enum AlertCauseKind
{
    None,
    CpuTemperature,
    GpuCoreTemperature,
    GpuHotspotTemperature,
    MemoryCommit,
    CoolingFaultCpu,
    CoolingFaultMotherboard,
    DiskTemperature,
    DiskBusy,
    VolumeCapacity,
    NetworkDrive,
    NetworkLinkDown,
    ProcessCpu,
}

/// <summary>セクションの最高レベルを出している項目。確保しない値型で、名前は既存の文字列（型番・ドライブ文字）を指すだけ。
/// 文字列にするのは遷移を記録するときだけ。</summary>
public readonly record struct AlertCause(AlertCauseKind Kind, int Number, string? Name, double Value);

/// <summary>
/// セクション単位の警告の遷移（発報・昇格・降格・解除）を判定して 1 行にする（B-13）。セクションごとに前のレベルと
/// 最後の原因だけを覚え、レベルが変わったときだけ文字列を作る。通知（トースト）は行わない。
/// スレッドセーフではない。呼び出し側（<see cref="AlertSnapshotObserver"/>）が排他する。
/// </summary>
public sealed class AlertTransitionLog
{
    private const int SectionCount = 7;
    private readonly AlertLevel[] _levels = new AlertLevel[SectionCount];
    private readonly AlertCause[] _lastCauses = new AlertCause[SectionCount];

    public AlertLevel LevelOf(AlertSection section) => _levels[(int)section];

    /// <summary>セクションの現在のレベルと原因を渡す。前のレベルと違うときだけ 1 行を返す（変わらなければ null）。</summary>
    /// <param name="isComplete">判定に必要な計測がすべて取れている。false（一部が取得不能）のときは、レベルが上がる
    /// 場合だけ確定し、下がる場合（降格・解除）は取得不能が終わるまで前のレベルを保つ。</param>
    /// <param name="cause">いちばん高いレベルを出している項目。解除のときは、最後に警告だった項目を出す。</param>
    public string? Update(AlertSection section, AlertLevel level, bool isComplete, AlertCause cause)
    {
        int index = (int)section;
        AlertLevel previous = _levels[index];
        if (level == previous)
        {
            if (level != AlertLevel.None)
            {
                _lastCauses[index] = cause;
            }

            return null;
        }

        if (!isComplete && level < previous)
        {
            return null;
        }

        if (level != AlertLevel.None)
        {
            _lastCauses[index] = cause;
        }

        _levels[index] = level;
        return Format(section, previous, level, _lastCauses[index]);
    }

    internal static string Format(AlertSection section, AlertLevel previous, AlertLevel level, AlertCause cause)
    {
        string kind = level == AlertLevel.None
            ? "解除"
            : previous == AlertLevel.None ? "発報" : level > previous ? "昇格" : "降格";
        string name = section switch
        {
            AlertSection.Cpu => "CPU",
            AlertSection.Gpu => "GPU",
            AlertSection.Memory => "Memory",
            AlertSection.Storage => "Storage",
            AlertSection.Network => "Network",
            AlertSection.Process => "Process",
            _ => "Thermal",
        };
        return string.Create(
            CultureInfo.InvariantCulture,
            $"alert: {kind} {name} {previous}→{level} cause={Describe(cause)}");
    }

    private static string Describe(AlertCause cause)
    {
        string value = double.IsNaN(cause.Value) ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{cause.Value:0.#}");
        return cause.Kind switch
        {
            AlertCauseKind.CpuTemperature => $"CPU temperature {value}°C",
            AlertCauseKind.GpuCoreTemperature => $"GPU core temperature {value}°C",
            AlertCauseKind.GpuHotspotTemperature => $"GPU hotspot temperature {value}°C",
            AlertCauseKind.MemoryCommit => $"memory commit {value}%",
            AlertCauseKind.CoolingFaultCpu => $"cooling fault (CPU {value}°C, all fans stopped)",
            AlertCauseKind.CoolingFaultMotherboard => $"cooling fault (motherboard {value}°C, all fans stopped)",
            AlertCauseKind.DiskTemperature => string.Create(CultureInfo.InvariantCulture, $"disk #{cause.Number} temperature ({cause.Name}) {value}°C"),
            AlertCauseKind.DiskBusy => string.Create(CultureInfo.InvariantCulture, $"disk #{cause.Number} busy ({cause.Name}) {value}%"),
            AlertCauseKind.VolumeCapacity => $"volume {cause.Name} capacity {value}%",
            AlertCauseKind.NetworkDrive => $"network drive {cause.Name} disconnected",
            AlertCauseKind.NetworkLinkDown => $"network link down (last in use: {cause.Name ?? "n/a"})",
            AlertCauseKind.ProcessCpu => string.Create(CultureInfo.InvariantCulture, $"process {cause.Name} (pid {cause.Number}) sustained CPU {value}% of one core"),
            _ => "n/a",
        };
    }
}
