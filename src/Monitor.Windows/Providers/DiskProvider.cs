using System.Globalization;
using System.Runtime.InteropServices;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>Supplies <see cref="DiskSnapshot"/> for every physical disk on the machine, combining three
/// sources: PDH <c>\PhysicalDisk(*)\</c> counters for Read/Write/% Disk Time (per-second), StorageApi's
/// IOCTL_STORAGE_QUERY_PROPERTY temperature read (cached for a short interval; this same read also carries
/// the drive's self-reported warning/critical temperature thresholds, cached sticky per drive), and StorageApi's static
/// identity/capacity/volume-mapping enumeration (cached, refreshed every
/// <see cref="StaticInfoRefreshInterval"/> to tolerate disks being added/removed at runtime).
/// Physical disks that PDH does not report an instance for (e.g. it briefly lags a hot-plug) are still
/// included, with Read/Write/Busy reported as 0.</summary>
public sealed class DiskProvider : IMetricProvider<DiskSnapshot>
{
    private const string ReadCounterPath = @"\PhysicalDisk(*)\Disk Read Bytes/sec";
    private const string WriteCounterPath = @"\PhysicalDisk(*)\Disk Write Bytes/sec";
    private const string BusyCounterPath = @"\PhysicalDisk(*)\% Disk Time";
    private const string TotalInstanceName = "_Total";

    private static readonly TimeSpan StaticInfoRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TemperatureRefreshInterval = TimeSpan.FromSeconds(10);

    private readonly Func<IReadOnlyList<PhysicalDiskInfo>> _enumerateDisks;
    private readonly Func<IReadOnlyList<VolumeToDiskMapping>> _enumerateVolumes;
    private readonly Func<int, DiskTemperatureReading> _readTemperature;
    private readonly Func<(Dictionary<int, PdhDiskRates> ByDrive, PdhDiskRates? Total)>? _readRates;

    private PdhQuery? _query;
    private PdhMultiCounter? _readCounter;
    private PdhMultiCounter? _writeCounter;
    private PdhMultiCounter? _busyCounter;

    private DiskStaticState _staticState = DiskStaticState.Empty;
    private DateTime _lastStaticRefreshUtc = DateTime.MinValue;
    private DateTime _lastTemperatureRefreshUtc = DateTime.MinValue;

    // Warning/critical temperature thresholds are static per drive, but they arrive for free in the same
    // per-sample temperature IOCTL call (see Sample()) rather than the separate 30-second static-info
    // refresh, which doesn't touch temperature at all today - adding them there would mean a second,
    // redundant IOCTL per drive every refresh instead of reusing data already being read every sample.
    // Kept sticky (last known-good value per field) so a single transient read failure - which already
    // nulls out that sample's current temperature - doesn't also blank out an otherwise-known threshold.
    private readonly Dictionary<int, (double? Warning, double? Critical)> _temperatureThresholds = new();
    private readonly Dictionary<int, DiskTemperatureReading> _temperatureReadings = new();

    // ReadPdhRates() で毎秒使い回すバッファ。呼び出しの都度 Clear() してから詰め直す。
    private readonly Dictionary<int, PdhDiskRates> _pdhRatesByDriveBuffer = new();
    private readonly Dictionary<int, DiskRateAccumulator> _rateAccumulatorsBuffer = new();
    private readonly List<DiskDeviceSnapshot> _deviceBuffer = new();

    // 物理ディスクごとの直前の出力。値が前回と全く同じなら（読み書きのないディスクなど）作り直さず同じインスタンスを
    // 返す（B-07）。スナップショットは不変なので共有しても安全で、警告の判定側も「変化がなければ元のインスタンス」を
    // 前提にしている。
    private readonly Dictionary<int, DiskDeviceSnapshot> _lastDevices = new();

    public string Name => "Disk";

    public bool IsAvailable { get; private set; }

    public bool LastSampleFailed { get; private set; }

    public DiskProvider() : this(
        StorageApi.EnumeratePhysicalDisks,
        StorageApi.EnumerateFixedVolumesWithDiskMapping,
        StorageApi.TryReadTemperature,
        readRates: null)
    {
    }

    internal DiskProvider(
        Func<IReadOnlyList<PhysicalDiskInfo>> enumerateDisks,
        Func<IReadOnlyList<VolumeToDiskMapping>> enumerateVolumes,
        Func<int, DiskTemperatureReading>? readTemperature = null,
        Func<(Dictionary<int, PdhDiskRates> ByDrive, PdhDiskRates? Total)>? readRates = null)
    {
        _enumerateDisks = enumerateDisks;
        _enumerateVolumes = enumerateVolumes;
        _readTemperature = readTemperature ?? StorageApi.TryReadTemperature;
        _readRates = readRates;
    }

