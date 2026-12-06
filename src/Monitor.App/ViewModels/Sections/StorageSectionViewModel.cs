using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「ストレージ」セクション（物理ディスクの見出し行と配下のボリューム行、ネットワークドライブ）。
/// 見出しの警告は折りたたみ中も全ディスク・全ボリュームから評価する。</summary>
public sealed class StorageSectionViewModel : SectionViewModel
{
    private static readonly string[] ShortRateUnits = ["", "K", "M", "G", "T"];
    private const int ShortRateBufferLength = 32;

    private float[]? _readSparklineSpare;
    private float[]? _writeSparklineSpare;

    // Apply で毎秒使い回すバッファ。Clear() してから詰め直す（CpuProvider._coreBuffer と同じ方針）。
    private readonly HashSet<int> _diskNumbersBuffer = new();
    private readonly Dictionary<int, List<VolumeSnapshot>> _volumesByDiskBuffer = new();
    private readonly List<VolumeSnapshot> _unresolvedVolumesBuffer = new();
    private readonly List<VolumeSnapshot> _networkVolumesBuffer = new();
    private readonly List<DiskDeviceSnapshot> _sortedDiskDevicesBuffer = new();
    private readonly List<string> _desiredStorageKeysBuffer = new();

    // 見出しは、原因の計測ごとに取得不能と復帰を覚える（別の計測の取得不能で、正常な計測の発報を抑止しない）。
    // 取得不能からの復帰の更新に加え、見出しのレベルの原因が Busy 継続警告の解除待ちだけのときもパルスを抑止する。
    private bool _storageTempWasUnavailable = true;
    private bool _storageBusyWasUnavailable = true;
    private bool _storageVolumesWasUnavailable = true;
    private int _storageKnownTemperatureCount;

    internal StorageSectionViewModel(SidebarContext context)
        : base(context, "storage")
    {
        Rows = new ObservableCollection<StorageRowViewModel>();
    }

    public ObservableCollection<StorageRowViewModel> Rows { get; }

    // 読み込みと書き込みは 1 つのグラフに 2 色で重ねて描いているので、値も系列ごとに分けて持ち、
    // XAML 側でグラフの線と同じ色を付けて凡例を兼ねさせる。
    private string _readLineText = string.Empty;
    public string ReadLineText { get => _readLineText; private set => SetProperty(ref _readLineText, value); }

    private string _writeLineText = string.Empty;
    public string WriteLineText { get => _writeLineText; private set => SetProperty(ref _writeLineText, value); }

    private float[] _readSparkline = Array.Empty<float>();
    public float[] ReadSparkline { get => _readSparkline; private set => SetProperty(ref _readSparkline, value); }

    private float[] _writeSparkline = Array.Empty<float>();
    public float[] WriteSparkline { get => _writeSparkline; private set => SetProperty(ref _writeSparkline, value); }

