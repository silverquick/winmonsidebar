using System.Runtime.InteropServices;
using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// 1 つのプロセスが CPU を張り付かせ続ける状態（B-12）を判定するステートフル部品。Hub のプロセスのレーンが、取得できた
/// サンプルごとに <see cref="Update"/> を呼び、結果を 警告レベルを返す（スナップショットには <see cref="MetricsSnapshot.ProcessAlertLevel"/> として載る）。
/// 入力は、表示用の上位 K 件と、K の外にいる張り付き候補（<see cref="Abstractions.IProcessAlertCandidateSource"/>）の両方。
/// 判定: プロセスの CPU 使用率を 1 コア分を 100 とした値（全体の % × 論理プロセッサ数）に直し、
/// <see cref="AlertThresholdSet.ProcessCpuCorePercent"/> 以上が <see cref="AlertThresholdSet.ProcessCpuDuration"/> 続いたら注意。
/// 基準を 1 コア分にした理由は <see cref="AlertThresholds.ProcessCpuCorePercent"/> のコメントを参照。
/// 発報したあとは、閾値の <see cref="AlertThresholds.ProcessCpuReleaseRatio"/> を下回るまで維持する（境界でのちらつき防止）。
/// プロセスは PID と名前の組で区別する（PID の再利用で別のプロセスの継続時間を引き継がない）。
/// 追跡するのは、プロバイダが返す上位のプロセスの中で閾値以上のものだけ。固定の容量のリストを使い回し、
/// 張り付いたプロセスが現れたとき以外は確保しない。スレッドセーフではない（プロセスのレーンから 1 つのスレッドでだけ呼ぶ）。
/// </summary>
public sealed class ProcessCpuAlertTracker
{
    public static readonly TimeSpan DefaultMaxSampleGap = TimeSpan.FromSeconds(10);

    private struct Entry
    {
        public int Pid;
        public string Name;
        public TimeSpan Sustained;
        public double LastCorePercent;
        public bool Seen;
    }

    private readonly bool _enabled;
    private readonly double _threshold;
    private readonly double _release;
    private readonly TimeSpan _duration;
    private readonly int _logicalProcessors;
    private readonly TimeSpan _maxSampleGap;
    private readonly List<Entry> _entries = new();
    private volatile ProcessAlertInfo? _current;
    private bool _afterGap;

    /// <param name="logicalProcessors">論理プロセッサ数（既定は <see cref="Environment.ProcessorCount"/>）。
    /// <see cref="ProcessInfo.CpuPercent"/> は全体を 100 とした値なので、この数を掛けて 1 コア分を 100 とした値に直す。</param>
    public ProcessCpuAlertTracker(AlertThresholdSet? thresholds = null, int? logicalProcessors = null, TimeSpan? maxSampleGap = null)
    {
        AlertThresholdSet t = thresholds ?? AlertThresholdSet.Default;
        _enabled = t.ProcessCpuAlertEnabled;
        _threshold = t.ProcessCpuCorePercent;
        _release = _threshold * AlertThresholds.ProcessCpuReleaseRatio;
        _duration = t.ProcessCpuDuration;
        _logicalProcessors = Math.Max(1, logicalProcessors ?? Environment.ProcessorCount);
        _maxSampleGap = maxSampleGap ?? DefaultMaxSampleGap;
    }

    /// <summary>警告中の対象（いちばん長く張り付いているプロセス）。警告中でなければ null。別のスレッドから読める。</summary>
    public ProcessAlertInfo? Current => _current;