    public void Initialize()
    {
        try
        {
            PdhQuery? query = PdhQuery.TryCreate();
            if (query is not null)
            {
                PdhMultiCounter? readCounter = query.AddMultiCounter(ReadCounterPath);
                PdhMultiCounter? writeCounter = query.AddMultiCounter(WriteCounterPath);
                PdhMultiCounter? busyCounter = query.AddMultiCounter(BusyCounterPath);

                if (readCounter is not null && writeCounter is not null && busyCounter is not null)
                {
                    _query = query;
                    _readCounter = readCounter;
                    _writeCounter = writeCounter;
                    _busyCounter = busyCounter;

                    // Rate counters need a first Collect() here so the first real Sample() already has a
                    // meaningful (non-zero) baseline; the second Collect happens on the first Sample() call.
                    _query.Collect();
                }
                else
                {
                    query.Dispose();
                }
            }
        }
        catch
        {
            _query = null;
        }

        RefreshStaticInfo();
        RefreshTemperatures();

        // Available if either PDH counters work or StorageApi found at least one physical disk -
        // either source alone is still useful (e.g. PDH missing on a locked-down RDP session should not
        // hide disk identity/temperature, and PDH-only should not be blocked by a StorageApi hiccup).
        IsAvailable = _query is not null || _staticState.PhysicalDisks.Count > 0;
    }

    public DiskSnapshot Sample(TimeSpan elapsed)
    {
        if (!IsAvailable)
        {
            return DiskSnapshot.Empty;
        }

        LastSampleFailed = false;
        try
        {
            if (DateTime.UtcNow - _lastStaticRefreshUtc >= StaticInfoRefreshInterval)
            {
                RefreshStaticInfo();
            }

            if (DateTime.UtcNow - _lastTemperatureRefreshUtc >= TemperatureRefreshInterval)
            {
                RefreshTemperatures();
            }

            (Dictionary<int, PdhDiskRates> byDrive, PdhDiskRates? total) = ReadPdhRates();

            DiskStaticState staticState = _staticState;
            IReadOnlyList<PhysicalDiskInfo> physicalDisks = staticState.PhysicalDisks;
            Dictionary<int, DiskStaticProjection> projections = staticState.Projections;

            _deviceBuffer.Clear();
            if (_deviceBuffer.Capacity < physicalDisks.Count)
            {
                _deviceBuffer.Capacity = physicalDisks.Count;
            }

            for (int diskIndex = 0; diskIndex < physicalDisks.Count; diskIndex++)
            {
                PhysicalDiskInfo disk = physicalDisks[diskIndex];
                byDrive.TryGetValue(disk.DriveNumber, out PdhDiskRates rates);

                _temperatureReadings.TryGetValue(disk.DriveNumber, out DiskTemperatureReading temperatureReading);
                _temperatureThresholds.TryGetValue(disk.DriveNumber, out (double? Warning, double? Critical) thresholds);
                double? warningC = thresholds.Warning;
                double? criticalC = thresholds.Critical;

                if (!projections.TryGetValue(disk.DriveNumber, out DiskStaticProjection projection))
                {
                    projection = new DiskStaticProjection(
                        Array.Empty<LogicalVolumeSnapshot>(),
                        string.Create(CultureInfo.InvariantCulture, $"Disk {disk.DriveNumber}"));
                }

                if (_lastDevices.TryGetValue(disk.DriveNumber, out DiskDeviceSnapshot? previous)
                    && previous.Model == disk.Model
                    && previous.BusType == disk.BusType
                    && previous.IsSsd == disk.IsSsd
                    && previous.CapacityBytes == disk.CapacityBytes
                    && previous.ReadBytesPerSec == rates.Read
                    && previous.WriteBytesPerSec == rates.Write
                    && previous.BusyPercent == rates.Busy
                    && previous.IsBusyMeasured == rates.BusyMeasured
                    && previous.TemperatureC == temperatureReading.CurrentC
                    && previous.WarningTemperatureC == warningC
                    && previous.CriticalTemperatureC == criticalC
                    && ReferenceEquals(previous.Volumes, projection.Volumes)
                    && previous.DisplayName == projection.DisplayName)
                {
                    _deviceBuffer.Add(previous);
                    continue;
                }

                var device = new DiskDeviceSnapshot
                {
                    PhysicalDriveNumber = disk.DriveNumber,
                    Model = disk.Model,
                    BusType = disk.BusType,
                    IsSsd = disk.IsSsd,
                    CapacityBytes = disk.CapacityBytes,
                    ReadBytesPerSec = rates.Read,
                    WriteBytesPerSec = rates.Write,
                    BusyPercent = rates.Busy,
                    IsBusyMeasured = rates.BusyMeasured,
                    TemperatureC = temperatureReading.CurrentC,
                    WarningTemperatureC = warningC,
                    CriticalTemperatureC = criticalC,
                    Volumes = projection.Volumes,
                    DisplayName = projection.DisplayName,
                };
                _lastDevices[disk.DriveNumber] = device;
                _deviceBuffer.Add(device);
            }

            _deviceBuffer.Sort(static (a, b) => a.PhysicalDriveNumber.CompareTo(b.PhysicalDriveNumber));

            double totalRead = total?.Read ?? 0.0;
            double totalWrite = total?.Write ?? 0.0;
            double totalBusy = total?.Busy ?? 0.0;
            if (total is null)
            {
                for (int i = 0; i < _deviceBuffer.Count; i++)
                {
                    DiskDeviceSnapshot device = _deviceBuffer[i];
                    totalRead += device.ReadBytesPerSec;
                    totalWrite += device.WriteBytesPerSec;
                    totalBusy = Math.Max(totalBusy, device.BusyPercent);
                }
            }

            return new DiskSnapshot
            {
                // The working list is reused on the next sample, so publish a distinct backing collection.
                Devices = _deviceBuffer.ToArray(),
                TotalReadBytesPerSec = totalRead,
                TotalWriteBytesPerSec = totalWrite,
                BusyPercent = ClampPercent(totalBusy),
            };
        }
        catch
        {
            LastSampleFailed = true;
            return DiskSnapshot.Empty;
        }
    }

