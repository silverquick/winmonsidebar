namespace Monitor.Core.Alerts;

/// <summary>プロセスの CPU 張り付き警告（B-12）の対象。いちばん長く張り付いているプロセス。
/// 変更しない値で、<see cref="ProcessCpuAlertTracker"/> が対象か使用率が変わったときだけ作る。</summary>
public sealed class ProcessAlertInfo
{
    internal ProcessAlertInfo(int pid, string name, double corePercent)
    {
        Pid = pid;
        Name = name;
        CorePercent = corePercent;
    }

    public int Pid { get; }
    public string Name { get; }

    /// <summary>CPU 使用率（1 コア分を 100 とした %）。</summary>
    public double CorePercent { get; }
}

/// <summary>
/// 警告の原因（リンク切断のアダプター名・張り付いているプロセス）。警告レベルと同じ公開で確定させ（B-13）、公開ロックの
/// 中の観測と、UI の読み取りに、レベルと食い違わない組として渡す。変更しない値。
/// </summary>
public sealed class AlertDetails
{
    public static AlertDetails None { get; } = new(null, null);

    internal AlertDetails(string? networkLinkName, ProcessAlertInfo? process)
    {
        NetworkLinkName = networkLinkName;
        Process = process;
    }

    /// <summary>リンク切断の警告で、最後に使っていた物理アダプターの名前。</summary>
    public string? NetworkLinkName { get; }

    /// <summary>CPU 張り付きの警告の対象。警告中でなければ null。</summary>
    public ProcessAlertInfo? Process { get; }
}
