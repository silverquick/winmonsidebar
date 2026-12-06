using Monitor.Core.Models;

namespace Monitor.Core.Abstractions;

/// <summary>
/// 表示用の上位 K 件の外にいるが、CPU 張り付きの警告（B-12）の判定には必要なプロセスを返せるプロバイダ。
/// 直前の <c>Sample</c> で、警告の維持の下限以上を使っていて上位 K 件に入らなかったプロセス。
/// 警告を有効にしたときだけ、使用率が高いプロセスの分の確保が増える。同じレーンの <c>Sample</c> の直後に読む。
/// </summary>
public interface IProcessAlertCandidateSource
{
    IReadOnlyList<ProcessInfo> AlertCandidates { get; }
}