    public void Dispose()
    {
        _query?.Dispose();
        _query = null;
        _readCounter = null;
        _writeCounter = null;
        _busyCounter = null;
        _staticState = DiskStaticState.Empty;
        _lastDevices.Clear();
        _temperatureThresholds.Clear();
        _temperatureReadings.Clear();
        IsAvailable = false;
    }

    /// <summary>Merges this sample's warning/critical threshold reading into the sticky per-drive cache
    /// (field by field, so a threshold that came back null this sample - e.g. a transient IOCTL hiccup -
    /// doesn't clobber a previously known-good value for that same field) and returns the resulting pair
    /// to use for this sample.</summary>
    private (double? Warning, double? Critical) UpdateAndGetThresholds(int driveNumber, DiskTemperatureReading reading)
    {
        _temperatureThresholds.TryGetValue(driveNumber, out (double? Warning, double? Critical) previous);

        double? warning = reading.WarningC ?? previous.Warning;
        double? critical = reading.CriticalC ?? previous.Critical;

        if (warning.HasValue || critical.HasValue)
        {
            _temperatureThresholds[driveNumber] = (warning, critical);
        }

        return (warning, critical);
    }

    /// <summary>ディスクごとの温度 IOCTL をまとめて実行し、短時間キャッシュする。
    /// 温度は 1 秒単位で変化を追う必要がなく、この周期にすることで常駐時のハンドル操作を削減する。</summary>
    internal void RefreshTemperatures()
    {
        foreach (PhysicalDiskInfo disk in _staticState.PhysicalDisks)
        {
            DiskTemperatureReading reading;
            try
            {
                reading = _readTemperature(disk.DriveNumber);
            }
            catch
            {
                reading = default;
            }

            _temperatureReadings[disk.DriveNumber] = reading;
            UpdateAndGetThresholds(disk.DriveNumber, reading);
        }

        _lastTemperatureRefreshUtc = DateTime.UtcNow;
    }

