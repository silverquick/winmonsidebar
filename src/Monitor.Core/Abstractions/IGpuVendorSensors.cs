namespace Monitor.Core.Abstractions;

/// <summary>
/// GPU ベンダー固有 API（NVAPI 等）から供給される、DXGI/PDH では取れないセンサー群。
/// Monitor.Windows は特定ベンダーの実装（Monitor.Vendors.Nvidia 等）を直接参照しない
/// （層の逆転を避けるため）。<see cref="Providers.GpuProvider"/> のような実装はこのインターフェース
/// を通じて注入されたベンダーセンサーだけを使う。
/// </summary>
public interface IGpuVendorSensors : IDisposable
{
    /// <summary>
    /// 列挙順が安定していること（LUID/名前で照合できない場合のフォールバックとして使われる）。
    /// 例外を投げてはならない。取得できない項目は null を返すこと。
    /// </summary>
    IReadOnlyList<GpuVendorReading> Read();
}

/// <summary>1つの物理 GPU についてベンダー API から読めたセンサー値。取得できなかった項目は
/// 常に null（0 で埋めない）。</summary>
public sealed record GpuVendorReading
{
    public string Name { get; init; } = "";

    /// <summary>DXGI の LUID と突き合わせ可能なら設定する。突き合わせ手段が無いベンダー実装は
    /// 常に null を返してよい（呼び出し側は名前一致・順序一致にフォールバックする）。</summary>
    public long? Luid { get; init; }

    public double? TemperatureC { get; init; }
    public double? HotspotTemperatureC { get; init; }
    public double? MemoryTemperatureC { get; init; }
    public double? FanPercent { get; init; }
    public int? FanRpm { get; init; }
    public double? PowerWatts { get; init; }
    public double? PowerLimitWatts { get; init; }
    public double? CoreClockMhz { get; init; }
    public double? MemoryClockMhz { get; init; }
    public ulong? DedicatedTotalBytes { get; init; }
    public string? DriverVersion { get; init; }
}

/// <summary>ベンダー追加センサーの初期化結果の種類。既定値（0）は再試行しない <see cref="Unsupported"/>。</summary>
public enum GpuVendorSensorsStatus
{
    /// <summary>未対応・非搭載（DLL なし、デバイスなし等）。恒久的なので再試行しない。</summary>
    Unsupported = 0,

    /// <summary>使える。<see cref="GpuVendorSensorsResult.Sensors"/> にインスタンスがある。</summary>
    Available = 1,

    /// <summary>一時的な失敗。呼び出し側は低頻度で初期化を再試行してよい。</summary>
    TransientFailure = 2,
}

/// <summary>
/// ベンダー追加センサーのファクトリが返す初期化結果。失敗理由は定数の段階名と数値コードだけを持ち、
/// 診断文字列は呼び出し側が失敗の開始時にだけ組み立てる（再試行ごとに文字列を作らない）。
/// </summary>
public readonly struct GpuVendorSensorsResult
{
    private GpuVendorSensorsResult(GpuVendorSensorsStatus status, IGpuVendorSensors? sensors, string? failureStage, int failureCode)
    {
        Status = status;
        Sensors = sensors;
        FailureStage = failureStage;
        FailureCode = failureCode;
    }

    public GpuVendorSensorsStatus Status { get; }

    /// <summary><see cref="GpuVendorSensorsStatus.Available"/> のときだけ非 null。</summary>
    public IGpuVendorSensors? Sensors { get; }

    /// <summary>失敗した段階を示す定数文字列（例: "NvAPI_Initialize"）。成功時は null。</summary>
    public string? FailureStage { get; }

    /// <summary>失敗時のネイティブのステータスコード（不明なら 0）。</summary>
    public int FailureCode { get; }

    public static GpuVendorSensorsResult Available(IGpuVendorSensors sensors) =>
        new(GpuVendorSensorsStatus.Available, sensors, null, 0);

    public static GpuVendorSensorsResult Unsupported(string? stage = null, int code = 0) =>
        new(GpuVendorSensorsStatus.Unsupported, null, stage, code);

    public static GpuVendorSensorsResult TransientFailure(string stage, int code = 0) =>
        new(GpuVendorSensorsStatus.TransientFailure, null, stage, code);
}
