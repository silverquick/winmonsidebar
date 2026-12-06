using System.Collections.ObjectModel;
using System.Globalization;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「プロセス」セクション（上位 N 件）。展開状態に合わせて Hub のプロセス一覧の計測を切り替える。
/// 見出しの警告はプロセスの CPU 張り付き（B-12）。</summary>
public sealed class ProcessSectionViewModel : SectionViewModel
{
    private readonly int _topProcessCount;
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    // プロセス一覧は 2 秒ごとのプロバイダが返す同じリストを fast tick にそのまま載せている。参照が変わった時だけ行を更新する。
    private IReadOnlyList<ProcessInfo>? _lastProcesses;

    // 通常の要約（"上位 N 件"）と、警告中の要約に使っているプロセス。警告の対象が変わったときだけ文字列を作る。
    private readonly string _defaultSummary;
    private int _alertSummaryPid = -1;
    private string? _alertSummaryName;

    internal ProcessSectionViewModel(SidebarContext context, int topProcessCount)
        : base(context, "process")
    {
        _topProcessCount = topProcessCount;
        Rows = new ObservableCollection<ProcessRowViewModel>();
        Context.Hub.SetProcessSamplingEnabled(IsExpanded);
        _defaultSummary = string.Create(CultureInfo.InvariantCulture, $"上位 {_topProcessCount} 件");
        Summary = _defaultSummary;
    }

    public ObservableCollection<ProcessRowViewModel> Rows { get; }

    private protected override void OnExpandedChanged(bool expanded)
    {
        Context.Hub.SetProcessSamplingEnabled(expanded);

        if (expanded)
        {
            Context.TryRefreshFromLatest(out MetricsSnapshot? latest);
            IReadOnlyList<ProcessInfo> processes = latest?.Processes.Processes ?? Array.Empty<ProcessInfo>();
            UpdateRows(processes);
            _lastProcesses = processes;
        }
    }

    internal override void OnAvailabilityChanged(MetricSources changed)
    {
        if ((changed & MetricSources.Processes) != 0)
        {
            _lastProcesses = null;
            Summary = IsUnavailable(MetricSources.Processes) ? "—" : _defaultSummary;
            _alertSummaryPid = -1;
            _alertSummaryName = null;
        }
    }

    /// <summary>展開中で、プロセス一覧の参照が変わったときだけ行を更新する。</summary>
    internal void ApplyIfChanged(IReadOnlyList<ProcessInfo> processes)
    {
        if (IsExpanded && !ReferenceEquals(processes, _lastProcesses))
        {
            UpdateRows(processes);
            _lastProcesses = processes;
        }
    }

    /// <summary>プロセスの CPU 張り付きの警告を見出しに反映する（折りたたみ中も更新）。要約は警告の対象のプロセスに替える。</summary>
    internal void ApplyAlert(AlertLevel level, ProcessAlertInfo? info)
    {
        bool unavailable = IsUnavailable(MetricSources.Processes);
        PulseSuppressed = NextPulseSuppressed(unavailable, ref _wasUnavailable);
        if (unavailable)
        {
            // 要約の "—" は OnAvailabilityChanged が出す。
            AlertLevel = AlertLevel.None;
            return;
        }

        // 警告の対象はトラッカーから読む（スナップショットには載せない）。対象が取れなければ、要約は通常のまま。
        ProcessAlertInfo? alert = level == AlertLevel.None ? null : info;
        AlertLevel = level;
        if (alert is null)
        {
            if (_alertSummaryPid >= 0)
            {
                _alertSummaryPid = -1;
                _alertSummaryName = null;
                Summary = _defaultSummary;
            }

            return;
        }

        if (_alertSummaryPid != alert.Pid || !string.Equals(_alertSummaryName, alert.Name, StringComparison.Ordinal))
        {
            _alertSummaryPid = alert.Pid;
            _alertSummaryName = alert.Name;
            Summary = string.Create(CultureInfo.InvariantCulture, $"{alert.Name} が CPU を占有");
        }
    }

    /// <summary>
    /// 上位N件のプロセスを、既存行を PID で照合しながら差分更新する。
    /// 毎回 Clear→Add するとちらつくため、足りない/余る分だけ追加削除する。
    /// </summary>
    private void UpdateRows(IReadOnlyList<ProcessInfo> processes)
    {

        int topCount = Math.Min(_topProcessCount, processes.Count);

        // 上位に残っていない既存行を削除する。
        for (int i = Rows.Count - 1; i >= 0; i--)
        {
            int pid = Rows[i].Pid;
            bool stillPresent = false;
            for (int j = 0; j < topCount; j++)
            {
                if (processes[j].Pid == pid)
                {
                    stillPresent = true;
                    break;
                }
            }

            if (!stillPresent)
            {
                Rows.RemoveAt(i);
            }
        }

        for (int i = 0; i < topCount; i++)
        {
            ProcessInfo info = processes[i];

            int existingIndex = -1;
            for (int j = 0; j < Rows.Count; j++)
            {
                if (Rows[j].Pid == info.Pid)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                var row = new ProcessRowViewModel(info.Pid);
                row.Update(info, IsUnavailable(MetricSources.Processes));
                int insertIndex = Math.Min(i, Rows.Count);
                Rows.Insert(insertIndex, row);
            }
            else
            {
                Rows[existingIndex].Update(info, IsUnavailable(MetricSources.Processes));
                if (existingIndex != i)
                {
                    Rows.Move(existingIndex, i);
                }
            }
        }
    }
}
