using System.Globalization;
using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>
/// 物理ディスクごとの高 Busy 継続状態を追跡するステートフル部品。
/// 状態は <see cref="DiskDeviceSnapshot.PhysicalDriveNumber"/> をキーに保持し、
/// 新しいディスクサンプルが得られた時だけ <see cref="Update"/> を呼び出して更新する。
/// 警告レベルの決定自体は <see cref="AlertEvaluator.DiskSustainedBusy(double, TimeSpan, TimeSpan, AlertLevel)"/>
/// の純粋関数へ委譲する。
/// </summary>
public sealed class DiskBusyAlertTracker
{
    public static readonly TimeSpan DefaultMaxSampleGap = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _maxSampleGap;
    private readonly AlertThresholdSet _thresholds;
    private readonly Dictionary<int, DiskBusyState> _states = new();
    private readonly HashSet<int> _activeDriveNumbersBuffer = new();
    private readonly List<int> _removedKeysBuffer = new();

    // B-28: 物理ディスクごとの Busy% の分布（解除待ちの延長を含む）。判断用のデータ採取で、警告の判定には使わない。
    // 区間の秒数は固定長の配列に足すだけなので、毎秒の経路で確保しない。ギャップ（スリープ復帰等）でも消さない。
    public static readonly TimeSpan DefaultDistributionInterval = TimeSpan.FromHours(1);
    private readonly Dictionary<int, BusyDistribution> _distributions = new();
    private readonly Action<string>? _distributionLog;
    private readonly TimeSpan _distributionInterval;
    private TimeSpan _distributionWindow;
    private readonly object _gate = new();
    private readonly List<string> _pendingLines = new();
    private TimeSpan _measuredInterval;

    /// <param name="distributionLog">Busy% の分布の出力先（null なら採取しない）。</param>
    /// <param name="distributionInterval">分布を書き出す間隔（既定 1 時間。計測が進んだ時間で数える）。</param>
    /// <param name="thresholds">警告の閾値（既定は <see cref="AlertThresholdSet.Default"/>）。媒体（HDD / SSD / NVMe）ごとに引く。
    /// 分布の境界（85 / 95 / 99%）は設定で変えても動かさず、既定値のまま採取する（ログを期間や設定をまたいで比べるため）。</param>
    public DiskBusyAlertTracker(
        TimeSpan? maxSampleGap = null, Action<string>? distributionLog = null, TimeSpan? distributionInterval = null,
        AlertThresholdSet? thresholds = null)
    {
        _maxSampleGap = maxSampleGap ?? DefaultMaxSampleGap;
        _thresholds = thresholds ?? AlertThresholdSet.Default;
        _distributionLog = distributionLog;
        _distributionInterval = distributionInterval ?? DefaultDistributionInterval;
    }

    /// <summary>
    /// ディスクスナップショットと前回サンプルからの実経過時間を渡し、各物理ディスクの
    /// 高 Busy 継続警告レベルを更新した新しいスナップショットを返す。
    /// </summary>
    /// <param name="measuredInterval">この Busy% を測った実際の区間（分布の採取用）。<paramref name="elapsed"/> は失敗が続いた
    /// 間の累積を含み得るので、分布には使わない。省略すると <paramref name="elapsed"/> を使う。</param>
    public DiskSnapshot Update(DiskSnapshot snapshot, TimeSpan elapsed, TimeSpan? measuredInterval = null)
    {
        DiskSnapshot result;
        string[]? lines = null;
        lock (_gate)
        {
            _measuredInterval = measuredInterval ?? elapsed;
            result = UpdateCore(snapshot, elapsed);
            if (_distributionLog is not null && _measuredInterval > TimeSpan.Zero && _measuredInterval <= _maxSampleGap)
            {
                _distributionWindow += _measuredInterval;
                if (_distributionWindow >= _distributionInterval)
                {
                    CollectDistributionLines();
                }
            }

            lines = TakePendingLines();
        }

        WriteLines(lines);
        return result;
    }

    /// <summary>Busy% の分布を今すぐ書き出して数え直す（終了時に呼ぶ）。ログの書き込みは排他の外で行う。</summary>
    public void FlushDistribution()
    {
        string[]? lines;
        lock (_gate)
        {
            CollectDistributionLines();
            lines = TakePendingLines();
        }

        WriteLines(lines);
    }

    private string[]? TakePendingLines()
    {
        if (_pendingLines.Count == 0)
        {
            return null;
        }

        string[] lines = _pendingLines.ToArray();
        _pendingLines.Clear();
        return lines;
    }

    private void WriteLines(string[]? lines)
    {
        if (lines is null || _distributionLog is null)
        {
            return;
        }

        foreach (string line in lines)
        {
            try
            {
                _distributionLog(line);
            }
            catch
            {
                // ログの失敗で警告の更新を止めない。
            }
        }
    }

    private void CollectDistributionLines()
    {
        _distributionWindow = TimeSpan.Zero;
        if (_distributionLog is null)
        {
            return;
        }

        foreach ((int driveNumber, BusyDistribution distribution) in _distributions)
        {
            QueueDistributionLine(driveNumber, distribution);
        }
    }

