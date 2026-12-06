using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>
/// 全プロセスをサンプリングし、CPU 使用率上位 K 件のみをスナップショットとして生成・返却する。
/// サイドバー UI は上位数件しか表示しないため、全プロセスの ProcessInfo 実体化や全ソートは行わず、
/// bounded min-heap により上位 K 件のみを選抜する。
/// ただし、正確な順位算出および PID 再利用検出のために、全プロセスの PID / 生成時刻 / CPU 時間は取得し、
/// 前回収集情報（PrevSamples）は全件更新する。
/// 2 秒間隔（MetricsHub の SlowInterval）でバックグラウンドスレッドから呼ばれる想定。
/// </summary>
public sealed partial class ProcessProvider : IMetricProvider<ProcessSnapshot>, IProcessAlertCandidateSource
{
    /// <summary>プロセスの CPU 時間・生成時刻の単位（100ns）が 1 秒あたりに何刻みか。</summary>
    private const double HundredNsTicksPerSecond = 10_000_000.0;

    private readonly int _topProcessCount;

    /// <summary>
    /// 直近サンプル時点の値。CreationTime100ns は PID 再利用を検出するための識別子として保持する
    /// （PID が一致していても生成時刻が異なれば別プロセスとみなし、差分計算を行わず 0 を返す）。
    /// </summary>
    internal readonly record struct PrevSample(ulong CreationTime100ns, ulong CpuTime100ns);

    /// <summary>
    /// 順位選抜用の軽量な値型候補。ProcessInfo オブジェクトやプロセス名文字列の割り当てを抑える。
    /// </summary>
    internal readonly record struct ProcessCandidate(int Index, int Pid, double CpuPercent);

    /// <summary>
    /// Bounded min-heap 用の比較器。
    /// min-heap の根（Peek）には「現在の上位 K 件の中で最も優先度の低い（脱落候補の）要素」が来るようにする。
    /// 優先度: CPU 使用率が高い順 ＞ PID が小さい順（同率時の tie-break）。
    /// したがって、CPU% が低いもの、または同率で PID が大きいものを「小さい（根に近い）」と判定する。
    /// </summary>
    internal sealed class CandidateMinHeapComparer : IComparer<ProcessCandidate>
    {
        public static CandidateMinHeapComparer Instance { get; } = new();

        public int Compare(ProcessCandidate x, ProcessCandidate y)
        {
            int cpuCompare = x.CpuPercent.CompareTo(y.CpuPercent);
            if (cpuCompare != 0)
            {
                return cpuCompare;
            }

            // 同率時は PID 昇順が優先（優先度が高い）。
            // min-heap では優先度の低い（PID の大きい）要素を根にするため、y と x を逆順で比較する。
            return y.Pid.CompareTo(x.Pid);
        }
    }

    private Dictionary<int, PrevSample> _prevSamples = new();
    // 毎回作り直さず、前回の辞書と交互に使う（B-07）。今回生きているプロセスの分だけを積み直すので、終了済みの
    // エントリは自然に消える。
    private Dictionary<int, PrevSample> _nextPrevSamples = new();
    private readonly IProcessList _table;
    private readonly SystemProcessTable? _ownedTable;
    private readonly ProcessTimesReader _readTimes;
    private readonly Func<bool> _isElevated;
    private readonly Func<bool> _enableDebugPrivilege;
    private readonly PriorityQueue<ProcessCandidate, ProcessCandidate> _heap;
    private readonly ProcessCandidate[] _topBuffer;
    private ProcessInfo[] _lastResults = Array.Empty<ProcessInfo>();
    private bool _disposed;

    /// <summary>プロセスのハンドルから作成時刻と CPU 時間（カーネル+ユーザー、100ns 単位）を読む。開けなければ <c>false</c>。</summary>
    internal delegate bool ProcessTimesReader(int pid, out ulong creation100ns, out ulong cpuTime100ns);

    // CPU 張り付きの警告（B-12）用。表示の上位 K 件に入らなくても、この使用率（全体を 100 とした %）以上のプロセスは
    // AlertCandidates に載せる。0 なら集めない（既定。警告を無効にしているときは確保も増えない）。
    private readonly double _alertMinCpuPercent;
    private readonly List<ProcessCandidate> _alertScratch = new();
    private readonly List<ProcessInfo> _alertCandidates = new();
    private static readonly IReadOnlyList<ProcessInfo> NoCandidates = Array.Empty<ProcessInfo>();