    /// <summary>
    /// 全ての物理ディスクの見出し行を表示するか（<see cref="AppSettings.ShowAllDisks"/>）。false のときは、
    /// ドライブ文字を持つボリュームが 1 つもない物理ディスクの見出し行を隠す。隠したディスクの警告は
    /// 引き続き評価し、見出しの <see cref="SectionViewModel.AlertLevel"/> に反映する。変更すると保存し、各ディスク行の表示を計算し直す。
    /// 見出しの警告レベルは全行（ディスク見出し行・ボリューム行・ネットワーク行）が持つ AlertLevel の最大値（Apply で行の更新後に集計する）。
    /// </summary>
    public bool ShowAllDisks
    {
        get => Context.Settings.ShowAllDisks;
        set
        {
            if (Context.Settings.ShowAllDisks == value)
            {
                return;
            }

            Context.Settings.ShowAllDisks = value;
            RaisePropertyChanged(nameof(ShowAllDisks));
            Context.SaveSettings(Context.Settings);
            // 行の一覧と警告・パルス・スパークラインには触れない。各ディスク行の表示だけを計算し直す。
            for (int i = 0; i < Rows.Count; i++)
            {
                Rows[i].UpdateFilter(Rows[i].IsHideCandidate, value);
            }
        }
    }

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Apply(latest.Disk, latest.Volumes, latest.Thermal);
        }
    }

    /// <summary>
    /// 「ストレージ」セクション（物理ディスク見出し行 + 配下ボリューム行）を組み立てる。
    /// 物理ディスク番号の昇順に「ディスク見出し行（キー "#3"）」→「そのディスクへ紐づくボリューム行
    /// （キーはドライブレター、ドライブレター昇順）」を並べる。物理ディスクへ解決できないローカルボリューム
    /// はグループ群の後ろに見出し無しで、ネットワークドライブは最後にまとめて続ける。
    /// "#" 始まりの見出しキーとドライブレター（英字+":"）のボリュームキーは形が異なるため衝突しない。
    /// R/W・温度は物理ディスク見出し行に集約したので、複数ボリュームへの重複表示回避ロジックは不要になった。
    /// </summary>
    internal void Apply(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
    {
        PulseSuppressed = ComputePulseSuppressed(disk, volumes, thermal);

        if (IsUnavailable(MetricSources.Thermal)) thermal = ThermalSnapshot.Empty;
        ulong totalCapacityBytes = 0;
        ulong usedCapacityBytes = 0;

        for (int i = 0; i < volumes.Count; i++)
        {
            VolumeSnapshot v = volumes[i];
            // 全体使用率（overallPercent）にはこの PC のローカルディスク容量だけを積算する。
            // ネットワークドライブは NAS 側の全容量を持ち込んでしまい、ローカルの使用状況とは
            // 無関係に率を歪めるため除外する（旧実装からの既存挙動を維持）。
            if (v.Kind != VolumeKind.Network && v.IsReady && v.TotalBytes > 0)
            {
                totalCapacityBytes += v.TotalBytes;
                usedCapacityBytes += v.UsedBytes;
            }
        }

        double overallPercent = totalCapacityBytes > 0 ? 100.0 * usedCapacityBytes / totalCapacityBytes : 0.0;

        // 要約テキスト（折りたたみ時表示）は常時更新
        Summary = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"{volumes.Count} ドライブ · {ByteFormatter.Percent(overallPercent)} · R {ShortRate(disk.TotalReadBytesPerSec)} W {ShortRate(disk.TotalWriteBytesPerSec)}");

        if (IsUnavailable(MetricSources.Disk | MetricSources.Volumes)) Summary = "—";

        if (!IsExpanded)
        {
            // 折りたたみ中は行 VM やスパークラインを生成せず、警告レベルのみ判定して反映
            AlertLevel = EvaluateAlertLevel(disk, volumes, thermal);
            return;
        }

        ReadLineText = TextInterner.Concat("R ", ByteFormatter.BytesPerSec(disk.TotalReadBytesPerSec));
        WriteLineText = TextInterner.Concat("W ", ByteFormatter.BytesPerSec(disk.TotalWriteBytesPerSec));
        if (IsUnavailable(MetricSources.Disk)) ReadLineText = WriteLineText = "—";
        ReadSparkline = IsUnavailable(MetricSources.Disk) ? Array.Empty<float>() : Context.NextSparkline(MetricSeries.DiskReadBytesPerSec, _readSparkline, ref _readSparklineSpare);
        WriteSparkline = IsUnavailable(MetricSources.Disk) ? Array.Empty<float>() : Context.NextSparkline(MetricSeries.DiskWriteBytesPerSec, _writeSparkline, ref _writeSparklineSpare);

        _diskNumbersBuffer.Clear();
        IReadOnlyList<DiskDeviceSnapshot> devices = disk.Devices;
        for (int i = 0; i < devices.Count; i++)
        {
            _diskNumbersBuffer.Add(devices[i].PhysicalDriveNumber);
        }

        // 物理ディスク番号 → 配下ボリューム（ドライブレター昇順）。解決できないローカルボリュームと
        // ネットワークドライブは別リストへ振り分け、グループ群の後ろにまとめて続ける。
        // ディスク数は起動後ほぼ不変なので、キーごとの内側リストは Clear() して使い回す
        // （消えたディスク番号のキー自体は残っても空のまま参照されないだけなので無害）。
        foreach (List<VolumeSnapshot> list in _volumesByDiskBuffer.Values)
        {
            list.Clear();
        }

        _unresolvedVolumesBuffer.Clear();
        _networkVolumesBuffer.Clear();

        for (int i = 0; i < volumes.Count; i++)
        {
            VolumeSnapshot v = volumes[i];
            if (v.Kind == VolumeKind.Network)
            {
                _networkVolumesBuffer.Add(v);
            }
            else if (v.PhysicalDriveNumber is int pd && _diskNumbersBuffer.Contains(pd))
            {
                if (!_volumesByDiskBuffer.TryGetValue(pd, out List<VolumeSnapshot>? list))
                {
                    list = new List<VolumeSnapshot>();
                    _volumesByDiskBuffer[pd] = list;
                }

                list.Add(v);
            }
            else
            {
                _unresolvedVolumesBuffer.Add(v);
            }
        }

        foreach (List<VolumeSnapshot> list in _volumesByDiskBuffer.Values)
        {
            list.Sort((a, b) => string.CompareOrdinal(a.DriveLetter, b.DriveLetter));
        }

        _unresolvedVolumesBuffer.Sort((a, b) => string.CompareOrdinal(a.DriveLetter, b.DriveLetter));
        _networkVolumesBuffer.Sort((a, b) => string.CompareOrdinal(a.DriveLetter, b.DriveLetter));

        _sortedDiskDevicesBuffer.Clear();
        for (int i = 0; i < devices.Count; i++)
        {
            _sortedDiskDevicesBuffer.Add(devices[i]);
        }
        _sortedDiskDevicesBuffer.Sort((a, b) => a.PhysicalDriveNumber.CompareTo(b.PhysicalDriveNumber));

        // 最終的な行の並び順（ディスク見出し→配下ボリューム→未解決ボリューム→ネットワーク）でキーだけを
        // 先に列挙する。後続の削除判定・行の並べ替えの両方で使うので、キー文字列の組み立てもここで1回だけ行う。
        _desiredStorageKeysBuffer.Clear();

        foreach (DiskDeviceSnapshot d in _sortedDiskDevicesBuffer)
        {
            _desiredStorageKeysBuffer.Add(BuildDiskRowKey(d.PhysicalDriveNumber));

            if (_volumesByDiskBuffer.TryGetValue(d.PhysicalDriveNumber, out List<VolumeSnapshot>? childVolumes))
            {
                foreach (VolumeSnapshot v in childVolumes)
                {
                    _desiredStorageKeysBuffer.Add(v.DriveLetter);
                }
            }
        }

        foreach (VolumeSnapshot v in _unresolvedVolumesBuffer)
        {
            _desiredStorageKeysBuffer.Add(v.DriveLetter);
        }

        foreach (VolumeSnapshot v in _networkVolumesBuffer)
        {
            _desiredStorageKeysBuffer.Add(v.DriveLetter);
        }

        // 消えた行（ディスクの脱着・ボリュームのマウント解除）を先に削除してから、残りは既存行をキーで
        // 直接照合して更新する（UpdateProcesses と同じ方針）。中間の Dictionary<string, Action<>> は介さない。
        for (int i = Rows.Count - 1; i >= 0; i--)
        {
            if (!_desiredStorageKeysBuffer.Contains(Rows[i].Key))
            {
                Rows.RemoveAt(i);
            }
        }

        int rowIndex = 0;

        bool showAllDisks = Context.Settings.ShowAllDisks;
        bool associationUnknown = HasUnclaimedLocalVolume(_sortedDiskDevicesBuffer);

        foreach (DiskDeviceSnapshot d in _sortedDiskDevicesBuffer)
        {
            _volumesByDiskBuffer.TryGetValue(d.PhysicalDriveNumber, out List<VolumeSnapshot>? childVolumes);
            StorageRowViewModel diskRow = FindOrCreateStorageRow(_desiredStorageKeysBuffer[rowIndex], out int existingDiskIndex);
            ApplyDiskRow(diskRow, d, thermal);
            // 隠す候補: このサンプルのボリュームとの対応付けで、ボリュームが 1 つもないと言えるディスク。
            diskRow.UpdateFilter(!associationUnknown && !HasVolumes(d, childVolumes), showAllDisks);
            diskRow.SetTreePosition(isInDiskGroup: false, isLastInGroup: false);
            PlaceStorageRow(diskRow, existingDiskIndex, rowIndex);
            rowIndex++;

            if (childVolumes is not null)
            {
                // ツリー線（├ / └）のため、最後の子かどうかを添字で判定する。
                for (int c = 0; c < childVolumes.Count; c++)
                {
                    VolumeSnapshot v = childVolumes[c];
                    StorageRowViewModel volumeRow = FindOrCreateStorageRow(_desiredStorageKeysBuffer[rowIndex], out int existingVolumeIndex);
                    ApplyVolumeRow(volumeRow, v, StorageRowKind.Volume);
                    volumeRow.SetTreePosition(isInDiskGroup: true, isLastInGroup: c == childVolumes.Count - 1);
                    PlaceStorageRow(volumeRow, existingVolumeIndex, rowIndex);
                    rowIndex++;
                }
            }
        }

        foreach (VolumeSnapshot v in _unresolvedVolumesBuffer)
        {
            StorageRowViewModel volumeRow = FindOrCreateStorageRow(_desiredStorageKeysBuffer[rowIndex], out int existingVolumeIndex);
            ApplyVolumeRow(volumeRow, v, StorageRowKind.Volume);
            volumeRow.SetTreePosition(isInDiskGroup: false, isLastInGroup: false);
            PlaceStorageRow(volumeRow, existingVolumeIndex, rowIndex);
            rowIndex++;
        }

        foreach (VolumeSnapshot v in _networkVolumesBuffer)
        {
            StorageRowViewModel networkRow = FindOrCreateStorageRow(_desiredStorageKeysBuffer[rowIndex], out int existingNetworkIndex);
            ApplyVolumeRow(networkRow, v, StorageRowKind.Network);
            networkRow.SetTreePosition(isInDiskGroup: false, isLastInGroup: false);
            PlaceStorageRow(networkRow, existingNetworkIndex, rowIndex);
            rowIndex++;
        }

        // セクション見出しの集約警告レベル: 全行（ディスク見出し・ボリューム・ネットワーク）の最大。
        // 各行の AlertLevel は上の更新ループで Rows に反映済みなので、ここでまとめて読む。
        AlertLevel storageAlertLevel = AlertLevel.None;
        for (int i = 0; i < Rows.Count; i++)
        {
            storageAlertLevel = MaxLevel(storageAlertLevel, Rows[i].AlertLevel);
        }

        AlertLevel = storageAlertLevel;
    }

    /// <summary>ストレージ見出しのパルスを抑止するか（B-29）。見出しのレベルを出している計測（ディスク温度、Busy、
    /// ボリューム容量）のすべてが、取得不能・その復帰の最初の更新・Busy 継続警告の解除待ちのいずれかなら true。
    /// 別の計測が取得不能でも、正常な計測が最高レベルを出していればパルスする。添字で走査し、確保しない。</summary>
    private bool ComputePulseSuppressed(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
    {
        bool diskUnavailable = IsUnavailable(MetricSources.Disk);
        bool volumesUnavailable = IsUnavailable(MetricSources.Volumes);
        if (IsUnavailable(MetricSources.Thermal)) thermal = ThermalSnapshot.Empty;

        AlertLevel temperatureLevel = AlertLevel.None;
        AlertLevel busyLevel = AlertLevel.None;
        AlertLevel holdingLevel = AlertLevel.None;
        AlertLevel volumeLevel = AlertLevel.None;
        int knownTemperatures = 0;
        if (!diskUnavailable)
        {
            IReadOnlyList<DiskDeviceSnapshot> devices = disk.Devices;
            for (int i = 0; i < devices.Count; i++)
            {
                DiskDeviceSnapshot d = devices[i];
                double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
                if (temperature is not null) knownTemperatures++;
                temperatureLevel = MaxLevel(temperatureLevel, AlertEvaluator.DiskTemperature(Context.Thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, Context.Thresholds.ForDisk(d.BusType, d.IsSsd)));
                if (IsBusyAlertHolding(d))
                {
                    holdingLevel = MaxLevel(holdingLevel, d.BusyAlertLevel);
                }
                else
                {
                    busyLevel = MaxLevel(busyLevel, d.BusyAlertLevel);
                }
            }
        }

        if (!volumesUnavailable)
        {
            for (int i = 0; i < volumes.Count; i++)
            {
                VolumeSnapshot v = volumes[i];
                if (v.Kind == VolumeKind.Network)
                {
                    if (!v.IsAuthFailed) volumeLevel = MaxLevel(volumeLevel, AlertEvaluator.NetworkDriveDisconnected(v.IsReady));
                }
                else if (v.IsReady && v.TotalBytes > 0)
                {
                    volumeLevel = MaxLevel(volumeLevel, AlertEvaluator.DriveCapacity(Context.Thresholds, v.UsedPercent, v.FreeBytes));
                }
            }
        }

        // 温度は、取得不能・復帰に加え、温度の取れるディスクが増えた（個別の欠測からの復帰）更新も抑止する。
        bool temperatureSuppressed = NextPulseSuppressed(diskUnavailable || IsUnavailable(MetricSources.Thermal), ref _storageTempWasUnavailable);
        temperatureSuppressed |= knownTemperatures > _storageKnownTemperatureCount;
        _storageKnownTemperatureCount = knownTemperatures;
        bool busySuppressed = NextPulseSuppressed(diskUnavailable, ref _storageBusyWasUnavailable);
        bool volumeSuppressed = NextPulseSuppressed(volumesUnavailable, ref _storageVolumesWasUnavailable);

        AlertLevel level = MaxLevel(MaxLevel(temperatureLevel, busyLevel), MaxLevel(holdingLevel, volumeLevel));
        return level != AlertLevel.None
            && (temperatureLevel < level || temperatureSuppressed)
            && (busyLevel < level || busySuppressed)
            && (volumeLevel < level || volumeSuppressed);
    }

    /// <summary>
    /// 物理ディスクにボリュームがあるか。ボリューム側の物理ディスク番号（<paramref name="childVolumes"/>）で見つかればあり。
    /// 番号が取れなかったボリューム（<see cref="_unresolvedVolumesBuffer"/>）は、ディスク側の割り当て
    /// （<see cref="DiskDeviceSnapshot.Volumes"/>）に同じドライブ文字があるときだけ、そのディスクのものとして数える。
    /// ディスク側の割り当ては古いことがあるので、いまのボリューム一覧にない文字は根拠にしない。
    /// </summary>
    private bool HasVolumes(DiskDeviceSnapshot d, List<VolumeSnapshot>? childVolumes)
    {
        if (childVolumes is not null && childVolumes.Count > 0)
        {
            return true;
        }

        for (int i = 0; i < d.Volumes.Count; i++)
        {
            if (FindUnresolvedVolume(d.Volumes[i].DriveLetter))
            {
                return true;
            }
        }

        return false;
    }

    private bool FindUnresolvedVolume(string driveLetter)
    {
        for (int i = 0; i < _unresolvedVolumesBuffer.Count; i++)
        {
            if (string.Equals(_unresolvedVolumesBuffer[i].DriveLetter, driveLetter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// どのディスクのものか分からないローカルのボリューム（物理ディスク番号が null の固定ディスク、またはメディアのある
    /// リムーバブルで、どのディスクの割り当てにも載っていないもの）があるか。あれば取得失敗を「ボリュームがない」と
    /// 扱わないよう、どのディスクも隠さない。番号は分かるがディスク一覧にまだ無いボリューム、光学ドライブ、
    /// メディアのないカードリーダーは対応付けが無くて普通なので数えない。
    /// </summary>
    private bool HasUnclaimedLocalVolume(List<DiskDeviceSnapshot> devices)
    {
        for (int i = 0; i < _unresolvedVolumesBuffer.Count; i++)
        {
            VolumeSnapshot v = _unresolvedVolumesBuffer[i];
            if (v.PhysicalDriveNumber is not null || !(v.Kind == VolumeKind.Fixed || (v.Kind == VolumeKind.Removable && v.IsReady)))
            {
                continue;
            }

            bool claimed = false;
            for (int j = 0; j < devices.Count && !claimed; j++)
            {
                IReadOnlyList<LogicalVolumeSnapshot> mapped = devices[j].Volumes;
                for (int k = 0; k < mapped.Count; k++)
                {
                    if (string.Equals(mapped[k].DriveLetter, v.DriveLetter, StringComparison.OrdinalIgnoreCase))
                    {
                        claimed = true;
                        break;
                    }
                }
            }

            if (!claimed)
            {
                return true;
            }
        }

        return false;
    }

    private AlertLevel EvaluateAlertLevel(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
    {
        AlertLevel level = AlertLevel.None;
        IReadOnlyList<DiskDeviceSnapshot> devices = disk.Devices;
        for (int i = 0; i < devices.Count; i++)
        {
            DiskDeviceSnapshot d = devices[i];
            if (IsUnavailable(MetricSources.Disk)) continue;
            double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
            level = MaxLevel(level, AlertEvaluator.DiskTemperature(Context.Thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, Context.Thresholds.ForDisk(d.BusType, d.IsSsd)));
            level = MaxLevel(level, d.BusyAlertLevel);
            if (level == AlertLevel.Critical)
            {
                return AlertLevel.Critical;
            }
        }

        for (int i = 0; i < volumes.Count; i++)
        {
            VolumeSnapshot v = volumes[i];
            if (v.Kind == VolumeKind.Network)
            {
                if (IsUnavailable(MetricSources.Volumes)) continue;
                if (!v.IsAuthFailed) level = MaxLevel(level, AlertEvaluator.NetworkDriveDisconnected(v.IsReady));
            }
            else if (v.IsReady && v.TotalBytes > 0)
            {
                if (IsUnavailable(MetricSources.Volumes)) continue;
                level = MaxLevel(level, AlertEvaluator.DriveCapacity(Context.Thresholds, v.UsedPercent, v.FreeBytes));
            }

            if (level == AlertLevel.Critical)
            {
                return AlertLevel.Critical;
            }
        }

        return level;
    }

    /// <summary>物理ディスク見出し行のキー（例 "#3"）を組み立てる。</summary>
    private static string BuildDiskRowKey(int physicalDriveNumber) =>
        TextInterner.Format(CultureInfo.InvariantCulture, $"#{physicalDriveNumber}");

    /// <summary>物理ディスク見出し行1件分の値を計算し、既存の行インスタンスへ直接反映する。</summary>
    private void ApplyDiskRow(StorageRowViewModel row, DiskDeviceSnapshot d, ThermalSnapshot thermal)
    {
        if (IsUnavailable(MetricSources.Disk)) { row.MarkDiskUnavailable(); return; }
        string modelText = string.IsNullOrWhiteSpace(d.Model)
            ? TextInterner.Format(CultureInfo.CurrentCulture, $"Disk {d.PhysicalDriveNumber}")
            : d.Model;
        string busTypeText = string.IsNullOrEmpty(d.BusType) ? "" : TextInterner.Concat(d.BusType, d.IsSsd ? " SSD" : " HDD");
        string readText = ShortRate(d.ReadBytesPerSec);
        string writeText = ShortRate(d.WriteBytesPerSec);
        string busyPercentText = ByteFormatter.Percent(d.BusyPercent);
        double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
        string temperatureText = ByteFormatter.Temperature(temperature);
        double writeBytesPerSec = d.WriteBytesPerSec;
        AlertLevel temperatureAlertLevel = AlertEvaluator.DiskTemperature(Context.Thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, Context.Thresholds.ForDisk(d.BusType, d.IsSsd));
        AlertLevel busyAlertLevel = d.BusyAlertLevel;
        // 行の総合レベル（左端マーカー）は温度と Busy の高い方。Busy と温度のバッジはそれぞれのレベルだけを見る。
        AlertLevel alertLevel = MaxLevel(temperatureAlertLevel, busyAlertLevel);
        bool isBusyAlertHolding = IsBusyAlertHolding(d);
        // ツールチップは表示に使う値が変わったときだけ組み直す（解除待ちで値が止まっている間は毎秒作らない）。
        string tooltipText = row.UpdateDiskTooltipInputs(
            d.Model, d.PhysicalDriveNumber, d.CapacityBytes, busyPercentText, busyAlertLevel != AlertLevel.None, isBusyAlertHolding)
            ? BuildDiskTooltip(d, busyPercentText, isBusyAlertHolding)
            : row.TooltipText;

        row.UpdateAsDisk(
            modelText, busTypeText, readText, writeText, busyPercentText, temperatureText, writeBytesPerSec, tooltipText,
            alertLevel, busyAlertLevel, temperatureAlertLevel, isBusyAlertHolding, temperature is not null);
    }

    /// <summary>Busy 継続警告は発報中だが、現在の Busy% が発報閾値（注意の Busy%。既定は 95%。媒体ごとに設定できる）を下回り、解除待ち
    /// （解除の継続時間のヒステリシスで保持中）であるか。
    /// 「警告色なのに数字は 0%」と読めてしまうのを避けるため、表示を実線と破線で分けるのに使う。</summary>
    internal bool IsBusyAlertHolding(DiskDeviceSnapshot d) =>
        d.BusyAlertLevel != AlertLevel.None && d.BusyPercent < Context.Thresholds.ForDisk(d.BusType, d.IsSsd).BusyCautionPercent;

    /// <summary>ボリューム行/ネットワーク行1件分の値を計算し、既存の行インスタンスへ直接反映する。列構成は共通なので
    /// <paramref name="kind"/>（Volume / Network）だけで振る舞いを切り替える。
    /// 警告判定もここで振り分ける: ローカルのボリューム行は空き容量（<see cref="AlertEvaluator.DriveCapacity"/>）、
    /// ネットワーク行は切断（<see cref="AlertEvaluator.NetworkDriveDisconnected"/>）。ローカルドライブは
    /// 空のカードリーダー等で IsReady=false になり得るため NetworkDriveDisconnected の対象にはしない
    /// （<see cref="AlertEvaluator.NetworkDriveDisconnected"/> のドキュメント参照）。</summary>
    private void ApplyVolumeRow(StorageRowViewModel row, VolumeSnapshot v, StorageRowKind kind)
    {
        if (IsUnavailable(MetricSources.Volumes)) { row.MarkVolumeUnavailable(kind, v.IsReady && v.TotalBytes > 0); return; }
        string driveLetterText = v.DriveLetter;
        string labelText = kind == StorageRowKind.Network
            ? (v.NetworkPath ?? "")
            : (string.IsNullOrWhiteSpace(v.Label) ? "" : v.Label!);
        bool isReady = v.IsReady;
        bool hasCapacity = v.IsReady && v.TotalBytes > 0;
        string usagePercentText = v.IsReady ? ByteFormatter.Percent(v.UsedPercent) : "—";
        double usedPercent = v.UsedPercent;
        string capacityText = hasCapacity ? ByteFormatter.BytesPair(v.UsedBytes, v.TotalBytes) : "—";
        string tooltipText = BuildVolumeTooltip(v);
        AlertLevel alertLevel = kind == StorageRowKind.Network
            ? (v.IsAuthFailed ? AlertLevel.None : AlertEvaluator.NetworkDriveDisconnected(v.IsReady))
            : (hasCapacity ? AlertEvaluator.DriveCapacity(Context.Thresholds, usedPercent, v.FreeBytes) : AlertLevel.None);

        row.UpdateAsVolume(
            kind, driveLetterText, labelText, isReady, hasCapacity, usedPercent, usagePercentText, capacityText, tooltipText, alertLevel);
    }

    /// <summary><paramref name="key"/> に一致する行を <see cref="Rows"/> から探して返す（無ければ
    /// 生成するが、まだコレクションへは挿入しない）。<paramref name="existingIndex"/> には見つかった位置、
    /// 新規生成した場合は -1 を返す。プロセス一覧 と同様、行の更新はコレクションへ挿入する
    /// 前に済ませたいので、探索/生成と配置（<see cref="PlaceStorageRow"/>）を分けている。</summary>
    private StorageRowViewModel FindOrCreateStorageRow(string key, out int existingIndex)
    {
        for (int j = 0; j < Rows.Count; j++)
        {
            if (Rows[j].Key == key)
            {
                existingIndex = j;
                return Rows[j];
            }
        }

        existingIndex = -1;
        return new StorageRowViewModel(key);
    }

    /// <summary><paramref name="row"/> を <see cref="Rows"/> 内の <paramref name="desiredIndex"/> の
    /// 位置へ配置する。<paramref name="existingIndex"/> が -1（新規行）なら挿入し、既存行なら必要な場合のみ
    /// 移動する。呼び出し側は先に <c>ApplyDiskRow</c>/<c>ApplyVolumeRow</c> で値を反映してから呼ぶこと
    /// （プロセス一覧 と同じ順序）。</summary>
    private void PlaceStorageRow(StorageRowViewModel row, int existingIndex, int desiredIndex)
    {
        if (existingIndex < 0)
        {
            int insertIndex = Math.Min(desiredIndex, Rows.Count);
            Rows.Insert(insertIndex, row);
            return;
        }

        if (existingIndex != desiredIndex)
        {
            Rows.Move(existingIndex, desiredIndex);
        }
    }

    /// <summary>物理ディスク見出し行のツールチップ。バス種別・Busy% は行本体に表示されるが、行に出ていない情報
    /// （物理ディスク番号・総容量）と、見出しの無い Busy% 列が何の百分率かを補う。モデル名は行側が TextTrimming で
    /// 省略され得るため、確認用にフルの値をここにも残す。
    /// 呼び出し側（<see cref="ApplyDiskRow"/>）は入力が変わったときだけ呼ぶ。組み立ては
    /// <see cref="DefaultInterpolatedStringHandler"/>（プールしたバッファ）で行い、確保は結果の文字列と総容量の整形だけにする
    /// （中間の List・部分文字列・Join は作らない）。解除待ちのあり／なしは末尾のリテラルを切り替えるだけ。</summary>
    internal static string BuildDiskTooltip(DiskDeviceSnapshot device, string busyPercentText, bool isBusyAlertHolding)
    {
        var builder = new DefaultInterpolatedStringHandler(0, 0, CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(device.Model))
        {
            builder.AppendLiteral(device.Model);
            builder.AppendLiteral(" · ");
        }

        builder.AppendLiteral("物理ディスク ");
        builder.AppendFormatted(device.PhysicalDriveNumber);

        if (device.CapacityBytes > 0)
        {
            builder.AppendLiteral(" · 総容量 ");
            builder.AppendLiteral(ByteFormatter.Bytes(device.CapacityBytes));
        }

        builder.AppendLiteral(" · Busy ");
        builder.AppendLiteral(busyPercentText);

        if (device.BusyAlertLevel != AlertLevel.None)
        {
            builder.AppendLiteral(isBusyAlertHolding ? " · 高 Busy が継続（解除待ち）" : " · 高 Busy が継続");
        }

        return builder.ToStringAndClear();
    }

    /// <summary>ボリューム行/ネットワーク行のツールチップ。ファイルシステムとボリューム総容量は行本体に
    /// 出ないのでここに出す（<see cref="VolumeSnapshot.FileSystem"/> は従来どこからも参照されていなかった）。</summary>
    private static string BuildVolumeTooltip(VolumeSnapshot v)
    {
        if (!v.IsReady)
        {
            return "";
        }

        string? fileSystem = string.IsNullOrWhiteSpace(v.FileSystem) ? null : v.FileSystem;
        if (v.TotalBytes > 0)
        {
            return TextInterner.Concat(
                fileSystem, fileSystem is null ? null : SummarySeparator, "総容量 ", ByteFormatter.Bytes(v.TotalBytes), null);
        }

        return fileSystem ?? "";
    }

    /// <summary>
    /// ストレージ行専用の極短縮レート表示。視覚ノイズを減らすため単位は1文字のみ、区切り記号やスペースは付けない。
    /// 1024基数で 999 / 12M / 1.2G のように整形し、実質ゼロ（1 B/s 未満）は控えめな "·" にする。
    /// </summary>
    private static string ShortRate(double bytesPerSec)
    {
        double v = bytesPerSec;
        if (double.IsNaN(v) || double.IsInfinity(v) || v < 1.0)
        {
            return "·";
        }

        int unitIndex = 0;
        while (v >= 1024.0 && unitIndex < ShortRateUnits.Length - 1)
        {
            v /= 1024.0;
            unitIndex++;
        }

        // 小数を出すのは換算後の 10 未満だけ。それ以外は四捨五入（偶数丸め）した整数で、既定の書式で整形する。
        bool oneDecimal = unitIndex != 0 && v < 10.0;
        Span<char> buffer = stackalloc char[ShortRateBufferLength];
        if ((oneDecimal ? v : Math.Round(v)).TryFormat(buffer, out int written, oneDecimal ? "F1" : default, CultureInfo.InvariantCulture)
            && ShortRateUnits[unitIndex].AsSpan().TryCopyTo(buffer[written..]))
        {
            return TextInterner.Get(buffer[..(written + ShortRateUnits[unitIndex].Length)]);
        }

        string numberText = oneDecimal
            ? v.ToString("F1", CultureInfo.InvariantCulture)
            : Math.Round(v).ToString(CultureInfo.InvariantCulture);
        return numberText + ShortRateUnits[unitIndex];
    }}