    /// <summary>取得失敗などで観測が途切れた。まだ発報していない継続は捨てる（欠測をまたいで高負荷を継続と数えない）。
    /// 発報済みの警告は、次の有効な判定まで保つ。</summary>
    public void Invalidate()
    {
        // 回復後の最初のサンプルの使用率は、欠測をはさんだ平均（直前の区間を単独では判定できない）。表示には使えるが、
        // 警告の新しい継続には数えない。次の 1 回は、継続を進めず新しく作りもしない。
        _afterGap = true;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Sustained < _duration)
            {
                _entries.RemoveAt(i);
            }
        }
    }

    /// <param name="top">取得できたプロセス（CPU 使用率の降順の上位 K 件）。</param>
    /// <param name="extra">上位 K 件の外の張り付き候補（無ければ null）。</param>
    /// <param name="elapsed">前回のサンプルからの経過時間。</param>
    public AlertLevel Update(IReadOnlyList<ProcessInfo> top, IReadOnlyList<ProcessInfo>? extra, TimeSpan elapsed)
    {
        if (!_enabled)
        {
            return AlertLevel.None;
        }

        if (elapsed <= TimeSpan.Zero || elapsed > _maxSampleGap)
        {
            // 長い空白（スリープ復帰など）をまたいだ継続は数えない。
            _entries.Clear();
            _current = null;
            return AlertLevel.None;
        }

        bool baselineOnly = _afterGap;
        _afterGap = false;
        Span<Entry> entries = CollectionsMarshal.AsSpan(_entries);
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i].Seen = false;
        }

        Observe(top, elapsed, baselineOnly);
        if (extra is not null)
        {
            Observe(extra, elapsed, baselineOnly);
        }

        // 見えなくなった（閾値の維持の下限を下回った・候補から外れた・終了した）プロセスを捨てる。
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (!_entries[i].Seen)
            {
                _entries.RemoveAt(i);
            }
        }

        int worst = -1;
        for (int i = 0; i < _entries.Count; i++)
        {
            if (_entries[i].Sustained >= _duration && (worst < 0 || _entries[i].Sustained > _entries[worst].Sustained))
            {
                worst = i;
            }
        }

        if (worst < 0)
        {
            _current = null;
            return AlertLevel.None;
        }

        Entry w = _entries[worst];
        ProcessAlertInfo? current = _current;
        if (current is null || current.Pid != w.Pid || !string.Equals(current.Name, w.Name, StringComparison.Ordinal)
            || Math.Abs(current.CorePercent - w.LastCorePercent) >= 1.0)
        {
            // 対象が変わったか、使用率が 1 ポイント以上動いたときだけ作る（変更しない値。公開と一緒に受け渡すため）。
            _current = new ProcessAlertInfo(w.Pid, w.Name, w.LastCorePercent);
        }

        return AlertLevel.Caution;
    }

    private void Observe(IReadOnlyList<ProcessInfo> processes, TimeSpan elapsed, bool baselineOnly)
    {
        for (int i = 0; i < processes.Count; i++)
        {
            ProcessInfo p = processes[i];
            double corePercent = p.CpuPercent * _logicalProcessors;
            if (corePercent < _release)
            {
                continue;
            }

            int index = Find(p);
            if (index >= 0)
            {
                ref Entry entry = ref CollectionsMarshal.AsSpan(_entries)[index];
                if (corePercent >= _threshold)
                {
                    if (!baselineOnly)
                    {
                        entry.Sustained += elapsed;
                    }
                }
                else if (entry.Sustained < _duration)
                {
                    // 閾値を下回った。まだ発報していなければ、継続は途切れた（呼び出し側の掃除で捨てる）。発報後は維持する。
                    continue;
                }

                entry.LastCorePercent = corePercent;
                entry.Seen = true;
            }
            else if (corePercent >= _threshold && !baselineOnly)
            {
                // 新しく閾値以上になった。この間隔の計測値が閾値以上だったので、継続はこの間隔から数える。
                _entries.Add(new Entry { Pid = p.Pid, Name = p.Name, Sustained = elapsed, LastCorePercent = corePercent, Seen = true });
            }
        }
    }

    private int Find(ProcessInfo p)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            Entry e = _entries[i];
            if (e.Pid == p.Pid && string.Equals(e.Name, p.Name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