    // 取得に失敗した間隔。次の成功では、前回の成功からの CPU 時間の差を、この間隔を足した時間で割る
    // （失敗をまたいだ差分を 1 回分の間隔で割って、使用率を水増ししない）。
    private TimeSpan _pendingElapsed;

    /// <param name="alertMinCpuPercent">警告の維持の下限に当たる、全体を 100 とした CPU 使用率。0 なら警告用の候補を集めない。</param>
    public ProcessProvider(int topProcessCount = 8, double alertMinCpuPercent = 0)
        : this(topProcessCount, null, null, null, null, alertMinCpuPercent)
    {
    }

    /// <inheritdoc />
    public IReadOnlyList<ProcessInfo> AlertCandidates => _alertCandidates.Count == 0 ? NoCandidates : _alertCandidates;

    /// <param name="list">プロセスの一覧。null なら <see cref="SystemProcessTable"/>（このプロバイダが所有して破棄する）。</param>
    /// <param name="readTimes">CPU 時間の読み取り。null なら <c>OpenProcess</c> + <c>GetProcessTimes</c>。</param>
    /// <param name="isElevated">昇格しているか。null ならトークンで判定する。</param>
    /// <param name="enableDebugPrivilege">SeDebugPrivilege を有効にする。null なら本物。昇格しているときだけ <see cref="Initialize"/> が 1 回呼ぶ。</param>
    internal ProcessProvider(
        int topProcessCount,
        IProcessList? list,
        ProcessTimesReader? readTimes,
        Func<bool>? isElevated,
        Func<bool>? enableDebugPrivilege,
        double alertMinCpuPercent = 0)
    {
        _topProcessCount = Math.Max(1, topProcessCount);
        _alertMinCpuPercent = Math.Max(0.0, alertMinCpuPercent);
        _ownedTable = list is null ? new SystemProcessTable() : null;
        _table = list ?? _ownedTable!;
        _readTimes = readTimes ?? ReadProcessTimes;
        _isElevated = isElevated ?? DebugPrivilege.IsProcessElevated;
        _enableDebugPrivilege = enableDebugPrivilege ?? DebugPrivilege.TryEnable;
        _heap = new PriorityQueue<ProcessCandidate, ProcessCandidate>(_topProcessCount, CandidateMinHeapComparer.Instance);
        _topBuffer = new ProcessCandidate[_topProcessCount];
    }

    public int TopProcessCount => _topProcessCount;

    /// <summary>昇格していて、SeDebugPrivilege を有効にできたか（<see cref="Initialize"/> の結果）。</summary>
    internal bool DebugPrivilegeEnabled { get; private set; }

    internal IReadOnlyDictionary<int, PrevSample> PrevSamples => _prevSamples;

    public string Name => "Process";

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public void Initialize()
    {
        try
        {
            // 変更前は Process.GetProcesses() が .NET の ProcessManager 経由で、特権があれば SeDebugPrivilege を有効にしていた。
            // 一覧を NtQuerySystemInformation へ替えても、昇格しているときは明示的に有効にして、OpenProcess が通る範囲
            // （DACL の厳しいサービスなど）を変えない。非昇格では何もしない。
            if (_isElevated())
            {
                DebugPrivilegeEnabled = _enableDebugPrivilege();
            }
        }
        catch
        {
            DebugPrivilegeEnabled = false;
        }

        try
        {
            // プロセス一覧は NtQuerySystemInformation で読み、失敗しても例外にはしないため、
            // このプロバイダ自体は常に利用可能とする（読めなかったサンプルは LastSampleFailed で通知する）。
            IsAvailable = true;
        }
        catch
        {
            LastSampleFailed = true;
            IsAvailable = true;
        }
    }

    public ProcessSnapshot Sample(TimeSpan elapsed)
    {
        if (!IsAvailable)
        {
            return ProcessSnapshot.Empty;
        }

        LastSampleFailed = false;
        try
        {
            ProcessSnapshot snapshot = SampleCore(elapsed + _pendingElapsed);
            if (LastSampleFailed)
            {
                _pendingElapsed += elapsed;
                _alertCandidates.Clear();
            }
            else
            {
                _pendingElapsed = TimeSpan.Zero;
            }

            return snapshot;
        }
        catch
        {
            LastSampleFailed = true;
            _pendingElapsed += elapsed;
            _alertCandidates.Clear();
            return ProcessSnapshot.Empty;
        }
    }

