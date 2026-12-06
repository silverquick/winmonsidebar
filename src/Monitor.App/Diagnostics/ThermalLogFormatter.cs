using System.Globalization;
using Monitor.Core.Models;

namespace Monitor.App.Diagnostics;

/// <summary>
/// 温度の取得結果を app.log に残す形式（起動時に 1 回と、センサー ホストに接続するたびに最初の 1 回）。
/// 「管理者で温度を取得したのに温度が出ない」ときに、権限・プロバイダ・センサーのどこで止まっているのかをログだけで切り分ける。
/// サンプリングの経路では使わない。
/// </summary>
internal static class ThermalLogFormatter
{
    public static void Write(Action<string> log, string prefix, ThermalSnapshot t, bool sampled, string pawnIo)
    {
        log($"{prefix}: sampled={sampled} available={t.IsAvailable} elevated={t.IsElevated} pawnio={pawnIo} source={t.Source} " +
            $"cpuPackage={Fmt(t.CpuPackageTemperatureC)} cpuCores={t.CpuCoreTemperatures.Count} " +
            $"cpuPower={Fmt(t.CpuPackagePowerWatts)} motherboard={Fmt(t.MotherboardTemperatureC)} " +
            $"vrm={Fmt(t.VrmTemperatureC)} fans={t.Fans.Count} " +
            $"otherTemps={t.OtherTemperatures.Count} storageTemps={t.StorageTemperatures.Count}");

        // センサー名はマザーボードごとに違い、VRM がどの名前で出てくるかは実機を見ないと分からない。
        // 振り分け（VrmTemperatureC か OtherTemperatures か）を調整できるよう名前も残す。
        if (t.IsAvailable)
        {
            log($"{prefix}: cores    = " + Names(t.CpuCoreTemperatures));
            log($"{prefix}: others   = " + Names(t.OtherTemperatures));
            log($"{prefix}: fans     = " + Names(t.Fans));
            log($"{prefix}: storage  = " + Names(t.StorageTemperatures));
        }
    }

    private static string Fmt(double? v) =>
        v?.ToString("F1", CultureInfo.InvariantCulture) ?? "null";

    private static string Names(IReadOnlyList<SensorReading> readings) =>
        readings.Count == 0
            ? "(なし)"
            : string.Join(", ", readings.Select(r =>
                string.Create(CultureInfo.InvariantCulture, $"{r.Name}={r.Value:F1}")));
}
