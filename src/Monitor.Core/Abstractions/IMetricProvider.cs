using Monitor.Core.Models;

namespace Monitor.Core.Abstractions;

/// <summary>
/// 失敗ログを補足する、遅延評価の診断。
/// </summary>
public interface IMetricFailureDiagnostics
{
    /// <summary>失敗開始時だけ評価する診断。毎サンプル文字列を作らない。</summary>
    string? LastFailureReason => null;
}

/// <summary>1種類のメトリクスを供給する。Windows API / ベンダーAPI の差し替え境界。</summary>
public interface IMetricProvider<T> : IDisposable, IMetricFailureDiagnostics
{
    string Name { get; }

    /// <summary>
    /// Initialize() 実行後に、このプロバイダが対応・存在するか。一時的な取得失敗では false にしない。
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>直近の Sample が既定値・キャッシュへ退避したか。未対応・非搭載は失敗に含めない。</summary>
    bool LastSampleFailed => false;

    /// <summary>失敗時も Sample の返り値に個別の正常値・保持値・削除を反映済みなら true。</summary>
    bool PreservesPartialSamplesOnFailure => false;

    /// <summary>
    /// 最初の Sample() より前に一度だけ呼ばれる。例外を投げてはならない。
    /// 未対応・非搭載なら IsAvailable を false にして戻る。
    /// </summary>
    void Initialize();

    /// <summary>
    /// バックグラウンドスレッドから一定間隔で呼ばれる。例外を投げてはならない。
    /// elapsed は前回 Sample からの実経過時間。取得不能なら既定値を返し、LastSampleFailed を true にする。
    /// </summary>
    T Sample(TimeSpan elapsed);
}

/// <summary>概要値と詳細値を別コストで取得できるプロバイダの任意拡張。
/// UI は表示状態をこの契約経由で通知し、Core は具体的な UI 型へ依存しない。</summary>
public interface IDetailSamplingProvider
{
    void SetDetailSamplingEnabled(bool enabled);
}

/// <summary>
/// 温度・ファン・電力など、ハードウェア/権限に依存して取れたり取れなかったりするセンサー群。
/// 実装を差し替え可能にするための境界（現状は LibreHardwareMonitor 実装のみ）。
/// </summary>
public interface IThermalProvider : IMetricProvider<ThermalSnapshot>
{
    /// <summary>
    /// このプロバイダが値を出すために管理者権限を必要とするか。
    /// </summary>
    bool RequiresElevation { get; }
}

/// <summary>終了開始時に予約中の再初期化を止める。実行中の処理は Dispose まで所有する。</summary>
public interface IInitializationRetryProvider
{
    void StopInitializationRetries();
}