    private ProcessSnapshot SampleCore(TimeSpan elapsed)
    {
        double elapsedSeconds = elapsed.TotalSeconds > 0 ? elapsed.TotalSeconds : 0.0;
        int processorCount = Math.Max(1, Environment.ProcessorCount);

        // 全プロセスを使い回すネイティブのバッファに読み込む（Process.GetProcesses() はマネージドの確保が大きい）。
        if (!_table.Refresh())
        {
            LastSampleFailed = true;
            return ProcessSnapshot.Empty;
        }

        _alertScratch.Clear();
        _alertCandidates.Clear();

        // 前回値は「今回生きているプロセスの分」だけを別の辞書に積み直す。
        Dictionary<int, PrevSample> nextPrevSamples = _nextPrevSamples;
        nextPrevSamples.Clear();
        PriorityQueue<ProcessCandidate, ProcessCandidate> heap = _heap;
        heap.Clear();

        for (int offset = _table.First; offset >= 0; offset = _table.Next(offset))
        {
            int pid = _table.Pid(offset);
            double cpuPercent = 0.0;

            // PROCESS_QUERY_LIMITED_INFORMATION は保護プロセス(System, Registry, csrss 等)に対しては
            // それでも失敗しうる。その場合は CPU% は 0 のままになる。
            // ハンドルの作成時刻が今回の一覧のものと違えば、一覧の取得とハンドルを開くあいだに PID が別のプロセスに
            // 再利用されている。別個体の時間を混ぜないよう、CPU% は 0 とし、前回値にも積まない。
            if (_readTimes(pid, out ulong creation100ns, out ulong cpuTime100ns) && creation100ns == _table.CreateTime(offset))
            {
                cpuPercent = CalculateCpuPercent(
                    creation100ns,
                    cpuTime100ns,
                    pid,
                    _prevSamples,
                    elapsedSeconds,
                    processorCount);

                nextPrevSamples[pid] = new PrevSample(creation100ns, cpuTime100ns);
            }

            var candidate = new ProcessCandidate(offset, pid, cpuPercent);
            AddCandidate(heap, candidate, _topProcessCount);
            if (_alertMinCpuPercent > 0 && cpuPercent >= _alertMinCpuPercent)
            {
                _alertScratch.Add(candidate);
            }
        }

        // 辞書を入れ替える（今回の分が次回の「前回値」になる）。
        _nextPrevSamples = _prevSamples;
        _prevSamples = nextPrevSamples;

        int count = DrainTopCandidates(heap, _topBuffer);

        // 選抜された上位 K 件についてのみ ProcessInfo を実体化する。名前は前回の結果に同じものがあれば使い回す。
        var results = new ProcessInfo[count];
        for (int i = 0; i < count; i++)
        {
            ProcessCandidate candidate = _topBuffer[i];
            results[i] = new ProcessInfo(
                candidate.Pid,
                NameOf(candidate.Pid, _table.ShortName(candidate.Index)),
                candidate.CpuPercent,
                _table.WorkingSetBytes(candidate.Index));
        }

        // 上位 K 件の外にいる張り付き候補（警告用）。名前は候補になったプロセスだけ取る。
        for (int i = 0; i < _alertScratch.Count; i++)
        {
            ProcessCandidate extra = _alertScratch[i];
            bool inTop = false;
            for (int j = 0; j < count; j++)
            {
                if (_topBuffer[j].Index == extra.Index)
                {
                    inTop = true;
                    break;
                }
            }

            if (inTop)
            {
                continue;
            }

            ReadOnlySpan<char> extraName = _table.ShortName(extra.Index);
            _alertCandidates.Add(new ProcessInfo(
                extra.Pid, extraName.IsEmpty ? FallbackName(extra.Pid) : new string(extraName), extra.CpuPercent, 0));
        }

        _lastResults = results;
        return new ProcessSnapshot(results);
    }

    /// <summary>OpenProcess + GetProcessTimes。ハンドルは生の値で開閉する（SafeHandle を作らない）。例外は投げない。</summary>
    private static bool ReadProcessTimes(int pid, out ulong creation100ns, out ulong cpuTime100ns)
    {
        creation100ns = 0;
        cpuTime100ns = 0;
        nint handle = Kernel32.OpenProcessHandle(Kernel32.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == 0)
        {
            return false;
        }

        try
        {
            if (!Kernel32.GetProcessTimes(handle, out FILETIME creation, out _, out FILETIME kernel, out FILETIME user))
            {
                return false;
            }

            creation100ns = creation.ToUInt64();
            cpuTime100ns = kernel.ToUInt64() + user.ToUInt64();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Kernel32.CloseHandle(handle);
        }
    }

