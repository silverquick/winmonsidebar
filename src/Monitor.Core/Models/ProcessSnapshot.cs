using Monitor.Core.Alerts;

namespace Monitor.Core.Models;

public sealed record ProcessInfo(
    int Pid,
    string Name,
    double CpuPercent,
    ulong WorkingSetBytes);

/// <summary>プロセスの CPU 張り付き警告（B-12）。<see cref="Level"/> が <see cref="AlertLevel.None"/> 以外のとき、
/// いちばん長く張り付いているプロセスを示す。</summary>
/// <param name="CorePercent">そのプロセスの最新の CPU 使用率（1 コア分を 100 とした %）。</param>
public readonly record struct ProcessAlert(AlertLevel Level, int Pid, string? Name, double CorePercent);

/// <param name="Alert">CPU 張り付きの警告。<see cref="ProcessCpuAlertTracker"/> が Hub のサンプルごとに付ける。</param>
public readonly record struct ProcessSnapshot(IReadOnlyList<ProcessInfo> Processes, ProcessAlert Alert = default)
{
    public static ProcessSnapshot Empty { get; } = new(
        Processes: Array.Empty<ProcessInfo>());
}