    private void DropAllDistributions()
    {
        foreach ((int driveNumber, BusyDistribution distribution) in _distributions)
        {
            QueueDistributionLine(driveNumber, distribution);
        }

        _distributions.Clear();
    }

    private void QueueDistributionLine(int driveNumber, BusyDistribution distribution)
    {
        if (!distribution.HasData)
        {
            return;
        }

        _pendingLines.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"busy-distribution: disk #{driveNumber} ({distribution.Model}) window={distribution.TotalSeconds:0}s 0-85={distribution.Seconds[0]:0}s 85-95={distribution.Seconds[1]:0}s 95-99={distribution.Seconds[2]:0}s 99+={distribution.Seconds[3]:0}s hold-extensions={distribution.HoldExtensions}"));
        distribution.Clear();
    }

    private DiskSnapshot UpdateCore(DiskSnapshot snapshot, TimeSpan elapsed)
    {
        if (snapshot.Devices.Count == 0)
        {
            // 正常な空の一覧: すべてのディスクが消えた。集計済みの分を書き出し、状態を捨てる。
            _states.Clear();
            DropAllDistributions();
            return snapshot;
        }

        // 許容間隔を超過した場合はスリープ・サスペンド復帰等の長時間停止とみなし、全ディスクの連続性をリセット
        bool isGap = elapsed <= TimeSpan.Zero || elapsed > _maxSampleGap;
        if (isGap)
        {
            _states.Clear();
        }

        // スナップショットから消失したディスクの状態を削除
        _activeDriveNumbersBuffer.Clear();
        foreach (DiskDeviceSnapshot device in snapshot.Devices)
        {
            _activeDriveNumbersBuffer.Add(device.PhysicalDriveNumber);
        }

        _removedKeysBuffer.Clear();
        foreach (int key in _states.Keys)
        {
            if (!_activeDriveNumbersBuffer.Contains(key))
            {
                _removedKeysBuffer.Add(key);
            }
        }

        foreach (int key in _removedKeysBuffer)
        {
            _states.Remove(key);
        }

        // 1 サンプルでも一覧から消えたディスクは、状態と分布を捨てる（番号が再利用されたら別の機器として数え直す）。
        _removedKeysBuffer.Clear();
        foreach (int key in _distributions.Keys)
        {
            if (!_activeDriveNumbersBuffer.Contains(key))
            {
                _removedKeysBuffer.Add(key);
            }
        }

        foreach (int key in _removedKeysBuffer)
        {
            QueueDistributionLine(key, _distributions[key]);
            _distributions.Remove(key);
        }

        DiskDeviceSnapshot[]? updatedDevices = null;
        for (int i = 0; i < snapshot.Devices.Count; i++)
        {
            DiskDeviceSnapshot device = snapshot.Devices[i];
            AlertLevel level = UpdateDevice(device, elapsed, isGap);
            if (level != device.BusyAlertLevel)
            {
                if (updatedDevices is null)
                {
                    updatedDevices = new DiskDeviceSnapshot[snapshot.Devices.Count];
                    for (int j = 0; j < i; j++)
                    {
                        updatedDevices[j] = snapshot.Devices[j];
                    }
                }

                updatedDevices[i] = device with { BusyAlertLevel = level };
            }
            else if (updatedDevices is not null)
            {
                updatedDevices[i] = device;
            }
        }

        return updatedDevices is null
            ? snapshot
            : snapshot with { Devices = updatedDevices };
    }

    /// <summary>特定の物理ディスクの現在の警告レベルを取得する（テスト・確認用）。</summary>
    public AlertLevel GetAlertLevel(int physicalDriveNumber)
    {
        return _states.TryGetValue(physicalDriveNumber, out DiskBusyState? state) ? state.CurrentLevel : AlertLevel.None;
    }

    /// <summary>全ディスクの追跡状態をリセットする。</summary>
    public void Reset()
    {
        _states.Clear();
    }

    private AlertLevel UpdateDevice(DiskDeviceSnapshot device, TimeSpan elapsed, bool isGap)
    {
        if (device.PhysicalDriveNumber < 0)
        {
            return AlertLevel.None;
        }

        double busy = device.BusyPercent;
        if (double.IsNaN(busy) || double.IsInfinity(busy) || busy < 0)
        {
            _states.Remove(device.PhysicalDriveNumber);
            return AlertLevel.None;
        }

        if (!_states.TryGetValue(device.PhysicalDriveNumber, out DiskBusyState? state))
        {
            state = new DiskBusyState();
            _states[device.PhysicalDriveNumber] = state;
        }

        if (isGap)
        {
            state.Reset();
            // ギャップ発生時は今回のサンプル区間（数時間に及び得る）を継続時間へ算入しない。
            // そのまま加算すると、復帰直後の1サンプルだけで継続時間の閾値を満たし、
            // スリープ復帰直後の一時的な高Busyを誤ってCriticalと判定してしまう。
            elapsed = TimeSpan.Zero;
        }

        DiskMediaThresholds media = _thresholds.ForDisk(device.BusType, device.IsSsd);
        if (!device.IsBusyMeasured)
        {
            // Busy% が欠測した秒は、解除の時間も分布も延長の回数も進めない（実測のないまま解除や延長を判断しない）。
            return state.CurrentLevel;
        }

        if (_distributionLog is not null && !isGap && _measuredInterval > TimeSpan.Zero && _measuredInterval <= _maxSampleGap)
        {
            if (!_distributions.TryGetValue(device.PhysicalDriveNumber, out BusyDistribution? distribution))
            {
                distribution = new BusyDistribution();
                _distributions[device.PhysicalDriveNumber] = distribution;
            }

            if (!distribution.IsSameDevice(device))
            {
                // 同じ番号が別のディスクに再利用された。集計済みの分は元のディスクのものとして出し、数え直す。
                QueueDistributionLine(device.PhysicalDriveNumber, distribution);
                distribution.Start(device);
            }

            int bucket = busy >= AlertThresholds.DiskBusyCriticalPercent ? 3
                : busy >= AlertThresholds.DiskBusyCautionPercent ? 2
                : busy >= AlertThresholds.DiskBusyRecoveryPercent ? 1
                : 0;
            distribution.Seconds[bucket] += _measuredInterval.TotalSeconds;
            if (bucket == 1 && state.CurrentLevel != AlertLevel.None && state.RecoveryDuration > TimeSpan.Zero)
            {
                // 解除待ち（85% 未満が続いていた）が、85〜95% の帯で 0 に戻される＝解除が延びる。
                distribution.HoldExtensions++;
            }
        }

        // 継続時間の更新
        if (busy >= media.BusyCriticalPercent)
        {
            state.CautionDuration += elapsed;
            state.CriticalDuration += elapsed;
            state.RecoveryDuration = TimeSpan.Zero;
        }
        else if (busy >= media.BusyCautionPercent)
        {
            state.CautionDuration += elapsed;
            state.CriticalDuration = TimeSpan.Zero;
            state.RecoveryDuration = TimeSpan.Zero;
        }
        else if (busy >= media.BusyRecoveryPercent)
        {
            // 85%〜95%のヒステリシス帯:
            // 発報前なら継続時間をリセット、発報後なら現在レベルを維持
            state.CautionDuration = TimeSpan.Zero;
            state.CriticalDuration = TimeSpan.Zero;
            state.RecoveryDuration = TimeSpan.Zero;
        }
        else
        {
            // 85%未満: 解除候補時間を進める
            state.CautionDuration = TimeSpan.Zero;
            state.CriticalDuration = TimeSpan.Zero;
            if (state.CurrentLevel != AlertLevel.None)
            {
                state.RecoveryDuration += elapsed;
            }
            else
            {
                state.RecoveryDuration = TimeSpan.Zero;
            }
        }

        AlertLevel newLevel = AlertEvaluator.DiskSustainedBusy(
            media,
            busy,
            state.CautionDuration,
            state.CriticalDuration,
            state.RecoveryDuration,
            state.CurrentLevel);

        state.CurrentLevel = newLevel;

        if (newLevel == AlertLevel.None)
        {
            state.RecoveryDuration = TimeSpan.Zero;
        }

        return newLevel;
    }

    private sealed class BusyDistribution
    {
        /// <summary>0〜85、85〜95、95〜99、99 以上の各区間の秒数。</summary>
        public readonly double[] Seconds = new double[4];
        public int HoldExtensions;
        public string Model = "";
        private string _busType = "";
        private ulong _capacityBytes;
        private bool _started;

        public bool IsSameDevice(DiskDeviceSnapshot device) =>
            _started && string.Equals(Model, device.Model, StringComparison.Ordinal)
            && string.Equals(_busType, device.BusType, StringComparison.Ordinal) && _capacityBytes == device.CapacityBytes;

        public void Start(DiskDeviceSnapshot device)
        {
            Model = device.Model;
            _busType = device.BusType;
            _capacityBytes = device.CapacityBytes;
            _started = true;
            Clear();
        }

        public double TotalSeconds => Seconds[0] + Seconds[1] + Seconds[2] + Seconds[3];
        public bool HasData => TotalSeconds > 0 || HoldExtensions > 0;

        public void Clear()
        {
            Array.Clear(Seconds);
            HoldExtensions = 0;
        }
    }

    private sealed class DiskBusyState
    {
        public AlertLevel CurrentLevel { get; set; } = AlertLevel.None;
        public TimeSpan CautionDuration { get; set; } = TimeSpan.Zero;
        public TimeSpan CriticalDuration { get; set; } = TimeSpan.Zero;
        public TimeSpan RecoveryDuration { get; set; } = TimeSpan.Zero;

        public void Reset()
        {
            CurrentLevel = AlertLevel.None;
            CautionDuration = TimeSpan.Zero;
            CriticalDuration = TimeSpan.Zero;
            RecoveryDuration = TimeSpan.Zero;
        }
    }
}
