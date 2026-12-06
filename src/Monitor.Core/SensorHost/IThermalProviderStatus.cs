namespace Monitor.Core.SensorHost;

/// <summary>センサー ホストが UI へ伝える、温度のプロバイダの状態（<see cref="WireMessageType.Status"/>）。</summary>
public interface IThermalProviderStatus
{
    /// <summary>PawnIO のサービスの状態（診断用の文字列）。</summary>
    string PawnIoStatus { get; }

    /// <summary>初期化が一時的に失敗し、再試行を待っているか（B-17）。</summary>
    bool InitializationPending { get; }
}
