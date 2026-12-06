namespace Monitor.Core.Alerts;

/// <summary>プロセスの CPU 張り付き警告（B-12）の対象。いちばん長く張り付いているプロセス。
/// 対象が変わったときだけ <see cref="ProcessCpuAlertTracker"/> が作る（毎回は作らない）。</summary>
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

    /// <summary>最新の CPU 使用率（1 コア分を 100 とした %）。</summary>
    public double CorePercent { get; internal set; }
}
