using System.Runtime.InteropServices;
using System.Text;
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
    private readonly Action<string>? _log;
    private readonly bool _supplementEnabled;
    private readonly TimeProvider _time;
    // 補ったドライブの状態。_cacheGate の下でだけ読み書きする（Dispose も同じロックで破棄し、_disposed を立てる）。
    private readonly SupplementState _supplement = new();

    /// <summary>(ドライブ文字, UNC パス) をキーに、完了するまで追跡する UNC の照会。</summary>
    private sealed class UncRead(string letter, string path, Task<VolumeReadResult> task)
    {
        public string Key { get; } = MakeKey(letter, path);
        public string Letter { get; } = letter;
        public string Path { get; } = path;
        public Task<VolumeReadResult> Task { get; } = task;
        public bool Consumed { get; set; }

        public static string MakeKey(string letter, string path) => letter + "|" + path;
    }

    /// <summary>補ったドライブの状態を 1 か所にまとめる。_cacheGate の下でだけ触る。</summary>
    private sealed class SupplementState
    {
        /// <summary>最後に観測できた記憶先（文字 → パス、検証済み、可視ドライブの除外前）。読み取りに失敗した回は更新しない。</summary>
        public Dictionary<string, string>? LastObserved;
        /// <summary>進行中（または未取り込み）の照会。割り当て先が変わっても、完了するまで外さない。</summary>
        public readonly Dictionary<string, UncRead> InFlight = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>認証系の失敗をログした文字 → その時点のパス。</summary>
        public readonly Dictionary<string, string> AuthLogged = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>キャッシュが補完由来の文字 → そのパス（照会元の区別に使う）。</summary>
        public readonly Dictionary<string, string> CachedFrom = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>取得失敗のまま、次の結果かドライブの消失を待っている文字。</summary>
        public readonly Dictionary<string, VolumeReadResult> Failures = new(StringComparer.OrdinalIgnoreCase);

        public void Clear()
        {
            LastObserved = null;
            InFlight.Clear();
            AuthLogged.Clear();
            CachedFrom.Clear();
            Failures.Clear();
        }
    }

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
    /// does not delay every other drive's data from showing up.</summary>
    private async Task RefreshCoreAsync(CancellationToken token)
    {
        string[] driveNames;
        try
        {
            driveNames = ReadDriveNamesForTest?.Invoke() ?? DriveInfo.GetDrives().Select(d => d.Name).ToArray();
        }
        catch (Exception ex)
        {
            RecordRefreshException(ex);
            return; // keep whatever was cached before
        }

        if (token.IsCancellationRequested) return;

        var activeLetters = new HashSet<string>(driveNames.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < driveNames.Length; i++)
        {
            activeLetters.Add(driveNames[i].TrimEnd('\\'));
        }

        // 管理者セッションには、通常権限で割り当てたネットワークドライブが見えない（UAC の分割トークン）。
        // 昇格しているときだけ、HKCU\Network に記憶されている接続先のうち見えていない文字を UNC で補う。
        // レジストリの読み取り（ロックの外。ブロックしうる）に失敗した回は「観測できなかった」として前回の割り当て先を保つ。
        Dictionary<string, string>? observed = null;
        bool observedOk = _supplementEnabled && TryReadMappings(out observed);

        var working = new Dictionary<string, VolumeSnapshot>(StringComparer.OrdinalIgnoreCase);
        var uncPending = new List<UncRead>();
        bool dirty;
        lock (_cacheGate)
        {
            if (_disposed || token.IsCancellationRequested) return;

            SupplementState state = _supplement;
            if (observedOk) state.LastObserved = observed;
            Dictionary<string, string>? supplements = FilterSupplements(state.LastObserved, activeLetters);
            SyncStateLocked(supplements);
            if (supplements is not null)
            {
                foreach (string letter in supplements.Keys)
                {
                    activeLetters.Add(letter);
                }
            }

            // キャッシュは、照会元（補完か見えているドライブか）と接続先が前回と同じ場合だけ再利用する。
            IReadOnlyList<VolumeSnapshot> cached = _cache;
            foreach (VolumeSnapshot existing in cached)
            {
                if (!activeLetters.Contains(existing.DriveLetter))
                {
                    continue;
                }

                bool wasSupplemental = state.CachedFrom.TryGetValue(existing.DriveLetter, out string? cachedPath);
                string? currentPath = null;
                bool isSupplemental = supplements is not null && supplements.TryGetValue(existing.DriveLetter, out currentPath);
                bool reusable = isSupplemental
                    ? wasSupplemental && string.Equals(cachedPath, currentPath, StringComparison.Ordinal)
                        && string.Equals(existing.NetworkPath, currentPath, StringComparison.Ordinal)
                    : !wasSupplemental;
                if (reusable)
                {
                    working[existing.DriveLetter] = existing;
                }
            }

            foreach (string letter in state.CachedFrom.Keys.ToArray())
            {
                if (!working.ContainsKey(letter)) state.CachedFrom.Remove(letter);
            }

            dirty = working.Count != cached.Count; // 行を外した差分も、途中公開の対象にする

            // 補った UNC は (文字, パス) ごとに進行中の照会を 1 つだけ持ち、次の更新へ持ち越す。
            if (supplements is not null)
            {
                foreach ((string letter, string remotePath) in supplements)
                {
                    string key = UncRead.MakeKey(letter, remotePath);
                    if (!state.InFlight.TryGetValue(key, out UncRead? read) || read.Consumed)
                    {
                        read = new UncRead(letter, remotePath, Task.Run(() => ReadUncVolumeForTest is { } readUnc
                            ? readUnc(letter, remotePath)
                            : ReadUncVolumeSafe(letter, remotePath)));
                        state.InFlight[key] = read;
                    }

                    uncPending.Add(read);
                }
            }
        }

        if (activeLetters.Count == 0)
        {
            PublishCache(Array.Empty<VolumeSnapshot>(), refreshSucceeded: true);
            return;
        }

        bool refreshSucceeded = true;
        var local = new List<Task<VolumeReadResult>>(driveNames.Length);
        foreach (string driveName in driveNames)
        {
            local.Add(Task.Run(() => ReadVolumeForTest is { } read ? read(driveName) : ReadVolumeSafe(driveName), token));
        }

        DateTimeOffset? lastPublish = null;
        bool graceExpired = false;
        Task tick = Task.Delay(PublishIntervalForTest, _time, token);
        Task grace = Task.Delay(UncGraceForTest, _time, token);

        // ローカル側がすべて終われば更新を終える。UNC は猶予（UncGrace）内に終わった分だけ今回に取り込み、
        // 終わらないものは次の更新へ持ち越す。待機中も一定間隔で、完了済みの結果を公開する。
        while (local.Count > 0 || (uncPending.Count > 0 && !graceExpired))
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var waits = new List<Task>(local.Count + uncPending.Count + 2);
            for (int i = 0; i < local.Count; i++) waits.Add(local[i]);
            for (int i = 0; i < uncPending.Count; i++) waits.Add(uncPending[i].Task);
            waits.Add(tick);
            if (!graceExpired) waits.Add(grace);

            Task done = await Task.WhenAny(waits).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (ReferenceEquals(done, tick))
            {
                if (dirty)
                {
                    PublishCache(OrderedSnapshots(working), refreshSucceeded: false);
                    lastPublish = _time.GetUtcNow();
                    dirty = false;
                }

                tick = Task.Delay(PublishIntervalForTest, _time, token);
                continue;
            }

            if (ReferenceEquals(done, grace))
            {
                graceExpired = true;
                continue;
            }

            UncRead? unc = null;
            Task<VolumeReadResult> completed;
            int localIndex = local.IndexOf((Task<VolumeReadResult>)done);
            if (localIndex >= 0)
            {
                completed = local[localIndex];
                local.RemoveAt(localIndex);
            }
            else
            {
                int uncIndex = uncPending.FindIndex(u => ReferenceEquals(u.Task, done));
                if (uncIndex < 0) continue;
                unc = uncPending[uncIndex];
                completed = unc.Task;
                uncPending.RemoveAt(uncIndex);
            }

            VolumeReadResult result;
            try
            {
                result = await completed.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                refreshSucceeded = false;
                RecordRefreshException(ex);
                continue; // ReadVolumeSafe never throws, but guard defensively; skip this drive for this round.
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
                if (result.Failed)
                {
                    refreshSucceeded = false;
                    RecordRefreshFailure(result);
                    // 補ったドライブの失敗は、そのドライブの次の結果かドライブの消失まで保つ（持ち越しで回復扱いにしない）。
                    if (unc is not null) state.Failures[unc.Letter] = result;
                    continue; // 失敗を not-ready の観測と取り違えて、正常な容量キャッシュを上書きしない。
                }

                VolumeSnapshot snapshot = result.Snapshot;
                working[snapshot.DriveLetter] = snapshot;
                if (unc is not null)
                {
                    state.CachedFrom[snapshot.DriveLetter] = unc.Path;
                    state.Failures.Remove(unc.Letter);
                    LogAuthFailureOnce(state, snapshot, result.ErrorCode);
                }
                else
                {
                    state.CachedFrom.Remove(snapshot.DriveLetter);
                }

                mergedLetter = snapshot.DriveLetter;
            }

            dirty = true;
            if (lastPublish is null || _time.GetUtcNow() - lastPublish.Value >= PublishIntervalForTest)
            {
                PublishCache(OrderedSnapshots(working), refreshSucceeded: false);
                lastPublish = _time.GetUtcNow();
                dirty = false;
            }

            ResultMergedForTest?.Invoke(mergedLetter);
        }

        lock (_cacheGate)
        {
            if (_disposed || token.IsCancellationRequested) return;
            if (_supplement.Failures.Count > 0) refreshSucceeded = false;
        }

        PublishCache(OrderedSnapshots(working), refreshSucceeded);
    }

    private static VolumeSnapshot[] OrderedSnapshots(Dictionary<string, VolumeSnapshot> working) =>
        working.Values.OrderBy(v => v.DriveLetter, StringComparer.Ordinal).ToArray();

    /// <summary>記憶先から、見えているドライブ文字を除いた (文字 → UNC パス) を求める。無ければ null。</summary>
    private static Dictionary<string, string>? FilterSupplements(Dictionary<string, string>? observed, HashSet<string> visibleLetters)
    {
        if (observed is null) return null;
        Dictionary<string, string>? result = null;
        foreach ((string letter, string path) in observed)
        {
            if (visibleLetters.Contains(letter)) continue;
            result ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            result[letter] = path;
        }

        return result;
    }

    /// <summary>今回の補完先に合わせて、ログ・失敗の状態と、完了済みで不要な照会を捨てる（_cacheGate の下で呼ぶ）。
    /// 進行中の照会は、割り当て先が変わっても一時的に消えても外さない（完了まで追い、重複して起動しない）。</summary>
    private void SyncStateLocked(Dictionary<string, string>? supplements)
    {
        SupplementState state = _supplement;
        foreach (string letter in state.AuthLogged.Keys.ToArray())
        {
            if (supplements is null || !supplements.TryGetValue(letter, out string? p)
                || !string.Equals(p, state.AuthLogged[letter], StringComparison.Ordinal))
            {
                state.AuthLogged.Remove(letter);
            }
        }

        foreach (string letter in state.Failures.Keys.ToArray())
        {
            if (supplements is null || !supplements.ContainsKey(letter))
            {
                state.Failures.Remove(letter);
            }
        }

        foreach ((string key, UncRead read) in state.InFlight.ToArray())
        {
            bool current = supplements is not null && supplements.TryGetValue(read.Letter, out string? p)
                && string.Equals(p, read.Path, StringComparison.Ordinal);
            if (read.Consumed || (read.Task.IsCompleted && !current))
            {
                state.InFlight.Remove(key);
            }
        }
    }

    /// <summary>HKCU\Network に記憶されている接続先（検証済み）を読む。読み取りに失敗したら false（割り当ての消失とは区別する）。</summary>
    private bool TryReadMappings(out Dictionary<string, string>? mappings)
    {
        mappings = null;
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

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string rawLetter, string? remotePath) in raw)
        {
            if (TryNormalizeMapping(rawLetter, remotePath, out string letter, out string path))
            {
                result.TryAdd(letter, path);
            }
        }

        mappings = result;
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
        path = remotePath!;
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

    /// <summary>認証系の失敗を、失敗の開始時（接続先ごと）だけ 1 回ログする。_cacheGate の下で、Dispose 前にだけ呼ぶ。</summary>
    private void LogAuthFailureOnce(SupplementState state, VolumeSnapshot snapshot, int errorCode)
    {
        if (!snapshot.IsAuthFailed)
        {
            state.AuthLogged.Remove(snapshot.DriveLetter);
            return;
        }

        string path = snapshot.NetworkPath ?? "";
        if (state.AuthLogged.TryGetValue(snapshot.DriveLetter, out string? logged)
            && string.Equals(logged, path, StringComparison.Ordinal))
        {
            return;
        }

        state.AuthLogged[snapshot.DriveLetter] = path;
        string reason = errorCode == 5
            ? "アクセス拒否 (Win32=5、原因は特定できない)"
            : $"認証系のエラー (Win32={errorCode})";
        try
        {
            _log?.Invoke($"volume: {snapshot.DriveLetter} ({path}) の容量を取得できません: {reason}。切断の警告は出しません");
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
                    UsedPercent = total > 0 ? ClampPercent(100.0 * used / total) : 0.0,
                    IsReady = true,
                }, false);
            }

            int error = capacity.Error;
            var notReady = new VolumeSnapshot { DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = remotePath, IsReady = false };
            if (IsAuthenticationError(error))
            {
                return new VolumeReadResult(notReady with { IsAuthFailed = true }, false, error);
            }

            // 切断として公開するのは既知の不通・接続障害だけ。不明なエラーは取得失敗とし、既存のキャッシュを保持する。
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
            var fsBuffer = new StringBuilder(261);
            return GetVolumeInformationW(shareRoot, new StringBuilder(261), 261, out _, out _, out _, fsBuffer, (uint)fsBuffer.Capacity)
                && fsBuffer.Length > 0 ? fsBuffer.ToString() : null;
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
                var labelBuffer = new StringBuilder(261);
                var fsBuffer = new StringBuilder(261);
                bool ok = GetVolumeInformationW(
                    driveNamePath,
                    labelBuffer,
                    (uint)labelBuffer.Capacity,
                    out _,
                    out _,
                    out _,
                    fsBuffer,
                    (uint)fsBuffer.Capacity);

                if (ok)
                {
                    label = labelBuffer.Length > 0 ? labelBuffer.ToString() : null;
                    fileSystem = fsBuffer.Length > 0 ? fsBuffer.ToString() : null;
                }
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
                    usedPercent = total > 0 ? ClampPercent(100.0 * used / total) : 0.0;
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
            else if (kind == VolumeKind.Fixed)
            {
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

    private static double ClampPercent(double value) => Math.Clamp(value, 0.0, 100.0);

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

    // GetVolumeInformationW takes two caller-allocated StringBuilder buffers; the LibraryImport source
    // generator does not support marshalling System.Text.StringBuilder, so this one stays on DllImport
    // per this codebase's "LibraryImport in principle, DllImport only where marshalling doesn't fit" rule.
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder lpFileSystemNameBuffer,
        uint nFileSystemNameSize);
}