    /// <summary>イメージ名が空のプロセスの名前。.NET の <c>Process.ProcessName</c> と同じく、PID 0 は "Idle"、
    /// システムプロセス（PID 4）は "System"、それ以外は PID の数値。</summary>
    internal static string FallbackName(int pid) => pid switch
    {
        0 => "Idle",
        4 => "System",
        _ => pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>名前の文字列。前回の上位に同じ PID・同じ名前があれば、その文字列を返して確保しない。</summary>
    private string NameOf(int pid, ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            name = FallbackName(pid);
        }

        ProcessInfo[] previous = _lastResults;
        for (int i = 0; i < previous.Length; i++)
        {
            ProcessInfo info = previous[i];
            if (info.Pid == pid && name.SequenceEqual(info.Name))
            {
                return info.Name;
            }
        }

        return new string(name);
    }

    internal static double CalculateCpuPercent(
        ulong creation100ns,
        ulong? cpuTime100ns,
        int pid,
        IReadOnlyDictionary<int, PrevSample> prevSamples,
        double elapsedSeconds,
        int processorCount)
    {
        // PID は再利用されるため、生成時刻が前回と一致する場合のみ差分を採用する。
        // 一致しない（= 別プロセス）場合は前回値を使わず 0 を返す。
        if (prevSamples.TryGetValue(pid, out PrevSample prev) && prev.CreationTime100ns == creation100ns)
        {
            if (cpuTime100ns is ulong cpuNow && elapsedSeconds > 0)
            {
                ulong cpuDiff = cpuNow >= prev.CpuTime100ns ? cpuNow - prev.CpuTime100ns : 0;
                double denom = elapsedSeconds * processorCount * HundredNsTicksPerSecond;
                double cpuPercent = denom > 0 ? cpuDiff / denom * Percent.Max : 0.0;
                return Percent.Clamp(cpuPercent);
            }
        }

        return 0.0;
    }

    internal static void AddCandidate(
        PriorityQueue<ProcessCandidate, ProcessCandidate> heap,
        ProcessCandidate candidate,
        int topCount)
    {
        if (heap.Count < topCount)
        {
            heap.Enqueue(candidate, candidate);
        }
        else if (CandidateMinHeapComparer.Instance.Compare(candidate, heap.Peek()) > 0)
        {
            heap.Dequeue();
            heap.Enqueue(candidate, candidate);
        }
    }

    /// <summary><paramref name="heap"/> の中身を、CPU% 降順（同率は PID 昇順）で <paramref name="destination"/> の先頭から詰める。
    /// 詰めた件数を返す。配列を新しく作らない（<paramref name="destination"/> は <paramref name="heap"/> の件数以上の長さ）。</summary>
    internal static int DrainTopCandidates(PriorityQueue<ProcessCandidate, ProcessCandidate> heap, ProcessCandidate[] destination)
    {
        int count = heap.Count;
        // min-heap から取り出すと小さい（優先度の低い）順に出てくるため、後ろから詰める。
        for (int i = count - 1; i >= 0; i--)
        {
            destination[i] = heap.Dequeue();
        }

        return count;
    }

    internal static ProcessCandidate[] DrainTopCandidates(PriorityQueue<ProcessCandidate, ProcessCandidate> heap)
    {
        int count = heap.Count;
        var topCandidates = new ProcessCandidate[count];
        // min-heap から取り出すと小さい（優先度の低い）順に出てくるため、
        // 配列の後ろから詰めることで CPU% 降順（同率は PID 昇順）にする。
        for (int i = count - 1; i >= 0; i--)
        {
            topCandidates[i] = heap.Dequeue();
        }

        return topCandidates;
    }

    internal static ProcessCandidate[] SelectTopCandidates(IEnumerable<ProcessCandidate> candidates, int topCount)
    {
        int k = Math.Max(1, topCount);
        var heap = new PriorityQueue<ProcessCandidate, ProcessCandidate>(k, CandidateMinHeapComparer.Instance);

        foreach (ProcessCandidate candidate in candidates)
        {
            AddCandidate(heap, candidate, k);
        }

        return DrainTopCandidates(heap);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _ownedTable?.Dispose();
    }
}
