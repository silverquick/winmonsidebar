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

/// <summary>対象の同一性（機器の型番・種別・容量など）。番号やドライブ文字が別の機器に再利用されたときに、
/// 前のレベルを持ち越さないために使う。比較は確保しない。</summary>
public readonly record struct AlertIdentity(string? A, string? B, ulong N);

/// <summary>
/// 警告の発報・昇格・降格・解除を 1 行ずつ記録する（B-13）。対象ごとに前のレベルを覚え、レベルが変わった
/// ときだけ文字列を作って出力先へ渡す。変わらないサンプルでは何も確保しない（毎秒の経路から呼ぶため）。
/// 通知（トースト）は行わない。呼び出し側が排他すること（<see cref="AlertSnapshotObserver"/> が行う）。
/// </summary>
public sealed class AlertTransitionLog
{
    private readonly Action<string> _write;
    private readonly Dictionary<(AlertSource Source, int Number, string? Name), (AlertLevel Level, AlertIdentity Identity)> _levels = new();

    public AlertTransitionLog(Action<string> write)
    {
        _write = write;
    }

    /// <summary>
    /// 対象の現在のレベルを渡す。前のレベルと違うときだけ 1 行を出力する。
    /// </summary>
    /// <param name="source">対象の種別（セクション）。</param>
    /// <param name="number">物理ディスク番号。対象がディスク以外なら 0。</param>
    /// <param name="name">ボリュームのドライブ文字など。対象が名前を持たなければ null。</param>
    /// <param name="identity">対象の同一性。前回と違えば別の機器とみなし、前の状態を捨てる（解除は記録しない）。</param>
    /// <param name="level">現在のレベル。</param>
    /// <param name="isComplete">判定に必要な値がすべて取れている。false（一部の計測が取得不能）のときは、レベルが上がる
    /// 場合だけ記録し、下がる場合（降格・解除）は確定できないので前のレベルを保つ。</param>
    /// <param name="value">そのときの値。取得できないときは NaN。</param>
    /// <param name="unit">値の単位（"°C"、"%" など。単位なしは空文字）。</param>
    /// <param name="detail">ディスクの型番など、行に添える補足。null なら省略する。変化したときだけ参照される。</param>
    public void Observe(
        AlertSource source, int number, string? name, AlertIdentity identity, AlertLevel level, bool isComplete,
        double value, string unit, string? detail = null)
    {
        (AlertSource, int, string?) key = (source, number, name);
        AlertLevel previous = AlertLevel.None;
        if (_levels.TryGetValue(key, out (AlertLevel Level, AlertIdentity Identity) state))
        {
            if (state.Identity == identity)
            {
                previous = state.Level;
            }
            else if (level == AlertLevel.None)
            {
                // 別の機器に番号が再利用された。前の状態は捨てる（解除は記録しない）。
                _levels[key] = (AlertLevel.None, identity);
                return;
            }
        }
        else if (level == AlertLevel.None)
        {
            return;
        }

        if (previous == level || (!isComplete && level < previous))
        {
            return;
        }

        _levels[key] = (level, identity);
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