    /// <summary>Re-reads physical disk identity/capacity and physical&lt;-&gt;logical volume mapping from
    /// StorageApi. Cheap-ish (opens every \\.\PhysicalDriveN and every fixed \\.\X: once) but not free,
    /// hence only called from Initialize() and every StaticInfoRefreshInterval thereafter. Never throws.</summary>
    internal void RefreshStaticInfo()
    {
        IReadOnlyList<PhysicalDiskInfo> physicalDisks;
        try
        {
            physicalDisks = _enumerateDisks();
        }
        catch
        {
            physicalDisks = Array.Empty<PhysicalDiskInfo>();
        }

        IReadOnlyList<VolumeToDiskMapping> volumes;
        try
        {
            volumes = _enumerateVolumes();
        }
        catch
        {
            volumes = Array.Empty<VolumeToDiskMapping>();
        }

        Dictionary<int, DiskStaticProjection> projections = BuildStaticProjections(physicalDisks, volumes);

        // 物理ディスク一覧と静的 volume 投影を単一の参照代入で atomic に更新する
        _staticState = new DiskStaticState(physicalDisks, projections);
        // 取り外されたディスクの直前の出力が残り続けないよう、静的情報を取り直したときに捨てる。
        _lastDevices.Clear();
        _lastStaticRefreshUtc = DateTime.UtcNow;
    }

    internal static Dictionary<int, DiskStaticProjection> BuildStaticProjections(
        IReadOnlyList<PhysicalDiskInfo> physicalDisks,
        IReadOnlyList<VolumeToDiskMapping> volumes)
    {
        var volumesByDisk = new Dictionary<int, List<LogicalVolumeSnapshot>>();

        foreach (VolumeToDiskMapping volume in volumes)
        {
            if (!volumesByDisk.TryGetValue(volume.DiskNumber, out List<LogicalVolumeSnapshot>? list))
            {
                list = new List<LogicalVolumeSnapshot>();
                volumesByDisk[volume.DiskNumber] = list;
            }

            double usedPercent = volume.TotalBytes > 0
                ? ClampPercent(100.0 * (volume.TotalBytes - volume.FreeBytes) / volume.TotalBytes)
                : 0.0;

            list.Add(new LogicalVolumeSnapshot
            {
                DriveLetter = volume.DriveLetter,
                Label = volume.Label,
                TotalBytes = volume.TotalBytes,
                FreeBytes = volume.FreeBytes,
                UsedPercent = usedPercent,
            });
        }

        var projections = new Dictionary<int, DiskStaticProjection>(physicalDisks.Count);

        foreach (PhysicalDiskInfo disk in physicalDisks)
        {
            IReadOnlyList<LogicalVolumeSnapshot> diskVolumes = volumesByDisk.TryGetValue(disk.DriveNumber, out List<LogicalVolumeSnapshot>? list)
                ? list.ToArray()
                : Array.Empty<LogicalVolumeSnapshot>();

            string displayName = diskVolumes.Count > 0
                ? string.Join(' ', diskVolumes.Select(v => v.DriveLetter))
                : string.Create(CultureInfo.InvariantCulture, $"Disk {disk.DriveNumber}");

            projections[disk.DriveNumber] = new DiskStaticProjection(diskVolumes, displayName);
        }

        return projections;
    }

