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
    private readonly Action<string>? _log;
    private readonly HashSet<string> _authFailLogged = new(StringComparer.OrdinalIgnoreCase);

    public VolumeProvider(Action<string>? log = null) => _log = log;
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
        // 再ログオン後も残る割り当て（HKCU\Network）のうち、見えていない文字を UNC で補う。
        List<(string Letter, string RemotePath)>? supplements = ReadSupplementalMappings(activeLetters);
        if (supplements is not null)
        {
            for (int i = 0; i < supplements.Count; i++)
            {
                activeLetters.Add(supplements[i].Letter);
            }
        }

        if (activeLetters.Count == 0)
        {
            PublishCache(Array.Empty<VolumeSnapshot>(), refreshSucceeded: true);
            return;
        }
        _authFailLogged.RemoveWhere(l => !activeLetters.Contains(l));

        var working = new Dictionary<string, VolumeSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (VolumeSnapshot existing in _cache)
        {
            if (activeLetters.Contains(existing.DriveLetter))
            {
                working[existing.DriveLetter] = existing;
            }
        }

        bool refreshSucceeded = true;
        var pending = new List<Task<VolumeReadResult>>(activeLetters.Count);
        DateTime lastPublishUtc = DateTime.MinValue;
        foreach (string driveName in driveNames)
        {
            pending.Add(Task.Run(() => ReadVolumeForTest is { } read ? read(driveName) : ReadVolumeSafe(driveName), token));
        }

        if (supplements is not null)
        {
            foreach ((string letter, string remotePath) in supplements)
            {
                pending.Add(Task.Run(() => ReadUncVolumeForTest is { } readUnc ? readUnc(letter, remotePath) : ReadUncVolumeSafe(letter, remotePath), token));
            }
        }

        while (pending.Count > 0)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            Task<VolumeReadResult> completed = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(completed);

            try
            {
                VolumeReadResult result = await completed.ConfigureAwait(false);
                if (result.Failed)
                {
                    refreshSucceeded = false;
                    RecordRefreshFailure(result);
                    continue; // 失敗を not-ready の観測と取り違えて、正常な容量キャッシュを上書きしない。
                }
                VolumeSnapshot snapshot = result.Snapshot;
                working[snapshot.DriveLetter] = snapshot;
                LogAuthFailureOnce(snapshot, result.ErrorCode);
                if (DateTime.UtcNow - lastPublishUtc >= TimeSpan.FromMilliseconds(500))
                {
                    PublishCache(working.Values.OrderBy(v => v.DriveLetter, StringComparer.Ordinal).ToArray(), refreshSucceeded: false);
                    lastPublishUtc = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                refreshSucceeded = false;
                RecordRefreshException(ex);
                // ReadVolumeSafe never throws, but guard defensively; skip this drive for this round.
            }
        }

        PublishCache(working.Values.OrderBy(v => v.DriveLetter, StringComparer.Ordinal).ToArray(), refreshSucceeded);
    }

    /// <summary>HKCU\Network から、見えていないドライブ文字の (文字, UNC パス) を集める。
    /// レジストリの読み取り失敗や不正な値は無視し（他のドライブの更新を止めない）、補う対象が無ければ null。</summary>
    private List<(string Letter, string RemotePath)>? ReadSupplementalMappings(HashSet<string> activeLetters)
    {
        (string Letter, string? RemotePath)[] mappings;
        try
        {
            // ドライブ列挙を差し替えたテストでは、実レジストリを読まない（明示的に差し替えた場合のみ読む）。
            mappings = ReadPersistentMappingsForTest?.Invoke()
                ?? (ReadDriveNamesForTest is null ? ReadPersistentMappings() : Array.Empty<(string, string?)>());
        }
        catch
        {
            return null;
        }

        List<(string, string)>? result = null;
        foreach ((string rawLetter, string? remotePath) in mappings)
        {
            if (!TryNormalizeMapping(rawLetter, remotePath, out string letter, out string path)
                || activeLetters.Contains(letter))
            {
                continue;
            }

            result ??= new List<(string, string)>();
            bool duplicate = false;
            for (int i = 0; i < result.Count; i++)
            {
                if (string.Equals(result[i].Item1, letter, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
            }

            if (!duplicate) result.Add((letter, path));
        }

        return result;
    }

    /// <summary>"Z" / "Z:" と UNC パスを検証して "Z:" 形式へ正規化する。不正なら false（例外は出さない）。</summary>
    internal static bool TryNormalizeMapping(string? rawLetter, string? remotePath, out string letter, out string path)
    {
        letter = "";
        path = "";
        if (string.IsNullOrWhiteSpace(rawLetter) || string.IsNullOrWhiteSpace(remotePath))
        {
            return false;
        }

        string l = rawLetter.Trim().TrimEnd(':');
        if (l.Length != 1 || !char.IsAsciiLetter(l[0]))
        {
            return false;
        }

        string p = remotePath.Trim();
        if (p.Length < 3 || !p.StartsWith(@"\\", StringComparison.Ordinal) || p[2] == '\\')
        {
            return false;
        }

        letter = char.ToUpperInvariant(l[0]) + ":";
        path = p;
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

    /// <summary>補ったドライブが管理者セッションで認証できないだけの失敗か（切断ではない）。値は winerror.h:
    /// 5 ACCESS_DENIED / 86 INVALID_PASSWORD / 1219 SESSION_CREDENTIAL_CONFLICT / 1244 NOT_AUTHENTICATED /
    /// 1326 LOGON_FAILURE / 1327 ACCOUNT_RESTRICTION / 1330 PASSWORD_EXPIRED / 1331 ACCOUNT_DISABLED /
    /// 1385 LOGON_TYPE_NOT_GRANTED / 1909 ACCOUNT_LOCKED_OUT。</summary>
    internal static bool IsAuthenticationError(int error) =>
        error is 5 or 86 or 1219 or 1244 or 1326 or 1327 or 1330 or 1331 or 1385 or 1909;

    private void LogAuthFailureOnce(VolumeSnapshot snapshot, int errorCode)
    {
        if (!snapshot.IsAuthFailed)
        {
            _authFailLogged.Remove(snapshot.DriveLetter);
            return;
        }

        if (_authFailLogged.Add(snapshot.DriveLetter))
        {
            try
            {
                _log?.Invoke($"volume: {snapshot.DriveLetter} ({snapshot.NetworkPath}) は管理者セッションで認証できず容量を取得できません (Win32={errorCode})。切断の警告は出しません");
            }
            catch
            {
                // ログ失敗でサンプリングを止めない
            }
        }
    }

    /// <summary>UNC ルートへ直接問い合わせて、補ったネットワークドライブの容量を読む。例外は出さない。</summary>
    private static VolumeReadResult ReadUncVolumeSafe(string letter, string remotePath)
    {
        try
        {
            string root = remotePath.TrimEnd('\\') + "\\";
            if (GetDiskFreeSpaceExW(root, out _, out ulong total, out ulong free))
            {
                ulong used = total >= free ? total - free : 0;
                string? fileSystem = null;
                try
                {
                    var fsBuffer = new StringBuilder(261);
                    if (GetVolumeInformationW(root, new StringBuilder(261), 261, out _, out _, out _, fsBuffer, (uint)fsBuffer.Capacity)
                        && fsBuffer.Length > 0)
                    {
                        fileSystem = fsBuffer.ToString();
                    }
                }
                catch
                {
                    // ファイルシステム名は任意
                }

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

            int error = Marshal.GetLastPInvokeError();
            var notReady = new VolumeSnapshot { DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = remotePath, IsReady = false };
            if (IsAuthenticationError(error))
            {
                return new VolumeReadResult(notReady with { IsAuthFailed = true }, false, error);
            }

            return new VolumeReadResult(notReady, !IsExpectedNotReady(VolumeKind.Network, error), error);
        }
        catch (Exception ex)
        {
            return new VolumeReadResult(new VolumeSnapshot { DriveLetter = letter, Kind = VolumeKind.Network, NetworkPath = remotePath }, true, 0, ex.GetType());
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
            1201 or 1326 or 1222 or 1231 or 1232 or 1236 or 1460 or 2250,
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
