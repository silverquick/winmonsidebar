using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>Supplies <see cref="VolumeSnapshot"/> for every logical drive on the machine (drive letters
/// C: through Z:), independent of whether the drive maps to a local physical disk. Unlike
/// <see cref="DiskProvider"/>'s per-physical-disk volumes, this includes network drives, which never
/// resolve to a physical disk.
///
/// Capacity queries (<c>GetDiskFreeSpaceExW</c> in particular) can block for tens of seconds on an
/// unreachable network drive. To keep <see cref="Sample"/> non-blocking - it is called from
/// <c>MetricsHub</c>'s single sampling thread, and a slow Sample() there stalls every other metric too -
/// all actual drive I/O happens on a background <see cref="Task"/> that refreshes a cached snapshot list
/// roughly every <see cref="RefreshInterval"/>. Sample() only ever reads that cache and never awaits
/// anything.</summary>
public sealed partial class VolumeProvider : IMetricProvider<IReadOnlyList<VolumeSnapshot>>
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);

    private CancellationTokenSource? _cts;
    private Task? _refreshTask;
    private DateTime _lastRefreshStartUtc = DateTime.MinValue;
    private readonly object _cacheGate = new();
    private bool _refreshFailed;
    private bool _disposed;
    internal readonly record struct VolumeReadResult(VolumeSnapshot Snapshot, bool Failed, int ErrorCode = 0, Type? ExceptionType = null);
    private VolumeReadResult? _refreshFailure;
    private VolumeReadResult? _sampleFailure;
    public string? LastFailureReason => _sampleFailure is { } f
        ? $"{f.Snapshot.DriveLetter} ({f.Snapshot.Kind}): Win32={f.ErrorCode}, exception={f.ExceptionType?.Name ?? "none"}" : null;

    private void RecordRefreshFailure(VolumeReadResult failure)
    {
        lock (_cacheGate)
        {
            if (_disposed) return;
            if (!_refreshFailed) _refreshFailure = failure;
            _refreshFailed = true;
        }
    }

    private void RecordRefreshException(Exception exception) => RecordRefreshFailure(
        new VolumeReadResult(new VolumeSnapshot { DriveLetter = "drive enumeration/refresh", Kind = VolumeKind.Unknown }, true, ExceptionType: exception.GetType()));
    internal Func<string, VolumeReadResult>? ReadVolumeForTest { get; set; }
    internal Func<string[]>? ReadDriveNamesForTest { get; set; }
    /// <summary>HKCU\Network の (ドライブ文字 "Z:", RemotePath) 一覧の読み取りを差し替える。</summary>
    internal Func<(string Letter, string? RemotePath)[]>? ReadPersistentMappingsForTest { get; set; }
    /// <summary>補ったネットワークドライブ (ドライブ文字, UNC パス) の容量取得を差し替える。</summary>
    internal Func<string, string, VolumeReadResult>? ReadUncVolumeForTest { get; set; }
    /// <summary>Win32 の容量取得結果（エラーコード）の層を差し替える。引数は問い合わせるパス。</summary>
    internal Func<string, UncCapacity>? QueryUncCapacityForTest { get; set; }
    /// <summary>更新の途中で、完了済みの結果を公開する間隔。</summary>
    internal TimeSpan PublishIntervalForTest { get; set; } = TimeSpan.FromMilliseconds(500);
    /// <summary>補った UNC の完了を 1 回の更新で待つ猶予（補完の UNC だけに適用する）。超えた分は次の更新へ持ち越す。</summary>
    internal TimeSpan UncGraceForTest { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>結果を取り込んだ直後（ドライブ文字）と、キャッシュを公開した直後に呼ぶ。テストの同期用。</summary>
    internal Action<string>? ResultMergedForTest { get; set; }
    internal Action? CachePublishedForTest { get; set; }
    /// <summary>UNC 照会タスクの本体が、終了確認の前に呼ぶ。テストの同期用。</summary>
    internal Action? UncTaskStartingForTest { get; set; }
    /// <summary>補った UNC の照会タスクが完了した後（Task.IsCompleted が真になってから）に、ドライブ文字を渡して呼ぶ。テストの同期用。</summary>
    internal Action<string>? UncReadCompletedForTest { get; set; }
    private readonly Action<string>? _log;
    private readonly bool _supplementEnabled;
    private readonly TimeProvider _time;
    // 補ったドライブの状態。_cacheGate の下でだけ読み書きする（Dispose も同じロックで破棄し、_disposed を立てる）。
    private readonly SupplementState _supplement = new();

    /// <summary>ドライブ文字ごとに 1 本だけ持つ UNC の照会。照会したパス（正規化済み）と、取り込み済みかを持つ。</summary>
    private sealed class UncRead(string letter, string path, Task<VolumeReadResult> task)
    {
        public string Letter { get; } = letter;
        public string Path { get; } = path;
        public Task<VolumeReadResult> Task { get; } = task;
        public bool Consumed { get; set; }

        /// <summary>完了の通知を登録済みか。照会 1 本につき 1 回だけ登録する（更新のたびに足すと、不通の共有で通知が積み上がる）。</summary>
        public bool Watched { get; set; }

        /// <summary>完了を知らせる先の更新。今の更新が持ち替え、更新を終えるときに外す。</summary>
        public volatile RefreshRun? Target;

        public void OnCompleted() => Target?.Post(WakeKind.Unc, this);
    }

    /// <summary>補ったドライブの状態を 1 か所にまとめる。_cacheGate の下でだけ触る。</summary>
    private sealed class SupplementState
    {
        /// <summary>最後に観測できた記憶先（文字 → 正規化済みパス、可視ドライブの除外前）。読み取りに失敗した回は更新しない。</summary>
        public Dictionary<string, string>? LastObserved;
        /// <summary>文字ごとの進行中（または未取り込み）の照会。同時に 1 本まで。パスが変わっても、完了するまで新しく起動しない。</summary>
        public readonly Dictionary<string, UncRead> InFlight = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>取得不能（認証系・取得失敗）をログした文字 → その時点のパス。</summary>
        public readonly Dictionary<string, string> UnavailableLogged = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>キャッシュが補完由来の文字 → そのパス（照会元の区別に使う）。</summary>
        public readonly Dictionary<string, string> CachedFrom = new(StringComparer.OrdinalIgnoreCase);

        public void Clear()
        {
            LastObserved = null;
            InFlight.Clear();
            UnavailableLogged.Clear();
            CachedFrom.Clear();
        }
    }

    private enum WakeKind : byte { Local, Unc, Tick, Grace, Cancel }

    /// <summary>更新中の待ち合わせに届く通知。<see cref="Run"/> が今の更新と違うものは、前の更新から遅れて届いたので捨てる。</summary>
    private readonly struct Wake(RefreshRun run, WakeKind kind, object? payload)
    {
        public RefreshRun Run { get; } = run;
        public WakeKind Kind { get; } = kind;
        public object? Payload { get; } = payload;
    }

    /// <summary>更新 1 回ぶんの識別子。タイマー・取り消し・読み取りの完了が、通知の宛先を区別するために持つ。</summary>
    private sealed class RefreshRun(ChannelWriter<Wake> inbox, CancellationToken token)
    {
        public CancellationToken Token { get; } = token;

        public void Post(WakeKind kind, object? payload = null) => inbox.TryWrite(new Wake(this, kind, payload));

        public static readonly TimerCallback TickCallback = static s => ((RefreshRun)s!).Post(WakeKind.Tick);
        public static readonly TimerCallback GraceCallback = static s => ((RefreshRun)s!).Post(WakeKind.Grace);
        public static readonly Action<object?> CancelCallback = static s => ((RefreshRun)s!).Post(WakeKind.Cancel);
    }

    /// <summary>ローカルのドライブ 1 本ぶんの読み取り。スレッドプールで走り、結果を持ったまま <see cref="WakeKind.Local"/> を届ける。
    /// 更新をまたいで使い回す（読み取りが済んで取り込まれたあとだけ）。</summary>
    private sealed class ReadWork : IThreadPoolWorkItem
    {
        private VolumeProvider? _owner;
        private RefreshRun? _run;
        private string _driveName = "";
        public VolumeReadResult Result;
        public Exception? Error;

        public void Start(VolumeProvider owner, RefreshRun run, string driveName)
        {
            _owner = owner;
            _run = run;
            _driveName = driveName;
            Result = default;
            Error = null;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        public void Execute()
        {
            RefreshRun run = _run!;
            if (!run.Token.IsCancellationRequested)
            {
                try
                {
                    VolumeProvider owner = _owner!;
                    Result = owner.ReadVolumeForTest is { } read ? read(_driveName) : ReadVolumeSafe(_driveName);
                }
                catch (Exception ex)
                {
                    Error = ex;
                }
            }

            run.Post(WakeKind.Local, this);
        }
    }

    /// <summary>更新 1 回ぶんの作業用の入れ物。更新をまたいで使い回し、同時に 1 つの更新だけが持つ。</summary>
    private sealed class RefreshScratch
    {
        public readonly Channel<Wake> Inbox = Channel.CreateUnbounded<Wake>(new UnboundedChannelOptions
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
        });
        public readonly Dictionary<string, VolumeSnapshot> Working = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> ActiveLetters = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<UncRead> UncPending = new();
        public readonly Dictionary<string, string> Supplements = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>HKCU\Network を読み込む先。取り込めたら「最後に観測できた記憶先」と入れ替える。</summary>
        public Dictionary<string, string> Observed = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Keys = new();
        public readonly List<ReadWork> Works = new();
        /// <summary>読み取りに出して、まだ取り込んでいない件数。0 でなければ入れ物は使い回さない。</summary>
        public int LocalPending;
        private readonly Dictionary<string, string> _letters = new(StringComparer.Ordinal);

        public ReadWork WorkAt(int index)
        {
            while (Works.Count <= index) Works.Add(new ReadWork());
            return Works[index];
        }

        /// <summary>"C:\" から "C:" を求める。ドライブ名は変わらないので、文字列を作り直さず覚える（上限つき）。</summary>
        public string LetterOf(string driveName)
        {
            if (_letters.TryGetValue(driveName, out string? letter)) return letter;
            letter = driveName.TrimEnd('\\');
            if (_letters.Count < 64) _letters[driveName] = letter;
            return letter;
        }

        public void Reset()
        {
            Working.Clear();
            ActiveLetters.Clear();
            UncPending.Clear();
            Supplements.Clear();
            Observed.Clear();
            Keys.Clear();
            LocalPending = 0;
        }
    }

    private RefreshScratch? _scratch;

    private int _uncWatchRegistrations;

    /// <summary>テスト用: UNC の照会の完了通知を登録した回数（照会 1 本につき 1 回のはず）。</summary>
    internal int UncWatchRegistrationsForTest => Volatile.Read(ref _uncWatchRegistrations);

    private static bool SamePath(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <param name="log">診断ログの出力先（プロバイダには再入しないこと）。</param>
    /// <param name="supplementEnabled">HKCU\Network からの補完を行うか。null なら起動時に 1 回だけ、
    /// トークンの昇格状態（管理者として昇格しているか）で決める。</param>
    /// <param name="timeProvider">更新の途中公開と UNC 待機の時間。テストで差し替える。</param>
    public VolumeProvider(Action<string>? log = null, bool? supplementEnabled = null, TimeProvider? timeProvider = null)
    {
        _log = log;
        _supplementEnabled = supplementEnabled ?? IsProcessElevated();
        _time = timeProvider ?? TimeProvider.System;
    }

    private static bool IsProcessElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
    internal Task RefreshForTest() => RefreshAsync(CancellationToken.None);
    private volatile IReadOnlyList<VolumeSnapshot> _cache = Array.Empty<VolumeSnapshot>();

    public string Name => "Volumes";
    public bool PreservesPartialSamplesOnFailure => true;

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public void Initialize()
    {
        lock (_cacheGate)
        {
            _disposed = false;
            _cts = new CancellationTokenSource();
            IsAvailable = true;
        }

        // Kick off the first refresh but never wait on it here: Initialize() runs sequentially with
        // every other provider's Initialize() on MetricsHub's startup path, and blocking here would
        // delay CPU/memory/etc. from ever producing a first sample if a network drive is unresponsive.
        TriggerRefreshIfDue(force: true);
    }

    public IReadOnlyList<VolumeSnapshot> Sample(TimeSpan elapsed)
    {
        TriggerRefreshIfDue(force: false);
        lock (_cacheGate)
        {
            if (_disposed)
            {
                LastSampleFailed = false;
                return Array.Empty<VolumeSnapshot>();
            }

            LastSampleFailed = _refreshFailed;
            _sampleFailure = _refreshFailure;
            return _cache;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? refreshTask;

        lock (_cacheGate)
        {
            _disposed = true;
            cts = _cts;
            refreshTask = _refreshTask;
            _cts = null;
            _refreshTask = null;
            _cache = Array.Empty<VolumeSnapshot>();
            _supplement.Clear();
            _refreshFailed = false;
            IsAvailable = false;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // ignore
            }

            try
            {
                refreshTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Background task may still be blocked in a native call it cannot be interrupted out
                // of (e.g. an in-flight GetDiskFreeSpaceExW); dropping the reference is the best we can
                // do, matching this codebase's "Dispose 中の例外は無視する" convention elsewhere.
            }

            try
            {
                cts.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    /// <summary>Starts a background refresh if none is currently running and either <paramref
    /// name="force"/> is set or <see cref="RefreshInterval"/> has elapsed since the last one started.
    /// Never blocks the caller.</summary>
    private void TriggerRefreshIfDue(bool force)
    {
        lock (_cacheGate)
        {
            if (_disposed)
            {
                return;
            }

            CancellationTokenSource? cts = _cts;
            if (cts is null || cts.IsCancellationRequested)
            {
                return;
            }

            if (_refreshTask is { IsCompleted: false })
            {
                return;
            }

            if (!force && DateTime.UtcNow - _lastRefreshStartUtc < RefreshInterval)
            {
                return;
            }

            _lastRefreshStartUtc = DateTime.UtcNow;
            CancellationToken token = cts.Token;
            _refreshTask = Task.Run(() => RefreshAsync(token), token);
        }
    }

    private void PublishCache(IReadOnlyList<VolumeSnapshot> cache, bool refreshSucceeded)
    {
        lock (_cacheGate)
        {
            if (_disposed)
            {
                return;
            }

            _cache = cache;
            if (refreshSucceeded) { _refreshFailed = false; _refreshFailure = null; }
        }

        CachePublishedForTest?.Invoke();
    }

    private async Task RefreshAsync(CancellationToken token)
    {
        try
        {
            await RefreshCoreAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            RecordRefreshException(ex);
        }
    }

    /// <summary>Enumerates every logical drive and queries each one's capacity/label/network-path/
    /// physical-disk-number in parallel, publishing each drive's result into <see cref="_cache"/> as
    /// soon as it resolves (rather than waiting for the slowest one) so one unresponsive network drive
    /// does not delay every other drive's data from showing up.
    ///
    /// B-33: 5 秒ごとに止まらず走るので、更新あたりの確保を抑える。ドライブごとの読み取りは <see cref="ReadWork"/>
    /// （スレッドプールの作業項目）で走らせ、完了・tick・猶予・取り消しはすべて 1 本の <see cref="RefreshScratch.Inbox"/>
    /// へ <see cref="Wake"/> として届ける。以前のように、完了のたびに全タスクを <c>Task.WhenAny</c> へ登録し直さない。
    /// 作業用のコレクションは更新をまたいで <see cref="RefreshScratch"/> で使い回す（タイマーは更新ごとに作って終わりに破棄し、同じ更新の中の tick だけ張り直す）。</summary>
    private async Task RefreshCoreAsync(CancellationToken token)
    {
        string[] driveNames;
        try
        {
            driveNames = ReadDriveNamesForTest?.Invoke() ?? Environment.GetLogicalDrives();
        }
        catch (Exception ex)
        {
            RecordRefreshException(ex);
            return; // keep whatever was cached before
        }

        if (token.IsCancellationRequested) return;

        // 作業用の入れ物は同時に 1 つの更新だけが持つ（Dispose で放棄された古い更新と取り合わない）。
        RefreshScratch scratch = Interlocked.Exchange(ref _scratch, null) ?? new RefreshScratch();
        ITimer? tick = null;
        ITimer? grace = null;
        CancellationTokenRegistration cancelRegistration = default;
        try
        {
            Dictionary<string, VolumeSnapshot> working = scratch.Working;
            HashSet<string> activeLetters = scratch.ActiveLetters;
            List<UncRead> uncPending = scratch.UncPending;
            for (int i = 0; i < driveNames.Length; i++)
            {
                activeLetters.Add(scratch.LetterOf(driveNames[i]));
            }

            // 管理者セッションには、通常権限で割り当てたネットワークドライブが見えない（UAC の分割トークン）。
            // 昇格しているときだけ、HKCU\Network に記憶されている接続先のうち見えていない文字を UNC で補う。
            // レジストリの読み取り（ロックの外。ブロックしうる）に失敗した回は「観測できなかった」として前回の割り当て先を保つ。
            bool observedOk = _supplementEnabled && TryReadMappings(scratch.Observed);

            bool dirty;
            lock (_cacheGate)
            {
                if (_disposed || token.IsCancellationRequested) return;

                SupplementState state = _supplement;
                if (observedOk)
                {
                    // 読み取った辞書を「最後に観測できた記憶先」にし、古い方を次回の読み取り用に戻す。
                    (state.LastObserved, scratch.Observed) = (scratch.Observed, state.LastObserved ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                }

                Dictionary<string, string>? supplements = FilterSupplements(state.LastObserved, activeLetters, scratch.Supplements);
                SyncStateLocked(supplements, scratch.Keys);
                if (supplements is not null)
                {
                    foreach (string letter in supplements.Keys)
                    {
                        activeLetters.Add(letter);
                    }
                }

                // キャッシュは、照会元（補完か見えているドライブか）と接続先が前回と同じ場合だけ再利用する。
                IReadOnlyList<VolumeSnapshot> cached = _cache;
                for (int i = 0; i < cached.Count; i++)
                {
                    VolumeSnapshot existing = cached[i];
                    if (!activeLetters.Contains(existing.DriveLetter))
                    {
                        continue;
                    }

                    bool wasSupplemental = state.CachedFrom.TryGetValue(existing.DriveLetter, out string? cachedPath);
                    string? currentPath = null;
                    bool isSupplemental = supplements is not null && supplements.TryGetValue(existing.DriveLetter, out currentPath);
                    bool reusable = isSupplemental
                        ? wasSupplemental && SamePath(cachedPath, currentPath) && SamePath(existing.NetworkPath, currentPath)
                        : !wasSupplemental;
                    if (reusable)
                    {
                        working[existing.DriveLetter] = existing;
                    }
                }

                List<string> staleKeys = scratch.Keys;
                staleKeys.Clear();
                foreach (string letter in state.CachedFrom.Keys)
                {
                    if (!working.ContainsKey(letter)) staleKeys.Add(letter);
                }

                for (int i = 0; i < staleKeys.Count; i++) state.CachedFrom.Remove(staleKeys[i]);

                dirty = working.Count != cached.Count; // 行を外した差分も、途中公開の対象にする

                // 補った UNC は文字ごとに同時に 1 本まで。進行中のあいだにパスが変わっても新しくは起動せず、
                // 終わった時点で現在のパスと一致しなければ捨て、次の更新で新しいパスの照会を始める。
                if (supplements is not null)
                {
                    foreach ((string letter, string remotePath) in supplements)
                    {
                        if (!state.InFlight.TryGetValue(letter, out UncRead? read))
                        {
                            read = new UncRead(letter, remotePath, Task.Run(() => RunUncRead(letter, remotePath)));
                            state.InFlight[letter] = read;
                            if (UncReadCompletedForTest is { } completedHook)
                            {
                                read.Task.ContinueWith(_ => completedHook(letter), TaskScheduler.Default);
                            }
                        }

                        if (SamePath(read.Path, remotePath))
                        {
                            uncPending.Add(read);
                        }
                    }
                }
            }

            if (activeLetters.Count == 0)
            {
                PublishCache(Array.Empty<VolumeSnapshot>(), refreshSucceeded: true);
                return;
            }

            bool refreshSucceeded = true;
            var run = new RefreshRun(scratch.Inbox.Writer, token);
            cancelRegistration = token.UnsafeRegister(RefreshRun.CancelCallback, run);
            for (int i = 0; i < driveNames.Length; i++)
            {
                scratch.LocalPending++;
                scratch.WorkAt(i).Start(this, run, driveNames[i]);
            }

            DateTimeOffset? lastPublish = null;
            // 更新の途中ではログを書かず溜め、結果の公開（PublishCache）のあとにまとめて書く（B-26）。
            List<string>? pendingLogs = null;
            bool graceExpired = false;
            tick = _time.CreateTimer(RefreshRun.TickCallback, run, PublishIntervalForTest, Timeout.InfiniteTimeSpan);
            grace = _time.CreateTimer(RefreshRun.GraceCallback, run, UncGraceForTest, Timeout.InfiniteTimeSpan);
            for (int i = 0; i < uncPending.Count; i++)
            {
                UncRead pending = uncPending[i];
                pending.Target = run; // 登録より先に宛先を決める（完了が先に来ても今の更新へ届く）
                if (!pending.Watched)
                {
                    pending.Watched = true;
                    Interlocked.Increment(ref _uncWatchRegistrations);
                    pending.Task.GetAwaiter().UnsafeOnCompleted(pending.OnCompleted);
                }
                else if (pending.Task.IsCompleted)
                {
                    run.Post(WakeKind.Unc, pending); // 前の更新の途中で完了していた分。登録は 1 回きりなので自分で届ける
                }
            }

            ChannelReader<Wake> inbox = scratch.Inbox.Reader;

            // ローカル側がすべて終われば更新を終える。UNC は猶予（UncGrace）内に終わった分だけ今回に取り込み、
            // 終わらないものは次の更新へ持ち越す。待機中も一定間隔で、完了済みの結果を公開する。
            while (scratch.LocalPending > 0 || (uncPending.Count > 0 && !graceExpired))
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (!inbox.TryRead(out Wake wake))
                {
                    await inbox.WaitToReadAsync().ConfigureAwait(false);
                    continue;
                }

                if (!ReferenceEquals(wake.Run, run)) continue; // 前の更新から遅れて届いた通知
                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (wake.Kind == WakeKind.Tick)
                {
                    if (dirty)
                    {
                        PublishCache(OrderedSnapshots(working), refreshSucceeded: false);
                        FlushLogs(ref pendingLogs);
                        lastPublish = _time.GetUtcNow();
                        dirty = false;
                    }

                    tick.Change(PublishIntervalForTest, Timeout.InfiniteTimeSpan);
                    continue;
                }

                if (wake.Kind == WakeKind.Grace)
                {
                    graceExpired = true;
                    continue;
                }

                UncRead? unc = null;
                VolumeReadResult result = default;
                if (wake.Kind == WakeKind.Local)
                {
                    var work = (ReadWork)wake.Payload!;
                    scratch.LocalPending--;
                    if (work.Error is { } readError)
                    {
                        refreshSucceeded = false;
                        RecordRefreshException(readError);
                        continue; // ReadVolumeSafe never throws, but guard defensively; skip this drive for this round.
                    }

                    result = work.Result;
                }
                else if (wake.Kind == WakeKind.Unc)
                {
                    unc = (UncRead)wake.Payload!;
                    if (!uncPending.Remove(unc)) continue; // 取り込み済み（同じ照会の通知が重なった）

                    try
                    {
                        result = await unc.Task.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // 例外で終わった補完の照会も、完了として消費する（次の更新で再試行できる）。取得不能の行として扱う。
                        result = new VolumeReadResult(UnavailableSnapshot(unc.Letter, unc.Path), true, 0, ex.GetType());
                    }
                }
                else
                {
                    continue; // Cancel: 先頭の取り消し確認で抜ける
                }

                string? mergedLetter = null;
                lock (_cacheGate)
                {
                    // Dispose 後に完了した結果は、取り込まず、ログも出さない。
                    if (_disposed || token.IsCancellationRequested)
                    {
                        return;
                    }

                    SupplementState state = _supplement;
                    if (unc is not null) unc.Consumed = true;
                    if (unc is null && result.Failed)
                    {
                        refreshSucceeded = false;
                        RecordRefreshFailure(result);
                        continue; // 失敗を not-ready の観測と取り違えて、正常な容量キャッシュを上書きしない。
                    }

                    VolumeSnapshot snapshot = result.Snapshot;
                    if (unc is not null)
                    {
                        // 補ったドライブの取得失敗は、プロバイダ全体の失敗にせず、その行の取得不能と診断ログだけで表す。
                        if (result.Failed) snapshot = UnavailableSnapshot(unc.Letter, unc.Path);
                        state.CachedFrom[snapshot.DriveLetter] = unc.Path;
                        string? logMessage = BuildUnavailableLogLocked(state, snapshot, result);
                        if (logMessage is not null) (pendingLogs ??= new List<string>(1)).Add(logMessage);
                    }
                    else
                    {
                        state.CachedFrom.Remove(snapshot.DriveLetter);
                    }

                    working[snapshot.DriveLetter] = snapshot;
                    mergedLetter = snapshot.DriveLetter;
                }

                dirty = true;
                if (lastPublish is null || _time.GetUtcNow() - lastPublish.Value >= PublishIntervalForTest)
                {
                    PublishCache(OrderedSnapshots(working), refreshSucceeded: false);
                    FlushLogs(ref pendingLogs);
                    lastPublish = _time.GetUtcNow();
                    dirty = false;
                }

                ResultMergedForTest?.Invoke(mergedLetter);
            }

            if (token.IsCancellationRequested) return;
            PublishCache(OrderedSnapshots(working), refreshSucceeded);
            FlushLogs(ref pendingLogs);
        }
        finally
        {
            // まだ進行中の照会は次の更新へ持ち越す。この更新への通知は外す（完了しても終わった更新へは届けない）。
            for (int i = 0; i < scratch.UncPending.Count; i++) scratch.UncPending[i].Target = null;
            tick?.Dispose();
            grace?.Dispose();
            cancelRegistration.Dispose();
            // 読み取りがまだ走っている（取り消しで抜けた）入れ物は、書き込まれうるので使い回さず捨てる。
            if (scratch.LocalPending == 0)
            {
                scratch.Reset();
                Volatile.Write(ref _scratch, scratch);
            }
        }
    }

    /// <summary>溜めたログを書き出す。結果の公開のあとに呼ぶ。ログはロックの外で出し（ログ I/O で Sample / Dispose を止めない）、
    /// 終了（Dispose）後は出さない。</summary>
    private void FlushLogs(ref List<string>? pending)
    {
        if (pending is null) return;
        List<string> logs = pending;
        pending = null;
        for (int i = 0; i < logs.Count; i++)
        {
            // 1 件ごとに終了状態を確かめる（ログ出力中に Dispose が済んでも、残りは出さない）。
            lock (_cacheGate)
            {
                if (_disposed) return;
            }

            WriteLog(logs[i]);
        }
    }

    private static readonly Comparison<VolumeSnapshot> CompareByDriveLetter =
        static (a, b) => string.CompareOrdinal(a.DriveLetter, b.DriveLetter);

    private static VolumeSnapshot[] OrderedSnapshots(Dictionary<string, VolumeSnapshot> working)
    {
        if (working.Count == 0) return Array.Empty<VolumeSnapshot>();
        var result = new VolumeSnapshot[working.Count];
        working.Values.CopyTo(result, 0);
        Array.Sort(result, CompareByDriveLetter);
        return result;
    }

    /// <summary>記憶先から、見えているドライブ文字を除いた (文字 → UNC パス) を求める。無ければ null。</summary>
    private static Dictionary<string, string>? FilterSupplements(Dictionary<string, string>? observed, HashSet<string> visibleLetters, Dictionary<string, string> result)
    {
        result.Clear();
        if (observed is null) return null;
        foreach ((string letter, string path) in observed)
        {
            if (visibleLetters.Contains(letter)) continue;
            result[letter] = path;
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>今回の補完先に合わせて、ログの状態と、不要になった照会を捨てる（_cacheGate の下で呼ぶ）。
    /// 進行中の照会は外さない（文字ごとに 1 本まで。終わってから捨てるか取り込む）。</summary>
    private void SyncStateLocked(Dictionary<string, string>? supplements, List<string> removeKeys)
    {
        SupplementState state = _supplement;
        removeKeys.Clear();
        foreach ((string letter, string loggedPath) in state.UnavailableLogged)
        {
            if (supplements is null || !supplements.TryGetValue(letter, out string? p) || !SamePath(p, loggedPath))
            {
                removeKeys.Add(letter);
            }
        }

        for (int i = 0; i < removeKeys.Count; i++) state.UnavailableLogged.Remove(removeKeys[i]);

        removeKeys.Clear();
        foreach ((string letter, UncRead read) in state.InFlight)
        {
            bool current = supplements is not null && supplements.TryGetValue(letter, out string? p) && SamePath(p, read.Path);
            if (read.Consumed || (read.Task.IsCompleted && !current))
            {
                removeKeys.Add(letter);
            }
        }

        for (int i = 0; i < removeKeys.Count; i++) state.InFlight.Remove(removeKeys[i]);
    }

    /// <summary>補った UNC の照会タスクの本体。開始時に終了済みかを確かめ、終了済みなら Win32 を呼ばずに抜ける。</summary>
    private VolumeReadResult RunUncRead(string letter, string remotePath)
    {
        UncTaskStartingForTest?.Invoke();
        lock (_cacheGate)
        {
            if (_disposed)
            {
                return new VolumeReadResult(UnavailableSnapshot(letter, remotePath), true);
            }
        }

        return ReadUncVolumeForTest is { } readUnc ? readUnc(letter, remotePath) : ReadUncVolumeSafe(letter, remotePath);
    }

    private static VolumeSnapshot UnavailableSnapshot(string letter, string path) => new()
    {
        DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = path, IsReady = false, IsAuthFailed = true,
    };

    /// <summary>HKCU\Network に記憶されている接続先（検証済み）を <paramref name="mappings"/> へ読む。読み取りに失敗したら false（割り当ての消失とは区別する。そのとき <paramref name="mappings"/> は変えない）。</summary>
    private bool TryReadMappings(Dictionary<string, string> mappings)
    {
        (string Letter, string? RemotePath)[] raw;
        try
        {
            // ドライブ列挙を差し替えたテストでは、実レジストリを読まない（明示的に差し替えた場合のみ読む）。
            raw = ReadPersistentMappingsForTest?.Invoke()
                ?? (ReadDriveNamesForTest is null ? ReadPersistentMappings() : Array.Empty<(string, string?)>());
        }
        catch
        {
            return false;
        }

        mappings.Clear();
        foreach ((string rawLetter, string? remotePath) in raw)
        {
            if (TryNormalizeMapping(rawLetter, remotePath, out string letter, out string path))
            {
                mappings.TryAdd(letter, path);
            }
        }

        return true;
    }

    /// <summary>ドライブ文字（A〜Z の 1 文字だけ）と、<c>\\server\share</c>（後ろにフォルダーが続いてもよい）形式の
    /// 接続先を検証し、"Z:" 形式へ正規化する。<c>\\?\</c>・<c>\\.\</c>・NUL を含む値、サーバー名や共有名が
    /// 空または不正な文字を含むものは不正（例外は出さない）。</summary>
    internal static bool TryNormalizeMapping(string? rawLetter, string? remotePath, out string letter, out string path)
    {
        letter = "";
        path = "";
        if (rawLetter is null || rawLetter.Length != 1 || !char.IsAsciiLetter(rawLetter[0]))
        {
            return false;
        }

        if (!TryGetShareRoot(remotePath, out _))
        {
            return false;
        }

        letter = char.ToUpperInvariant(rawLetter[0]) + ":";
        path = remotePath!.TrimEnd('\\');   // 末尾の \ は取り除き、照会に使う形へ揃える
        return true;
    }

    /// <summary><c>\\server\share\folder</c> から共有のルート <c>\\server\share\</c> を求める。形式が不正なら false。
    /// サーバー名と共有名には、空・空白のみ、<c>/ : * ? " &lt; &gt; |</c>、制御文字を許さない。</summary>
    internal static bool TryGetShareRoot(string? remotePath, out string shareRoot)
    {
        shareRoot = "";
        if (string.IsNullOrEmpty(remotePath) || remotePath.Contains('\0')
            || !remotePath.StartsWith(@"\\", StringComparison.Ordinal)
            || remotePath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || remotePath.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return false;
        }

        int serverEnd = remotePath.IndexOf('\\', 2);
        if (serverEnd < 0)
        {
            return false;
        }

        string server = remotePath.Substring(2, serverEnd - 2);
        int shareEnd = remotePath.IndexOf('\\', serverEnd + 1);
        string share = shareEnd < 0 ? remotePath.Substring(serverEnd + 1) : remotePath.Substring(serverEnd + 1, shareEnd - serverEnd - 1);
        if (!IsValidNameComponent(server) || !IsValidNameComponent(share))
        {
            return false;
        }

        shareRoot = remotePath.Substring(0, serverEnd + 1 + share.Length) + "\\";
        return true;
    }

    private static bool IsValidNameComponent(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (char c in name)
        {
            if (char.IsControl(c) || c is '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        return true;
    }

    private static (string Letter, string? RemotePath)[] ReadPersistentMappings()
    {
        using RegistryKey? root = Registry.CurrentUser.OpenSubKey("Network");
        if (root is null) return Array.Empty<(string, string?)>();

        string[] names = root.GetSubKeyNames();
        var list = new List<(string, string?)>(names.Length);
        foreach (string name in names)
        {
            using RegistryKey? sub = root.OpenSubKey(name);
            list.Add((name, sub?.GetValue("RemotePath") as string));
        }

        return list.ToArray();
    }

    /// <summary>補ったドライブで、切断とは扱わない認証・アクセス系のエラーか。値は winerror.h:
    /// 5 ACCESS_DENIED（原因は特定できない。資格情報のほか、共有の ACL や署名検証の失敗でも出うる） /
    /// 86 INVALID_PASSWORD / 1219 SESSION_CREDENTIAL_CONFLICT / 1244 NOT_AUTHENTICATED /
    /// 1326 LOGON_FAILURE / 1327 ACCOUNT_RESTRICTION / 1330 PASSWORD_EXPIRED / 1331 ACCOUNT_DISABLED /
    /// 1385 LOGON_TYPE_NOT_GRANTED / 1909 ACCOUNT_LOCKED_OUT。</summary>
    internal static bool IsAuthenticationError(int error) =>
        error is 5 or 86 or 1219 or 1244 or 1326 or 1327 or 1330 or 1331 or 1385 or 1909;

    /// <summary>取得不能（認証系・取得失敗）の開始時（接続先ごと）だけ、出すログを組み立てる。_cacheGate の下で呼び、
    /// 書き出しは呼び出し側がロックを手放してから <see cref="WriteLog"/> で行う。出さないときは null。</summary>
    private string? BuildUnavailableLogLocked(SupplementState state, VolumeSnapshot snapshot, VolumeReadResult result)
    {
        if (!snapshot.IsAuthFailed)
        {
            state.UnavailableLogged.Remove(snapshot.DriveLetter);
            return null;
        }

        string path = snapshot.NetworkPath ?? "";
        if (state.UnavailableLogged.TryGetValue(snapshot.DriveLetter, out string? logged) && SamePath(logged, path))
        {
            return null;
        }

        state.UnavailableLogged[snapshot.DriveLetter] = path;
        int errorCode = result.ErrorCode;
        string reason = result.Failed
            ? $"取得失敗 (Win32={errorCode}, exception={result.ExceptionType?.Name ?? "none"})"
            : errorCode == 5
                ? "アクセス拒否 (Win32=5、原因は特定できない)"
                : $"認証系のエラー (Win32={errorCode})";
        return $"volume: {snapshot.DriveLetter} ({path}) の容量を取得できません: {reason}。切断の警告は出しません";
    }

    private void WriteLog(string? message)
    {
        if (message is null) return;
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // ログ失敗でサンプリングを止めない
        }
    }

    /// <summary>補ったドライブの容量を、割り当てたパスへ直接問い合わせて読む（ファイルシステム名は共有のルートで読む）。
    /// Win32 の結果（エラーコード）の層だけを <see cref="QueryUncCapacityForTest"/> で差し替えられ、分類は本番と同じ処理を通る。
    /// 例外は出さない。</summary>
    private VolumeReadResult ReadUncVolumeSafe(string letter, string remotePath)
    {
        try
        {
            string path = remotePath.TrimEnd('\\') + "\\";
            UncCapacity capacity = QueryUncCapacityForTest?.Invoke(path) ?? QueryUncCapacity(path);
            if (capacity.Ok)
            {
                ulong total = capacity.Total, free = capacity.Free;
                ulong used = total >= free ? total - free : 0;
                string? fileSystem = QueryUncCapacityForTest is null ? TryReadFileSystemName(remotePath) : null;
                return new VolumeReadResult(new VolumeSnapshot
                {
                    DriveLetter = letter,
                    FileSystem = fileSystem,
                    Kind = VolumeKind.Network,
                    NetworkPath = remotePath,
                    TotalBytes = total,
                    FreeBytes = free,
                    UsedBytes = used,
                    UsedPercent = total > 0 ? Percent.Clamp(Percent.Max * used / total) : 0.0,
                    IsReady = true,
                }, false);
            }

            int error = capacity.Error;
            var notReady = new VolumeSnapshot { DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = remotePath, IsReady = false };
            if (IsAuthenticationError(error))
            {
                return new VolumeReadResult(notReady with { IsAuthFailed = true }, false, error);
            }

            // 切断として公開するのは既知の不通・接続障害だけ。不明なエラーは取得失敗とする。
            // 見えているドライブでは既存のキャッシュを保持するが、補ったドライブでは呼び出し側が取得不能の行に置き換える。
            return new VolumeReadResult(notReady, !IsExpectedNotReady(VolumeKind.Network, error), error);
        }
        catch (Exception ex)
        {
            return new VolumeReadResult(new VolumeSnapshot { DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = remotePath }, true, 0, ex.GetType());
        }
    }

    internal readonly record struct UncCapacity(bool Ok, ulong Total, ulong Free, int Error);

    private static UncCapacity QueryUncCapacity(string path) =>
        GetDiskFreeSpaceExW(path, out _, out ulong total, out ulong free)
            ? new UncCapacity(true, total, free, 0)
            : new UncCapacity(false, 0, 0, Marshal.GetLastPInvokeError());

    private static string? TryReadFileSystemName(string remotePath)
    {
        try
        {
            if (!TryGetShareRoot(remotePath, out string shareRoot)) return null;
            return TryReadVolumeInformation(shareRoot, readLabel: false, out _, out string? fileSystem) ? fileSystem : null;
        }
        catch
        {
            return null; // ファイルシステム名は任意
        }
    }

    /// <summary>Reads everything for one drive letter. Every failure path returns a non-null snapshot
    /// with <see cref="VolumeSnapshot.IsReady"/> == false and zeroed capacity rather than throwing or
    /// omitting the drive, per this codebase's "provider never throws, missing data is null/0" rule.</summary>
    private static VolumeReadResult ReadVolumeSafe(string driveNamePath)
    {
        string letter = driveNamePath.TrimEnd('\\');
        bool failed = false;
        int errorCode = 0;
        Type? exceptionType = null;
        VolumeKind kind = VolumeKind.Unknown;

        try
        {
            kind = MapDriveType(GetDriveTypeW(driveNamePath));

            string? label = null;
            string? fileSystem = null;
            try
            {
                TryReadVolumeInformation(driveNamePath, readLabel: true, out label, out fileSystem);
            }
            catch (Exception ex)
            {
                exceptionType ??= ex.GetType();
                failed = true; // unexpected exception, not an absent optional label
            }

            ulong total = 0, free = 0, used = 0;
            double usedPercent = 0.0;
            bool isReady = false;
            try
            {
                if (GetDiskFreeSpaceExW(driveNamePath, out _, out ulong totalBytes, out ulong totalFreeBytes))
                {
                    total = totalBytes;
                    free = totalFreeBytes;
                    used = total >= free ? total - free : 0;
                    usedPercent = total > 0 ? Percent.Clamp(Percent.Max * used / total) : 0.0;
                    isReady = true;
                }
                else
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (!IsExpectedNotReady(kind, error))
                    {
                        failed = true;
                        errorCode = error;
                    }
                }
            }
            catch (Exception ex)
            {
                exceptionType ??= ex.GetType();
                failed = true;
            }

            string? networkPath = null;
            int? physicalDriveNumber = null;
            if (kind == VolumeKind.Network)
            {
                networkPath = TryGetNetworkPath(letter);
            }
            else if (kind is VolumeKind.Fixed or VolumeKind.Removable)
            {
                // リムーバブル（USB メモリーなど）も、ディスクの見出しの下にまとめるため物理ディスクへ結び付ける。
                // メディアがなく開けないときは null のまま。
                physicalDriveNumber = StorageApi.TryGetPhysicalDriveNumber(letter);
            }

            return new VolumeReadResult(new VolumeSnapshot
            {
                DriveLetter = letter,
                Label = label,
                FileSystem = fileSystem,
                Kind = kind,
                NetworkPath = networkPath,
                TotalBytes = total,
                FreeBytes = free,
                UsedBytes = used,
                UsedPercent = usedPercent,
                PhysicalDriveNumber = physicalDriveNumber,
                IsReady = isReady,
            }, failed, errorCode, exceptionType);
        }
        catch (Exception ex)
        {
            return new VolumeReadResult(new VolumeSnapshot
            {
                DriveLetter = letter,
                Kind = kind,
                IsReady = false,
            }, true, errorCode, ex.GetType());
        }
    }

    internal static bool IsExpectedNotReady(VolumeKind kind, int error) => kind switch
    {
        VolumeKind.Network => error is 2 or 3 or 5 or 15 or 21 or 53 or 55 or 64 or 67 or 121 or 1167 or
            1201 or 1326 or 1222 or 1225 or 1226 or 1229 or 1231 or 1232 or 1233 or 1234 or 1236 or 1256 or 1460 or 2250,
        VolumeKind.Removable or VolumeKind.CdRom => error is 5 or 21 or 53 or 67 or 1112 or 1231 or 1326,
        _ => false,
    };

    /// <summary>Resolves a network drive's UNC target via WNetGetConnectionW, retrying once with a
    /// larger buffer on ERROR_MORE_DATA. Returns null (never throws) if the drive is not actually a
    /// mapped network connection or the call fails for any other reason.</summary>
    private static string? TryGetNetworkPath(string letter)
    {
        const uint NoError = 0;
        const uint ErrorMoreData = 234;

        uint length = 512;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal((int)length * sizeof(char));
            try
            {
                uint result = WNetGetConnectionW(letter, buffer, ref length);
                if (result == NoError)
                {
                    string? path = Marshal.PtrToStringUni(buffer);
                    return string.IsNullOrWhiteSpace(path) ? null : path;
                }

                if (result != ErrorMoreData)
                {
                    return null;
                }

                // length now holds the required size in chars; loop once more with a bigger buffer.
            }
            catch
            {
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }

    private static VolumeKind MapDriveType(uint driveType) => driveType switch
    {
        2 => VolumeKind.Removable,
        3 => VolumeKind.Fixed,
        4 => VolumeKind.Network,
        5 => VolumeKind.CdRom,
        6 => VolumeKind.Ram,
        _ => VolumeKind.Unknown,
    };


    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string lpRootPathName);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceExW(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailableToCaller,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    [LibraryImport("mpr.dll", EntryPoint = "WNetGetConnectionW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint WNetGetConnectionW(string lpLocalName, IntPtr lpRemoteName, ref uint lpnLength);

    /// <summary>ボリュームのラベルとファイルシステム名を読む。バッファはスタックに取り（B-33: StringBuilder を 2 本作らない）、
    /// 文字列は中身があるときだけ作る。API が失敗したら false で、両方 null。</summary>
    private static unsafe bool TryReadVolumeInformation(string rootPath, bool readLabel, out string? label, out string? fileSystem)
    {
        const int MaxVolumeNameChars = 261; // MAX_PATH + 1
        Span<char> labelBuffer = stackalloc char[MaxVolumeNameChars];
        Span<char> fsBuffer = stackalloc char[MaxVolumeNameChars];
        label = null;
        fileSystem = null;
        fixed (char* labelPtr = labelBuffer)
        fixed (char* fsPtr = fsBuffer)
        {
            if (!GetVolumeInformationW(rootPath, readLabel ? labelPtr : null, readLabel ? (uint)MaxVolumeNameChars : 0,
                    null, null, null, fsPtr, MaxVolumeNameChars))
            {
                return false;
            }
        }

        if (readLabel) label = TextUntilNul(labelBuffer);
        fileSystem = TextUntilNul(fsBuffer);
        return true;
    }

    private static string? TextUntilNul(ReadOnlySpan<char> buffer)
    {
        int length = buffer.IndexOf('\0');
        if (length < 0) length = buffer.Length;
        return length > 0 ? new string(buffer[..length]) : null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetVolumeInformationW(
        string lpRootPathName,
        char* lpVolumeNameBuffer,
        uint nVolumeNameSize,
        uint* lpVolumeSerialNumber,
        uint* lpMaximumComponentLength,
        uint* lpFileSystemFlags,
        char* lpFileSystemNameBuffer,
        uint nFileSystemNameSize);
}