    /// <summary>Collects and reads the three PDH counters, splitting instance values into a per-physical-
    /// -drive-number lookup (parsed from the leading digit token of instance names like "0 C:") and the
    /// separate "_Total" instance. Returns an empty dictionary and null total if PDH is unavailable.</summary>
    internal (Dictionary<int, PdhDiskRates> ByDrive, PdhDiskRates? Total) ReadPdhRates(bool collect = true)
    {
        if (_readRates is not null)
        {
            return _readRates();
        }

        Dictionary<int, PdhDiskRates> byDrive = _pdhRatesByDriveBuffer;
        byDrive.Clear();

        if ((collect && _query is null) || _readCounter is null || _writeCounter is null || _busyCounter is null)
        {
            return (byDrive, null);
        }

        if (collect && !_query!.Collect())
        {
            LastSampleFailed = true;
            return (byDrive, null);
        }

        Dictionary<int, DiskRateAccumulator> accumulators = _rateAccumulatorsBuffer;
        accumulators.Clear();
        double totalRead = 0.0;
        double totalWrite = 0.0;
        double totalBusy = 0.0;
        bool readTotalOk = false, writeTotalOk = false, busyTotalOk = false;
        bool readDeviceOk = false, writeDeviceOk = false, busyDeviceOk = false;

        foreach (PdhItemSpan item in _readCounter.Enumerate())
        {
            if (item.ReadStatus != PdhReadStatus.Success)
            {
                if (item.ReadStatus == PdhReadStatus.Failed && !item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
                    LastSampleFailed = true;
                continue;
            }
            if (item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
            {
                totalRead = item.Value;
                readTotalOk = true;
            }
            else if (TryParseDriveNumber(item.InstanceName, out int driveNumber))
            {
                readDeviceOk = true;
                ref DiskRateAccumulator acc = ref CollectionsMarshal.GetValueRefOrAddDefault(accumulators, driveNumber, out _);
                acc.Read = item.Value;
            }
        }

        foreach (PdhItemSpan item in _writeCounter.Enumerate())
        {
            if (item.ReadStatus != PdhReadStatus.Success)
            {
                if (item.ReadStatus == PdhReadStatus.Failed && !item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
                    LastSampleFailed = true;
                continue;
            }
            if (item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
            {
                totalWrite = item.Value;
                writeTotalOk = true;
            }
            else if (TryParseDriveNumber(item.InstanceName, out int driveNumber))
            {
                writeDeviceOk = true;
                ref DiskRateAccumulator acc = ref CollectionsMarshal.GetValueRefOrAddDefault(accumulators, driveNumber, out _);
                acc.Write = item.Value;
            }
        }

        foreach (PdhItemSpan item in _busyCounter.Enumerate())
        {
            if (item.ReadStatus != PdhReadStatus.Success)
            {
                if (item.ReadStatus == PdhReadStatus.Failed && !item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
                    LastSampleFailed = true;
                continue;
            }
            if (item.InstanceName.Equals(TotalInstanceName, StringComparison.OrdinalIgnoreCase))
            {
                totalBusy = ClampPercent(item.Value);
                busyTotalOk = true;
            }
            else if (TryParseDriveNumber(item.InstanceName, out int driveNumber))
            {
                busyDeviceOk = true;
                ref DiskRateAccumulator acc = ref CollectionsMarshal.GetValueRefOrAddDefault(accumulators, driveNumber, out _);
                acc.Busy = ClampPercent(item.Value);
                acc.HasBusy = true;
            }
        }

        // _Total のみの失敗なら、正常なデバイス別値の合計を有効な代替元として使う。
        LastSampleFailed |= _readCounter.LastApiReadFailed || _writeCounter.LastApiReadFailed || _busyCounter.LastApiReadFailed ||
            (_readCounter.LastReadFailed && !readDeviceOk) || (_writeCounter.LastReadFailed && !writeDeviceOk) ||
            (_busyCounter.LastReadFailed && !busyDeviceOk);
        bool hasTotal = readTotalOk && writeTotalOk && busyTotalOk;
        PdhDiskRates? total = hasTotal ? new PdhDiskRates(totalRead, totalWrite, totalBusy) : null;
        foreach ((int driveNumber, DiskRateAccumulator acc) in accumulators)
        {
            byDrive[driveNumber] = new PdhDiskRates(acc.Read, acc.Write, acc.Busy, acc.HasBusy);
        }

        return (byDrive, total);
    }

    /// <summary>Parses the leading physical-disk-number token from a PDH PhysicalDisk instance name,
    /// e.g. "0 C:" -&gt; 0, "1 D: E:" -&gt; 1. Returns false for anything that does not start with digits
    /// (notably "_Total").</summary>
    internal static bool TryParseDriveNumber(ReadOnlySpan<char> instanceName, out int driveNumber)
    {
        ReadOnlySpan<char> trimmed = instanceName.Trim();
        int spaceIndex = trimmed.IndexOf(' ');
        ReadOnlySpan<char> numberToken = spaceIndex > 0 ? trimmed[..spaceIndex] : trimmed;
        return int.TryParse(numberToken, NumberStyles.None, CultureInfo.InvariantCulture, out driveNumber);
    }

    private static double ClampPercent(double value) => Math.Clamp(value, 0.0, 100.0);

    private struct DiskRateAccumulator
    {
        public double Read;
        public double Write;
        public double Busy;
        public bool HasBusy;
    }

    internal readonly record struct PdhDiskRates(double Read, double Write, double Busy, bool BusyMeasured = true);

    internal sealed class DiskStaticState
    {
        public IReadOnlyList<PhysicalDiskInfo> PhysicalDisks { get; }
        public Dictionary<int, DiskStaticProjection> Projections { get; }

        public DiskStaticState(
            IReadOnlyList<PhysicalDiskInfo> physicalDisks,
            Dictionary<int, DiskStaticProjection> projections)
        {
            PhysicalDisks = physicalDisks;
            Projections = projections;
        }

        public static DiskStaticState Empty { get; } = new(
            Array.Empty<PhysicalDiskInfo>(),
            new Dictionary<int, DiskStaticProjection>());
    }

    internal readonly record struct DiskStaticProjection(
        IReadOnlyList<LogicalVolumeSnapshot> Volumes,
        string DisplayName);
}
