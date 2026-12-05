using Monitor.Core.Abstractions;

namespace Monitor.Vendors.Nvidia;

/// <summary>
/// <see cref="NvidiaGpuSensors"/> を <see cref="IGpuVendorSensors"/> に適合させるアダプタ。
/// Monitor.Windows はこのクラスを直接参照しない（層の逆転を避けるため、App 起動時に
/// <see cref="Monitor.Windows.Providers.GpuProvider"/> のコンストラクタへ注入する）。
/// </summary>
public sealed class NvidiaVendorSensors : IGpuVendorSensors, IInitializationRetryProvider
{
    private readonly NvidiaGpuSensors _sensors;

    private NvidiaVendorSensors(NvidiaGpuSensors sensors)
    {
        _sensors = sensors;
    }

    /// <summary>NVAPI を初期化して追加センサーを作る（例外は投げない）。nvapi64.dll を読み込めない・
    /// NVIDIA デバイスなし・GPU 0 台は <see cref="GpuVendorSensorsStatus.Unsupported"/>、それ以外の
    /// NVAPI エラーと例外は <see cref="GpuVendorSensorsStatus.TransientFailure"/> を返す（分類の根拠は
    /// <see cref="NvidiaGpuSensors.ClassifyNvApiStatus"/>）。呼び出し側はこの結果をそのまま
    /// <c>GpuProvider</c> へ渡してよい。</summary>
    public static GpuVendorSensorsResult TryCreate()
    {
        try
        {
            NvidiaGpuSensors? sensors = NvidiaGpuSensors.TryCreate(out GpuVendorSensorsResult failure);
            return sensors is null ? failure : GpuVendorSensorsResult.Available(new NvidiaVendorSensors(sensors));
        }
        catch
        {
            return GpuVendorSensorsResult.TransientFailure(NvidiaGpuSensors.StageException);
        }
    }

    public IReadOnlyList<GpuVendorReading> Read()
    {
        try
        {
            IReadOnlyList<NvidiaGpuReading> readings = _sensors.Read();
            if (readings.Count == 0)
            {
                return Array.Empty<GpuVendorReading>();
            }

            string? driverVersion = _sensors.DriverVersion;

            var results = new List<GpuVendorReading>(readings.Count);
            foreach (NvidiaGpuReading r in readings)
            {
                results.Add(new GpuVendorReading
                {
                    Name = r.Name,
                    Luid = r.Luid,
                    TemperatureC = r.TemperatureC,
                    HotspotTemperatureC = r.HotspotTemperatureC,
                    MemoryTemperatureC = r.MemoryTemperatureC,
                    FanPercent = r.FanPercent,
                    FanRpm = r.FanRpm,
                    PowerWatts = r.PowerWatts,
                    PowerLimitWatts = r.PowerLimitWatts,
                    CoreClockMhz = r.CoreClockMhz,
                    MemoryClockMhz = r.MemoryClockMhz,
                    DedicatedTotalBytes = r.DedicatedTotalBytes,
                    DriverVersion = driverVersion,
                });
            }

            return results;
        }
        catch
        {
            return Array.Empty<GpuVendorReading>();
        }
    }

    /// <summary>終了開始時の通知。NVML の再初期化の予約を止める。</summary>
    public void StopInitializationRetries() => _sensors.StopRetries();

    public void Dispose()
    {
        try
        {
            _sensors.Dispose();
        }
        catch
        {
            // Dispose 中の例外は無視する。
        }
    }
}
