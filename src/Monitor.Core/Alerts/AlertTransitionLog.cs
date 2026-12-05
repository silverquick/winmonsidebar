using System.Globalization;

namespace Monitor.Core.Alerts;

/// <summary>警告の遷移を記録する対象の種別（ログの 1 行に出すセクション名に対応する）。</summary>
public enum AlertSource
{
    Cpu,
    Gpu,
    Memory,
    Thermal,
    DiskTemperature,
    DiskBusy,
    VolumeCapacity,
    NetworkDrive,
}

/// <summary>
/// 警告の発報・昇格・降格・解除を 1 行ずつ記録する（B-13）。対象ごとに前のレベルを覚え、レベルが変わった
/// ときだけ文字列を作って出力先へ渡す。変わらないサンプルでは何も確保しない（毎秒の経路から呼ぶため）。
/// 通知（トースト）は行わない。UI スレッドなど単一のスレッドから呼ぶこと。
/// </summary>
public sealed class AlertTransitionLog
{
    private readonly Action<string> _write;
    private readonly Dictionary<(AlertSource Source, int Number, string? Name), AlertLevel> _levels = new();

    public AlertTransitionLog(Action<string> write)
    {
        _write = write;
    }

    /// <summary>
    /// 対象の現在のレベルを渡す。前のレベルと違うときだけ 1 行を出力する。
    /// </summary>
    /// <param name="source">対象の種別（セクション）。</param>
    /// <param name="number">物理ディスク番号。対象がディスク以外なら 0。</param>
    /// <param name="name">ボリュームのドライブ文字など。対象が名前を持たなければ null。ディスクの型番はログの見やすさのためだけに使う。</param>
    /// <param name="level">現在のレベル。</param>
    /// <param name="value">そのときの値。取得できないときは NaN。</param>
    /// <param name="unit">値の単位（"°C"、"%" など。単位なしは空文字）。</param>
    /// <param name="detail">ディスクの型番など、行に添える補足。null なら省略する。変化したときだけ参照される。</param>
    public void Observe(AlertSource source, int number, string? name, AlertLevel level, double value, string unit, string? detail = null)
    {
        (AlertSource, int, string?) key = (source, number, name);
        if (!_levels.TryGetValue(key, out AlertLevel previous))
        {
            previous = AlertLevel.None;
            if (level == AlertLevel.None)
            {
                return;
            }
        }
        else if (previous == level)
        {
            return;
        }

        _levels[key] = level;
        try
        {
            _write(Format(source, number, name, previous, level, value, unit, detail));
        }
        catch
        {
            // ログの失敗で警告の更新を止めない。
        }
    }

    internal static string Format(
        AlertSource source, int number, string? name, AlertLevel previous, AlertLevel level, double value, string unit, string? detail)
    {
        string kind = level == AlertLevel.None
            ? "解除"
            : previous == AlertLevel.None ? "発報" : level > previous ? "昇格" : "降格";
        string target = source switch
        {
            AlertSource.Cpu => "CPU",
            AlertSource.Gpu => "GPU",
            AlertSource.Memory => "Memory commit",
            AlertSource.Thermal => "Thermal",
            AlertSource.DiskTemperature => string.Create(CultureInfo.InvariantCulture, $"Storage disk #{number} temperature"),
            AlertSource.DiskBusy => string.Create(CultureInfo.InvariantCulture, $"Storage disk #{number} busy"),
            AlertSource.VolumeCapacity => $"Storage volume {name} capacity",
            AlertSource.NetworkDrive => $"Storage network drive {name}",
            _ => source.ToString(),
        };
        string valueText = double.IsNaN(value) ? "n/a" : string.Create(CultureInfo.InvariantCulture, $"{value:0.#}{unit}");
        string detailText = string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")";
        return $"alert: {kind} {target}{detailText} {previous}→{level} value={valueText}";
    }
}
