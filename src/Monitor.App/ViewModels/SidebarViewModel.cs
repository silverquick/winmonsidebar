using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>
/// サイドバー全体の表示状態。UI スレッドのタイマーから最新スナップショットだけを反映するため、
/// UI が一時的に詰まっても古い更新が Dispatcher キューに蓄積しない。
/// </summary>
public sealed class SidebarViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly string[] ShortRateUnits = ["", "K", "M", "G", "T"];

    private readonly MetricsHub _hub;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _clockTimer;
    private readonly AppSettings _settings;
    private readonly Action<AppSettings> _saveSettings;
    private readonly int _topProcessCount;
    private readonly AlertThresholdSet _thresholds;
    private bool _disposed;
    private MetricSources _unavailableSources;
    private bool IsUnavailable(MetricSources source) => (_unavailableSources & source) != 0;

    private const string SummarySeparator = " · ";
    private const int ShortRateBufferLength = 32;

    // スパークラインの配列は、公開中の 1 本と次に書き込む予備の 1 本を交互に使う（B-07）。履歴が満杯になった後は
    // 毎秒の配列の確保をなくす。表示（Sparkline）は公開中の配列だけを読み、予備には触れない。
    private float[]? _cpuSparklineSpare;
    private float[]? _gpuSparklineSpare;
    private float[]? _gpuTemperatureSparklineSpare;
    private float[]? _memorySparklineSpare;
    private float[]? _diskReadSparklineSpare;
    private float[]? _diskWriteSparklineSpare;
    private float[]? _networkDownSparklineSpare;
    private float[]? _networkUpSparklineSpare;

    /// <summary>履歴の現在の内容を、公開中の <paramref name="current"/> とは別の配列に写して返す。
    /// 予備が使えないとき（長さが違う・まだ無い）だけ新しい配列を作る。</summary>
    private float[] NextSparkline(MetricSeries series, float[] current, ref float[]? spare)
    {
        float[] next = _hub.History.Snapshot(series, spare);
        spare = current.Length == 0 ? null : current;
        return next;
    }

    /// <summary>要約を " · " で区切って連結する。2 番目以降が <c>null</c> のものは省く。</summary>
    private static string JoinSummary(string first, string? second, string? third) =>
        TextInterner.Concat(
            first,
            second is null ? null : SummarySeparator,
            second,
            third is null ? null : SummarySeparator,
            third);
    private DateTimeOffset _lastAppliedSnapshotTimestamp = DateTimeOffset.UnixEpoch;
    private IReadOnlyList<MemoryModuleInfo>? _lastMemoryModules;
    private IReadOnlyList<PageFileInfo>? _lastPageFiles;
    private ThermalSnapshot? _lastThermal;
    private IReadOnlyList<ProcessInfo>? _lastProcesses;

    // ApplyStorage で毎秒使い回すバッファ。Clear() してから詰め直す（CpuProvider._coreBuffer と同じ方針）。
    private readonly HashSet<int> _diskNumbersBuffer = new();
    private readonly Dictionary<int, List<VolumeSnapshot>> _volumesByDiskBuffer = new();
    private readonly List<VolumeSnapshot> _unresolvedVolumesBuffer = new();
    private readonly List<VolumeSnapshot> _networkVolumesBuffer = new();
    private readonly List<DiskDeviceSnapshot> _sortedDiskDevicesBuffer = new();
    private readonly List<string> _desiredStorageKeysBuffer = new();

    public SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings)
        : this(hub, dispatcher, settings, SettingsStore.SaveDebounced)
    {
    }

    /// <param name="saveSettings">展開状態の変更時に呼ぶ保存処理。テストではファイルへ書かない処理に差し替える。</param>
    internal SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings, Action<AppSettings> saveSettings)
    {
        _hub = hub;
        _dispatcher = dispatcher;
        _settings = settings;
        _saveSettings = saveSettings;
        _topProcessCount = Math.Max(1, settings.TopProcessCount);
        _thresholds = hub.Thresholds;

        Processes = new ObservableCollection<ProcessRowViewModel>();
        StorageRows = new ObservableCollection<StorageRowViewModel>();

        // 展開状態を設定から復元する。setter を経由すると保存を誘発するため、フィールドへ直接代入する。
        _isCpuExpanded = GetExpanded("cpu");
        _hub.SetCpuDetailSamplingEnabled(_isCpuExpanded);
        _isGpuExpanded = GetExpanded("gpu");
        _isMemoryExpanded = GetExpanded("memory");
        _isMemoryModulesExpanded = GetExpanded("memory-modules", defaultValue: false);
        _isStorageExpanded = GetExpanded("storage");
        _isNetworkExpanded = GetExpanded("network");
        _isNetworkAllExpanded = GetExpanded("network-all", defaultValue: false);
        _isThermalExpanded = GetExpanded("thermal");
        _isProcessExpanded = GetExpanded("process");
        _hub.SetProcessSamplingEnabled(_isProcessExpanded);

        _defaultProcessSummary = string.Create(CultureInfo.InvariantCulture, $"上位 {_topProcessCount} 件");
        ProcessSummary = _defaultProcessSummary;

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _clockTimer.Tick += (_, _) =>
        {
            HeaderTime = DateTime.Now.ToString("HH:mm:ss");
            ApplyLatestSnapshot();
        };
        _clockTimer.Start();
        HeaderTime = DateTime.Now.ToString("HH:mm:ss");

        if (_hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details))
        {
            Apply(latest, details);
            _lastAppliedSnapshotTimestamp = latest.Timestamp;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ProcessRowViewModel> Processes { get; }

    public ObservableCollection<StorageRowViewModel> StorageRows { get; }

    // ----- ヘッダー -----
    private string _headerTime = string.Empty;
    public string HeaderTime
    {
        get => _headerTime;
        private set => SetProperty(ref _headerTime, value);
    }

    // ----- セクション展開状態（SettingsStore へ永続化） -----
    private bool _isCpuExpanded;
    public bool IsCpuExpanded
    {
        get => _isCpuExpanded;
        set
        {
            if (_isCpuExpanded == value)
            {
                return;
            }

            SetExpanded("cpu", value, ref _isCpuExpanded);
            _hub.SetCpuDetailSamplingEnabled(value);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyCpu(latest.Cpu, latest.Thermal);
            }
        }
    }

    private bool _isGpuExpanded;
    public bool IsGpuExpanded
    {
        get => _isGpuExpanded;
        set
        {
            if (_isGpuExpanded == value)
            {
                return;
            }

            SetExpanded("gpu", value, ref _isGpuExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyGpu(latest.Gpu);
            }
        }
    }

    private bool _isMemoryExpanded;
    public bool IsMemoryExpanded
    {
        get => _isMemoryExpanded;
        set
        {
            if (_isMemoryExpanded == value)
            {
                return;
            }

            SetExpanded("memory", value, ref _isMemoryExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyMemory(latest.Memory);
                ApplyMemoryModules(latest.Memory);
                _lastMemoryModules = latest.Memory.Modules;

                PageFileRows = BuildPageFileRows(latest.Memory.PageFiles);
                _lastPageFiles = latest.Memory.PageFiles;
            }
        }
    }

    private bool _isMemoryModulesExpanded;
    public bool IsMemoryModulesExpanded
    {
        get => _isMemoryModulesExpanded;
        set
        {
            if (_isMemoryModulesExpanded == value)
            {
                return;
            }

            SetExpanded("memory-modules", value, ref _isMemoryModulesExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyMemoryModules(latest.Memory);
                _lastMemoryModules = latest.Memory.Modules;
            }
        }
    }

    private bool _isStorageExpanded;
    public bool IsStorageExpanded
    {
        get => _isStorageExpanded;
        set
        {
            if (_isStorageExpanded == value)
            {
                return;
            }

            SetExpanded("storage", value, ref _isStorageExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyStorage(latest.Disk, latest.Volumes, latest.Thermal);
            }
        }
    }

    private bool _isNetworkExpanded;
    public bool IsNetworkExpanded
    {
        get => _isNetworkExpanded;
        set
        {
            if (_isNetworkExpanded == value)
            {
                return;
            }

            SetExpanded("network", value, ref _isNetworkExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyNetwork(latest.Network, latest.NetworkAlertLevel);
            }
        }
    }

    private bool _isNetworkAllExpanded;
    public bool IsNetworkAllExpanded
    {
        get => _isNetworkAllExpanded;
        set
        {
            if (_isNetworkAllExpanded == value)
            {
                return;
            }

            SetExpanded("network-all", value, ref _isNetworkAllExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                int primaryIndex = FindPrimaryNicIndex(latest.Network.Interfaces);
                UpdateNetworkAllRows(latest.Network.Interfaces, primaryIndex);
            }
        }
    }

    private bool _isThermalExpanded;
    public bool IsThermalExpanded
    {
        get => _isThermalExpanded;
        set
        {
            if (_isThermalExpanded == value)
            {
                return;
            }

            SetExpanded("thermal", value, ref _isThermalExpanded);

            if (value && _hub.Latest is MetricsSnapshot latest)
            {
                UpdateAvailability(latest);
                ApplyThermal(latest.Thermal);
                _lastThermal = latest.Thermal;
            }
        }
    }

    private bool _isProcessExpanded;
    public bool IsProcessExpanded
    {
        get => _isProcessExpanded;
        set
        {
            if (_isProcessExpanded == value)
            {
                return;
            }

            SetExpanded("process", value, ref _isProcessExpanded);
            _hub.SetProcessSamplingEnabled(value);

            if (value)
            {
                if (_hub.Latest is MetricsSnapshot latest) UpdateAvailability(latest);
                IReadOnlyList<ProcessInfo> processes = _hub.Latest?.Processes.Processes ?? Array.Empty<ProcessInfo>();
                UpdateProcesses(processes);
                _lastProcesses = processes;
            }
        }
    }

    // ----- セクション要約（折りたたみ時表示） -----
    private string _cpuSummary = string.Empty;
    public string CpuSummary { get => _cpuSummary; private set => SetProperty(ref _cpuSummary, value); }

    private string _gpuSummary = string.Empty;
    public string GpuSummary { get => _gpuSummary; private set => SetProperty(ref _gpuSummary, value); }

    private string _memorySummary = string.Empty;
    public string MemorySummary { get => _memorySummary; private set => SetProperty(ref _memorySummary, value); }

    private string _storageSummary = string.Empty;
    public string StorageSummary { get => _storageSummary; private set => SetProperty(ref _storageSummary, value); }

    private string _memoryModulesSummary = string.Empty;
    public string MemoryModulesSummary { get => _memoryModulesSummary; private set => SetProperty(ref _memoryModulesSummary, value); }

    private string _networkAllSummary = string.Empty;
    public string NetworkAllSummary { get => _networkAllSummary; private set => SetProperty(ref _networkAllSummary, value); }

    private string _networkSummary = string.Empty;
    public string NetworkSummary { get => _networkSummary; private set => SetProperty(ref _networkSummary, value); }

    // ネットワークのリンク切断の警告（B-12）。セクション見出し用。パルスの抑止は B-29 と同じ規則（取得不能の間と復帰の最初の更新）。
    private AlertLevel _networkAlertLevel;
    public AlertLevel NetworkAlertLevel { get => _networkAlertLevel; private set => SetProperty(ref _networkAlertLevel, value); }

    private bool _networkPulseSuppressed;
    private bool _networkWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool NetworkPulseSuppressed { get => _networkPulseSuppressed; private set => SetProperty(ref _networkPulseSuppressed, value); }

    private string _thermalSummary = string.Empty;
    public string ThermalSummary { get => _thermalSummary; private set => SetProperty(ref _thermalSummary, value); }

    private string _processSummary = string.Empty;
    public string ProcessSummary { get => _processSummary; private set => SetProperty(ref _processSummary, value); }

    // プロセスの CPU 張り付きの警告（B-12）。セクション見出し用。
    private AlertLevel _processAlertLevel;
    public AlertLevel ProcessAlertLevel { get => _processAlertLevel; private set => SetProperty(ref _processAlertLevel, value); }

    private bool _processPulseSuppressed;
    private bool _processWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool ProcessPulseSuppressed { get => _processPulseSuppressed; private set => SetProperty(ref _processPulseSuppressed, value); }

    // 通常の要約（"上位 N 件"）と、警告中の要約に使っているプロセス。警告の対象が変わったときだけ文字列を作る。
    private readonly string _defaultProcessSummary;
    private int _processAlertSummaryPid = -1;
    private string? _processAlertSummaryName;

    // ----- CPU -----
    private string _cpuModelText = string.Empty;
    public string CpuModelText { get => _cpuModelText; private set => SetProperty(ref _cpuModelText, value); }

    private string _cpuUsageText = "0%";
    public string CpuUsageText { get => _cpuUsageText; private set => SetProperty(ref _cpuUsageText, value); }

    private string _cpuCurrentClockText = string.Empty;
    public string CpuCurrentClockText { get => _cpuCurrentClockText; private set => SetProperty(ref _cpuCurrentClockText, value); }

    private double _cpuGaugeValue;
    public double CpuGaugeValue { get => _cpuGaugeValue; private set => SetProperty(ref _cpuGaugeValue, value); }

    private float[] _cpuSparkline = Array.Empty<float>();
    public float[] CpuSparkline { get => _cpuSparkline; private set => SetProperty(ref _cpuSparkline, value); }

    private IReadOnlyList<double> _cpuCoreValues = Array.Empty<double>();
    public IReadOnlyList<double> CpuCoreValues { get => _cpuCoreValues; private set => SetProperty(ref _cpuCoreValues, value); }

    private string _cpuCoreCountText = string.Empty;
    public string CpuCoreCountText { get => _cpuCoreCountText; private set => SetProperty(ref _cpuCoreCountText, value); }

    private string _cpuTemperatureText = "—";
    public string CpuTemperatureText { get => _cpuTemperatureText; private set => SetProperty(ref _cpuTemperatureText, value); }

    private string _cpuPowerText = "—";
    public string CpuPowerText { get => _cpuPowerText; private set => SetProperty(ref _cpuPowerText, value); }

    // CPU 温度の警告レベル。このセクションで判定している警告はこれ1つだけなので、
    // 値用（CpuTemperatureAlertLevel）とセクション見出し用（CpuAlertLevel）は常に同じ値になる。
    private AlertLevel _cpuTemperatureAlertLevel;
    public AlertLevel CpuTemperatureAlertLevel { get => _cpuTemperatureAlertLevel; private set => SetProperty(ref _cpuTemperatureAlertLevel, value); }

    private AlertLevel _cpuAlertLevel;
    public AlertLevel CpuAlertLevel { get => _cpuAlertLevel; private set => SetProperty(ref _cpuAlertLevel, value); }

    // セクション見出しのパルスの抑止（B-29）。計測が取得不能の間と、その復帰の最初の更新は true。レベルより先に更新する。
    private bool _cpuPulseSuppressed;
    private bool _cpuWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool CpuPulseSuppressed { get => _cpuPulseSuppressed; private set => SetProperty(ref _cpuPulseSuppressed, value); }

    // ----- GPU -----
    private string _gpuAdapterNameText = string.Empty;
    public string GpuAdapterNameText { get => _gpuAdapterNameText; private set => SetProperty(ref _gpuAdapterNameText, value); }

    private string _gpuUsageText = "0%";
    public string GpuUsageText { get => _gpuUsageText; private set => SetProperty(ref _gpuUsageText, value); }

    private string _gpuCoreClockText = "—";
    public string GpuCoreClockText { get => _gpuCoreClockText; private set => SetProperty(ref _gpuCoreClockText, value); }

    private double _gpuGaugeValue;
    public double GpuGaugeValue { get => _gpuGaugeValue; private set => SetProperty(ref _gpuGaugeValue, value); }

    private float[] _gpuSparkline = Array.Empty<float>();
    public float[] GpuSparkline { get => _gpuSparkline; private set => SetProperty(ref _gpuSparkline, value); }

    private double _gpu3DValue;
    public double Gpu3DValue { get => _gpu3DValue; private set => SetProperty(ref _gpu3DValue, value); }

    private double _gpuCopyValue;
    public double GpuCopyValue { get => _gpuCopyValue; private set => SetProperty(ref _gpuCopyValue, value); }

    private double _gpuVideoValue;
    public double GpuVideoValue { get => _gpuVideoValue; private set => SetProperty(ref _gpuVideoValue, value); }

    private double _gpuComputeValue;
    public double GpuComputeValue { get => _gpuComputeValue; private set => SetProperty(ref _gpuComputeValue, value); }

    // GPU 温度・ホットスポット温度は StatRow 1 行（"温度 / HS"）に統合して表示する。
    private string _gpuTemperatureHotspotText = "—";
    public string GpuTemperatureHotspotText { get => _gpuTemperatureHotspotText; private set => SetProperty(ref _gpuTemperatureHotspotText, value); }

    private string _gpuFanText = "—";
    public string GpuFanText { get => _gpuFanText; private set => SetProperty(ref _gpuFanText, value); }

    private string _gpuPowerText = "—";
    public string GpuPowerText { get => _gpuPowerText; private set => SetProperty(ref _gpuPowerText, value); }

    private string _gpuMemoryClockText = "—";
    public string GpuMemoryClockText { get => _gpuMemoryClockText; private set => SetProperty(ref _gpuMemoryClockText, value); }

    private string _gpuVramText = string.Empty;
    public string GpuVramText { get => _gpuVramText; private set => SetProperty(ref _gpuVramText, value); }

    private double _gpuVramGaugeValue;
    public double GpuVramGaugeValue { get => _gpuVramGaugeValue; private set => SetProperty(ref _gpuVramGaugeValue, value); }

    private float[] _gpuTemperatureSparkline = Array.Empty<float>();
    public float[] GpuTemperatureSparkline { get => _gpuTemperatureSparkline; private set => SetProperty(ref _gpuTemperatureSparkline, value); }

    // GPU 温度の警告レベル。GpuTemperatureHotspotText はコア温度とホットスポット温度を1行に統合しているため、
    // 値用のレベルもコア/ホットスポットそれぞれの判定の高い方にする。このセクションで判定している警告は
    // この2つだけなので、セクション見出し用（GpuAlertLevel）も同じ値になる。
    private AlertLevel _gpuTemperatureAlertLevel;
    public AlertLevel GpuTemperatureAlertLevel { get => _gpuTemperatureAlertLevel; private set => SetProperty(ref _gpuTemperatureAlertLevel, value); }

    private AlertLevel _gpuAlertLevel;
    public AlertLevel GpuAlertLevel { get => _gpuAlertLevel; private set => SetProperty(ref _gpuAlertLevel, value); }

    private bool _gpuPulseSuppressed;
    private bool _gpuWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool GpuPulseSuppressed { get => _gpuPulseSuppressed; private set => SetProperty(ref _gpuPulseSuppressed, value); }

    // ----- メモリ -----
    private string _memoryUsageText = string.Empty;
    public string MemoryUsageText { get => _memoryUsageText; private set => SetProperty(ref _memoryUsageText, value); }

    private string _memoryUsagePercentText = string.Empty;
    public string MemoryUsagePercentText { get => _memoryUsagePercentText; private set => SetProperty(ref _memoryUsagePercentText, value); }

    private double _memoryGaugeValue;
    public double MemoryGaugeValue { get => _memoryGaugeValue; private set => SetProperty(ref _memoryGaugeValue, value); }

    private float[] _memorySparkline = Array.Empty<float>();
    public float[] MemorySparkline { get => _memorySparkline; private set => SetProperty(ref _memorySparkline, value); }

    // 積み上げバー: [使用中, 変更済み, スタンバイ, 空き]。圧縮済みは使用中セグメントへの重ね塗り (MemoryCompressedBytes) として渡す。
    private IReadOnlyList<double> _memoryStackedValues = Array.Empty<double>();
    public IReadOnlyList<double> MemoryStackedValues { get => _memoryStackedValues; private set => SetProperty(ref _memoryStackedValues, value); }

    private double _memoryCompressedBytes;
    public double MemoryCompressedBytes { get => _memoryCompressedBytes; private set => SetProperty(ref _memoryCompressedBytes, value); }

    private string _memoryCachedText = "—";
    public string MemoryCachedText { get => _memoryCachedText; private set => SetProperty(ref _memoryCachedText, value); }

    private string _memoryStandbyText = "—";
    public string MemoryStandbyText { get => _memoryStandbyText; private set => SetProperty(ref _memoryStandbyText, value); }

    private string _memoryModifiedText = "—";
    public string MemoryModifiedText { get => _memoryModifiedText; private set => SetProperty(ref _memoryModifiedText, value); }

    private string _memoryFreeText = "—";
    public string MemoryFreeText { get => _memoryFreeText; private set => SetProperty(ref _memoryFreeText, value); }

    private string _memoryCompressedText = "—";
    public string MemoryCompressedText { get => _memoryCompressedText; private set => SetProperty(ref _memoryCompressedText, value); }

    // ページプール・非ページプールは「プール」行に結合して1項目にする（レイアウト圧縮）。
    // 内訳の2値は単位を共有して整形するため ByteFormatter.BytesPair を使う。
    private string _memoryPoolText = "—";
    public string MemoryPoolText { get => _memoryPoolText; private set => SetProperty(ref _memoryPoolText, value); }

    private string _memorySystemCacheText = "—";
    public string MemorySystemCacheText { get => _memorySystemCacheText; private set => SetProperty(ref _memorySystemCacheText, value); }

    private string _memoryCommitText = string.Empty;
    public string MemoryCommitText { get => _memoryCommitText; private set => SetProperty(ref _memoryCommitText, value); }

    // メモリコミットの警告レベル。このセクションで判定している警告はこれ1つだけなので、
    // 値用（MemoryCommitAlertLevel）とセクション見出し用（MemoryAlertLevel）は常に同じ値になる。
    private AlertLevel _memoryCommitAlertLevel;
    public AlertLevel MemoryCommitAlertLevel { get => _memoryCommitAlertLevel; private set => SetProperty(ref _memoryCommitAlertLevel, value); }

    private AlertLevel _memoryAlertLevel;
    public AlertLevel MemoryAlertLevel { get => _memoryAlertLevel; private set => SetProperty(ref _memoryAlertLevel, value); }

    private bool _memoryPulseSuppressed;
    private bool _memoryWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool MemoryPulseSuppressed { get => _memoryPulseSuppressed; private set => SetProperty(ref _memoryPulseSuppressed, value); }

    // コミットピークは専用行を持たず、「コミット」行の ToolTip に内訳として表示する
    // （情報は削らず、UI 上の占有面積だけ減らす）。
    private string _memoryCommitTooltipText = string.Empty;
    public string MemoryCommitTooltipText { get => _memoryCommitTooltipText; private set => SetProperty(ref _memoryCommitTooltipText, value); }

    private string _memoryHandlesLine = string.Empty;
    public string MemoryHandlesLine { get => _memoryHandlesLine; private set => SetProperty(ref _memoryHandlesLine, value); }

    private bool _memoryHasHardwareReserved;
    public bool MemoryHasHardwareReserved { get => _memoryHasHardwareReserved; private set => SetProperty(ref _memoryHasHardwareReserved, value); }

    private string _memoryHardwareReservedText = string.Empty;
    public string MemoryHardwareReservedText { get => _memoryHardwareReservedText; private set => SetProperty(ref _memoryHardwareReservedText, value); }

    private string _memorySlotSummaryText = "—";
    public string MemorySlotSummaryText { get => _memorySlotSummaryText; private set => SetProperty(ref _memorySlotSummaryText, value); }

    private IReadOnlyList<MemoryModuleRowViewModel> _memoryModules = Array.Empty<MemoryModuleRowViewModel>();
    public IReadOnlyList<MemoryModuleRowViewModel> MemoryModules { get => _memoryModules; private set => SetProperty(ref _memoryModules, value); }

    private IReadOnlyList<PageFileRowViewModel> _pageFileRows = Array.Empty<PageFileRowViewModel>();
    public IReadOnlyList<PageFileRowViewModel> PageFileRows { get => _pageFileRows; private set => SetProperty(ref _pageFileRows, value); }

    // ----- ストレージ -----
    // 読み込みと書き込みは 1 つのグラフに 2 色で重ねて描いているので、値も系列ごとに分けて持ち、
    // XAML 側でグラフの線と同じ色を付けて凡例を兼ねさせる。
    private string _diskReadLineText = string.Empty;
    public string DiskReadLineText { get => _diskReadLineText; private set => SetProperty(ref _diskReadLineText, value); }

    private string _diskWriteLineText = string.Empty;
    public string DiskWriteLineText { get => _diskWriteLineText; private set => SetProperty(ref _diskWriteLineText, value); }

    private float[] _diskReadSparkline = Array.Empty<float>();
    public float[] DiskReadSparkline { get => _diskReadSparkline; private set => SetProperty(ref _diskReadSparkline, value); }

    private float[] _diskWriteSparkline = Array.Empty<float>();
    public float[] DiskWriteSparkline { get => _diskWriteSparkline; private set => SetProperty(ref _diskWriteSparkline, value); }

    // ストレージセクション見出しの集約警告レベル。全 StorageRows（ディスク見出し行・ボリューム行・
    // ネットワーク行）が持つ AlertLevel の最大値（ApplyStorage で StorageRows 更新後に集計する）。
    private AlertLevel _storageAlertLevel;

    /// <summary>
    /// 全ての物理ディスクの見出し行を表示するか（<see cref="AppSettings.ShowAllDisks"/>）。false のときは、
    /// ドライブ文字を持つボリュームが 1 つもない物理ディスクの見出し行を隠す。隠したディスクの警告は
    /// 引き続き評価し、<see cref="StorageAlertLevel"/> に反映する。変更すると保存し、最新のスナップショットで行を作り直す。
    /// </summary>
    public bool ShowAllDisks
    {
        get => _settings.ShowAllDisks;
        set
        {
            if (_settings.ShowAllDisks == value)
            {
                return;
            }

            _settings.ShowAllDisks = value;
            PropertyChanged?.Invoke(this, GetPropertyChangedEventArgs(nameof(ShowAllDisks)));
            _saveSettings(_settings);
            // 行の一覧と警告・パルス・スパークラインには触れない。各ディスク行の表示だけを計算し直す。
            for (int i = 0; i < StorageRows.Count; i++)
            {
                StorageRows[i].UpdateFilter(StorageRows[i].IsHideCandidate, value);
            }
        }
    }

    public AlertLevel StorageAlertLevel { get => _storageAlertLevel; private set => SetProperty(ref _storageAlertLevel, value); }

    // 取得不能からの復帰の更新に加え、見出しのレベルの原因が Busy 継続警告の解除待ちだけのときも true。
    private bool _storagePulseSuppressed;
    // ストレージ見出しは、原因の計測ごとに取得不能と復帰を覚える（別の計測の取得不能で、正常な計測の発報を抑止しない）。
    private bool _storageTempWasUnavailable = true;
    private bool _storageBusyWasUnavailable = true;
    private bool _storageVolumesWasUnavailable = true;
    private int _storageKnownTemperatureCount;
    public bool StoragePulseSuppressed { get => _storagePulseSuppressed; private set => SetProperty(ref _storagePulseSuppressed, value); }

    // ----- ネットワーク -----
    private string _networkNicName = string.Empty;
    public string NetworkNicName { get => _networkNicName; private set => SetProperty(ref _networkNicName, value); }

    private string _networkDownText = string.Empty;
    public string NetworkDownText { get => _networkDownText; private set => SetProperty(ref _networkDownText, value); }

    private string _networkUpText = string.Empty;
    public string NetworkUpText { get => _networkUpText; private set => SetProperty(ref _networkUpText, value); }

    private float[] _networkDownSparkline = Array.Empty<float>();
    public float[] NetworkDownSparkline { get => _networkDownSparkline; private set => SetProperty(ref _networkDownSparkline, value); }

    private float[] _networkUpSparkline = Array.Empty<float>();
    public float[] NetworkUpSparkline { get => _networkUpSparkline; private set => SetProperty(ref _networkUpSparkline, value); }

    /// <summary>主表示 NIC（受信+送信が最大）を除いた残りの NIC 一覧。仮想 NIC が多い環境向けの折りたたみ表示用。</summary>
    private readonly ObservableCollection<NetworkInterfaceRowViewModel> _networkAllRows = new();
    public IReadOnlyList<NetworkInterfaceRowViewModel> NetworkAllRows => _networkAllRows;

    // ----- 温度・ファン -----
    private bool _isThermalElevated;
    public bool IsThermalElevated { get => _isThermalElevated; private set => SetProperty(ref _isThermalElevated, value); }

    private bool _isThermalDataAvailable;
    public bool IsThermalDataAvailable { get => _isThermalDataAvailable; private set => SetProperty(ref _isThermalDataAvailable, value); }

    private string _thermalCpuPackageText = "—";
    public string ThermalCpuPackageText { get => _thermalCpuPackageText; private set => SetProperty(ref _thermalCpuPackageText, value); }

    private string _thermalCpuPowerText = "—";
    public string ThermalCpuPowerText { get => _thermalCpuPowerText; private set => SetProperty(ref _thermalCpuPowerText, value); }

    private string _thermalMotherboardText = "—";
    public string ThermalMotherboardText { get => _thermalMotherboardText; private set => SetProperty(ref _thermalMotherboardText, value); }

    private string _thermalVrmText = "—";
    public string ThermalVrmText { get => _thermalVrmText; private set => SetProperty(ref _thermalVrmText, value); }

    private IReadOnlyList<SensorRowViewModel> _thermalCoreTemperatures = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> ThermalCoreTemperatures { get => _thermalCoreTemperatures; private set => SetProperty(ref _thermalCoreTemperatures, value); }

    private IReadOnlyList<SensorRowViewModel> _thermalOtherTemperatures = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> ThermalOtherTemperatures { get => _thermalOtherTemperatures; private set => SetProperty(ref _thermalOtherTemperatures, value); }

    private IReadOnlyList<SensorRowViewModel> _thermalFans = Array.Empty<SensorRowViewModel>();
    public IReadOnlyList<SensorRowViewModel> ThermalFans { get => _thermalFans; private set => SetProperty(ref _thermalFans, value); }

    // 冷却異常の警告レベル。このセクションには専用の値テキストが無く、セクション見出しにのみ反映する。
    private AlertLevel _thermalAlertLevel;
    public AlertLevel ThermalAlertLevel { get => _thermalAlertLevel; private set => SetProperty(ref _thermalAlertLevel, value); }

    private bool _thermalPulseSuppressed;
    private bool _thermalWasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    public bool ThermalPulseSuppressed { get => _thermalPulseSuppressed; private set => SetProperty(ref _thermalPulseSuppressed, value); }

    /// <summary>取得不能の間と、その復帰の最初の更新では、レベルが戻っても発報としてパルスしない。</summary>
    private static bool NextPulseSuppressed(bool unavailable, ref bool wasUnavailable)
    {
        bool suppressed = unavailable || wasUnavailable;
        wasUnavailable = unavailable;
        return suppressed;
    }

    internal void ApplyLatestSnapshot()
    {
        if (_hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details) && latest.Timestamp != _lastAppliedSnapshotTimestamp)
        {
            Apply(latest, details);
            _lastAppliedSnapshotTimestamp = latest.Timestamp;
        }
    }

    private void UpdateAvailability(MetricsSnapshot s)
    {
        MetricSources changed = _unavailableSources ^ s.UnavailableSources;
        _unavailableSources = s.UnavailableSources;
        if ((changed & MetricSources.Memory) != 0) { _lastMemoryModules = null; _lastPageFiles = null; }
        if ((changed & MetricSources.Thermal) != 0) _lastThermal = null;
        if ((changed & MetricSources.Processes) != 0) _lastProcesses = null;
        if ((changed & MetricSources.Processes) != 0)
        {
            ProcessSummary = IsUnavailable(MetricSources.Processes) ? "—" : _defaultProcessSummary;
            _processAlertSummaryPid = -1;
            _processAlertSummaryName = null;
        }
    }

    private void Apply(MetricsSnapshot s, AlertDetails details)
    {
        UpdateAvailability(s);
        ApplyCpu(s.Cpu, s.Thermal);
        ApplyGpu(s.Gpu);
        ApplyMemory(s.Memory);
        ApplyStorage(s.Disk, s.Volumes, s.Thermal);
        ApplyNetwork(s.Network, s.NetworkAlertLevel);
        ApplyProcessAlert(s.ProcessAlertLevel, details.Process);

        // モジュール、ページファイル、温度、プロセスは低頻度プロバイダが返す同じリスト/インスタンスを
        // fast tick にそのまま載せている。参照が変わった時だけ行 VM を作り直す。
        if (!ReferenceEquals(s.Memory.Modules, _lastMemoryModules))
        {
            ApplyMemoryModules(s.Memory);
            _lastMemoryModules = s.Memory.Modules;
        }

        if (IsMemoryExpanded && !ReferenceEquals(s.Memory.PageFiles, _lastPageFiles))
        {
            PageFileRows = BuildPageFileRows(s.Memory.PageFiles);
            _lastPageFiles = s.Memory.PageFiles;
        }

        if (!ReferenceEquals(s.Thermal, _lastThermal))
        {
            ApplyThermal(s.Thermal);
            _lastThermal = s.Thermal;
        }

        if (IsProcessExpanded && !ReferenceEquals(s.Processes.Processes, _lastProcesses))
        {
            UpdateProcesses(s.Processes.Processes);
            _lastProcesses = s.Processes.Processes;
        }
    }

    private void ApplyCpu(CpuSnapshot cpu, ThermalSnapshot thermal)
    {
        if (IsUnavailable(MetricSources.Cpu))
        {
            CpuPulseSuppressed = NextPulseSuppressed(true, ref _cpuWasUnavailable);
            CpuSummary = CpuModelText = CpuUsageText = CpuCurrentClockText = CpuCoreCountText = CpuTemperatureText = CpuPowerText = "—";
            CpuGaugeValue = double.NaN; CpuCoreValues = Array.Empty<double>(); CpuSparkline = Array.Empty<float>();
            CpuTemperatureAlertLevel = CpuAlertLevel = AlertLevel.None;
            return;
        }

        if (IsUnavailable(MetricSources.Thermal)) thermal = ThermalSnapshot.Empty;
        double effectiveClock = cpu.CurrentClockMhz > 0 ? cpu.CurrentClockMhz : cpu.BaseClockMhz;

        // CpuSnapshot.PackageTemperatureC/PackagePowerWatts は CpuProvider の範囲外で常に null。
        // 実体は ThermalSnapshot（LibreHardwareMonitor、管理者時のみ）から合成する。
        double? packageTemp = cpu.PackageTemperatureC ?? thermal.CpuPackageTemperatureC;

        // 温度が取れない間（Thermal の取得不能を含む）と、その復帰の最初の更新は発報としない（レベルより先に更新する）。
        CpuPulseSuppressed = NextPulseSuppressed(packageTemp is null, ref _cpuWasUnavailable);

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        CpuTemperatureAlertLevel = AlertEvaluator.CpuTemperature(_thresholds, packageTemp);
        CpuAlertLevel = CpuTemperatureAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        CpuSummary = JoinSummary(
            ByteFormatter.Percent(cpu.TotalUsagePercent),
            effectiveClock > 0 ? ByteFormatter.Clock(effectiveClock) : null,
            packageTemp is double summaryTemp ? ByteFormatter.Temperature(summaryTemp) : null);

        if (!IsCpuExpanded)
        {
            return;
        }

        CpuModelText = string.IsNullOrWhiteSpace(cpu.ModelName) ? "CPU" : cpu.ModelName;
        CpuUsageText = ByteFormatter.Percent(cpu.TotalUsagePercent);
        CpuGaugeValue = cpu.TotalUsagePercent;
        CpuCoreValues = cpu.PerCoreUsagePercent;
        CpuSparkline = NextSparkline(MetricSeries.CpuTotal, _cpuSparkline, ref _cpuSparklineSpare);

        CpuCurrentClockText = effectiveClock > 0 ? ByteFormatter.Clock(effectiveClock) : "—";

        CpuCoreCountText = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"{cpu.PhysicalCoreCount}C / {cpu.LogicalCoreCount}T · ベース {ByteFormatter.Clock(cpu.BaseClockMhz)}");

        double? packagePower = cpu.PackagePowerWatts ?? thermal.CpuPackagePowerWatts;
        CpuTemperatureText = ByteFormatter.Temperature(packageTemp);
        CpuPowerText = ByteFormatter.Watts(packagePower);
    }

    private void ApplyGpu(GpuSnapshot gpu)
    {
        if (IsUnavailable(MetricSources.Gpu))
        {
            GpuPulseSuppressed = NextPulseSuppressed(true, ref _gpuWasUnavailable);
            GpuSummary = GpuAdapterNameText = GpuUsageText = GpuCoreClockText = GpuTemperatureHotspotText = GpuFanText = GpuPowerText = GpuMemoryClockText = GpuVramText = "—";
            GpuGaugeValue = Gpu3DValue = GpuCopyValue = GpuVideoValue = GpuComputeValue = GpuVramGaugeValue = double.NaN;
            GpuSparkline = GpuTemperatureSparkline = Array.Empty<float>(); GpuTemperatureAlertLevel = GpuAlertLevel = AlertLevel.None;
            return;
        }

        GpuAdapterSnapshot adapter = gpu.Adapters.Count > 0 ? gpu.Adapters[0] : GpuAdapterSnapshot.Empty;

        GpuPulseSuppressed = NextPulseSuppressed(adapter.TemperatureC is null && adapter.HotspotTemperatureC is null, ref _gpuWasUnavailable);

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        AlertLevel gpuCoreLevel = AlertEvaluator.GpuCoreTemperature(_thresholds, adapter.TemperatureC);
        AlertLevel gpuHotspotLevel = AlertEvaluator.GpuHotspotTemperature(_thresholds, adapter.HotspotTemperatureC);
        GpuTemperatureAlertLevel = MaxLevel(gpuCoreLevel, gpuHotspotLevel);
        GpuAlertLevel = GpuTemperatureAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        GpuSummary = JoinSummary(
            ByteFormatter.Percent(gpu.TotalUsagePercent),
            adapter.TemperatureC is double summaryTemp ? ByteFormatter.Temperature(summaryTemp) : null,
            adapter.PowerWatts is double summaryPower ? ByteFormatter.WholeWatts(summaryPower) : null);

        if (!IsGpuExpanded)
        {
            return;
        }

        GpuAdapterNameText = string.IsNullOrWhiteSpace(adapter.Name) ? "GPU" : adapter.Name;
        GpuUsageText = ByteFormatter.Percent(gpu.TotalUsagePercent);
        GpuCoreClockText = FormatClockOrDash(adapter.CoreClockMhz);
        GpuGaugeValue = gpu.TotalUsagePercent;
        GpuSparkline = NextSparkline(MetricSeries.GpuTotal, _gpuSparkline, ref _gpuSparklineSpare);
        Gpu3DValue = adapter.Engine3DPercent;
        GpuCopyValue = adapter.EngineCopyPercent;
        GpuVideoValue = adapter.EngineVideoPercent;
        GpuComputeValue = adapter.EngineComputePercent;

        GpuTemperatureHotspotText = FormatTemperaturePair(adapter.TemperatureC, adapter.HotspotTemperatureC);
        GpuFanText = FormatFan(adapter.FanPercent, adapter.FanRpm);
        GpuPowerText = FormatPower(adapter.PowerWatts, adapter.PowerLimitWatts);
        GpuMemoryClockText = FormatClockOrDash(adapter.MemoryClockMhz);

        GpuVramText = TextInterner.Concat(
            ByteFormatter.Bytes(adapter.DedicatedUsedBytes), " / ", ByteFormatter.Bytes(adapter.DedicatedTotalBytes));
        GpuVramGaugeValue = adapter.DedicatedTotalBytes > 0
            ? (double)adapter.DedicatedUsedBytes / adapter.DedicatedTotalBytes * 100.0
            : 0.0;

        GpuTemperatureSparkline = NextSparkline(MetricSeries.GpuTemperature, _gpuTemperatureSparkline, ref _gpuTemperatureSparklineSpare);
    }

    private void ApplyMemory(MemorySnapshot memory)
    {
        MemoryPulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Memory), ref _memoryWasUnavailable);
        if (IsUnavailable(MetricSources.Memory))
        {
            MemorySummary = MemoryUsageText = MemoryUsagePercentText = MemoryCachedText = MemoryStandbyText = MemoryModifiedText = MemoryFreeText = MemoryCompressedText = MemoryPoolText = MemorySystemCacheText = MemoryCommitText = MemoryCommitTooltipText = MemoryHandlesLine = MemoryHardwareReservedText = "—";
            MemoryGaugeValue = double.NaN; MemoryCompressedBytes = 0; MemoryStackedValues = Array.Empty<double>(); MemorySparkline = Array.Empty<float>();
            MemoryCommitAlertLevel = MemoryAlertLevel = AlertLevel.None;
            return;
        }

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        MemoryCommitAlertLevel = AlertEvaluator.MemoryCommit(_thresholds, memory.CommittedBytes, memory.CommitLimitBytes);
        MemoryAlertLevel = MemoryCommitAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        string memoryUsageText = TextInterner.Concat(
            ByteFormatter.Bytes(memory.UsedBytes), " / ", ByteFormatter.Bytes(memory.TotalBytes));
        string memoryUsagePercentText = ByteFormatter.Percent(memory.UsedPercent);
        MemorySummary = TextInterner.Concat(memoryUsageText, " · ", memoryUsagePercentText);

        if (!IsMemoryExpanded)
        {
            return;
        }

        MemoryUsageText = memoryUsageText;
        MemoryUsagePercentText = memoryUsagePercentText;
        MemoryGaugeValue = memory.UsedPercent;
        MemorySparkline = NextSparkline(MetricSeries.MemoryUsedPercent, _memorySparkline, ref _memorySparklineSpare);

        MemoryStackedValues = new double[]
        {
            memory.UsedBytes,
            memory.ModifiedBytes,
            memory.StandbyBytes,
            memory.FreeBytes,
        };
        MemoryCompressedBytes = memory.CompressedBytes;

        MemoryCachedText = ByteFormatter.Bytes(memory.CachedBytes);
        MemoryStandbyText = ByteFormatter.Bytes(memory.StandbyBytes);
        MemoryModifiedText = ByteFormatter.Bytes(memory.ModifiedBytes);
        MemoryFreeText = ByteFormatter.Bytes(memory.FreeBytes);
        MemoryCompressedText = ByteFormatter.Bytes(memory.CompressedBytes);
        MemoryPoolText = ByteFormatter.BytesPair(memory.PoolPagedBytes, memory.PoolNonPagedBytes);
        MemorySystemCacheText = ByteFormatter.Bytes(memory.SystemCacheBytes);
        MemoryCommitText = ByteFormatter.BytesPair(memory.CommittedBytes, memory.CommitLimitBytes);
        MemoryCommitTooltipText = TextInterner.Concat("コミットピーク ", ByteFormatter.Bytes(memory.CommitPeakBytes));

        MemoryHandlesLine = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"ハンドル {memory.HandleCount:N0} · プロセス {memory.ProcessCount:N0} · スレッド {memory.ThreadCount:N0}");

        MemoryHasHardwareReserved = memory.HardwareReservedBytes > 0;
        if (MemoryHasHardwareReserved)
        {
            double reservedMb = memory.HardwareReservedBytes / 1024.0 / 1024.0;
            MemoryHardwareReservedText = TextInterner.Format(
                CultureInfo.InvariantCulture,
                $"ハードウェア予約 {reservedMb:N0} MB");
        }
        else
        {
            MemoryHardwareReservedText = string.Empty;
        }
    }

    private void ApplyMemoryModules(MemorySnapshot memory)
    {
        MemoryModulesSummary = !IsUnavailable(MetricSources.Memory) && memory.Modules.Count > 0
            ? TextInterner.Format(CultureInfo.InvariantCulture, $"{memory.Modules.Count} 本")
            : "—";

        if (!IsMemoryExpanded || !IsMemoryModulesExpanded)
        {
            return;
        }

        MemorySlotSummaryText = IsUnavailable(MetricSources.Memory) ? "—" : BuildSlotSummary(memory);
        MemoryModules = BuildMemoryModules(memory.Modules);
    }

    private static string BuildSlotSummary(MemorySnapshot memory)
    {
        if (memory.Modules.Count == 0 || memory.SlotsTotal == 0)
        {
            return "—";
        }

        MemoryModuleInfo first = memory.Modules[0];
        double capacityGb = first.CapacityBytes / 1024.0 / 1024.0 / 1024.0;
        string type = string.IsNullOrWhiteSpace(first.MemoryType) ? "" : first.MemoryType;
        string speed = memory.SpeedMhz > 0 ? memory.SpeedMhz.ToString(CultureInfo.InvariantCulture) : "?";

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{capacityGb:F0}GB {type}-{speed} × {memory.Modules.Count}  ({memory.SlotsUsed}/{memory.SlotsTotal} スロット)");
    }

    private IReadOnlyList<MemoryModuleRowViewModel> BuildMemoryModules(IReadOnlyList<MemoryModuleInfo> modules)
    {
        if (modules.Count == 0)
        {
            return Array.Empty<MemoryModuleRowViewModel>();
        }

        var rows = new MemoryModuleRowViewModel[modules.Count];
        for (int i = 0; i < modules.Count; i++)
        {
            rows[i] = new MemoryModuleRowViewModel(modules[i], IsUnavailable(MetricSources.Memory));
        }

        return rows;
    }

    private IReadOnlyList<PageFileRowViewModel> BuildPageFileRows(IReadOnlyList<PageFileInfo> pageFiles)
    {
        if (pageFiles.Count == 0)
        {
            return Array.Empty<PageFileRowViewModel>();
        }

        var rows = new PageFileRowViewModel[pageFiles.Count];
        for (int i = 0; i < pageFiles.Count; i++)
        {
            rows[i] = new PageFileRowViewModel(pageFiles[i], IsUnavailable(MetricSources.Memory));
        }

        return rows;
    }

    /// <summary>
    /// 「ストレージ」セクション（物理ディスク見出し行 + 配下ボリューム行）を組み立てる。
    /// 物理ディスク番号の昇順に「ディスク見出し行（キー "#3"）」→「そのディスクへ紐づくボリューム行
    /// （キーはドライブレター、ドライブレター昇順）」を並べる。物理ディスクへ解決できないローカルボリューム
    /// はグループ群の後ろに見出し無しで、ネットワークドライブは最後にまとめて続ける。
    /// "#" 始まりの見出しキーとドライブレター（英字+":"）のボリュームキーは形が異なるため衝突しない。
    /// R/W・温度は物理ディスク見出し行に集約したので、複数ボリュームへの重複表示回避ロジックは不要になった。
    /// </summary>
    private void ApplyStorage(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
    {
        StoragePulseSuppressed = ComputeStoragePulseSuppressed(disk, volumes, thermal);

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
        StorageSummary = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"{volumes.Count} ドライブ · {ByteFormatter.Percent(overallPercent)} · R {ShortRate(disk.TotalReadBytesPerSec)} W {ShortRate(disk.TotalWriteBytesPerSec)}");

        if (IsUnavailable(MetricSources.Disk | MetricSources.Volumes)) StorageSummary = "—";

        if (!IsStorageExpanded)
        {
            // 折りたたみ中は行 VM やスパークラインを生成せず、警告レベルのみ判定して反映
            StorageAlertLevel = EvaluateStorageAlertLevel(disk, volumes, thermal);
            return;
        }

        DiskReadLineText = TextInterner.Concat("R ", ByteFormatter.BytesPerSec(disk.TotalReadBytesPerSec));
        DiskWriteLineText = TextInterner.Concat("W ", ByteFormatter.BytesPerSec(disk.TotalWriteBytesPerSec));
        if (IsUnavailable(MetricSources.Disk)) DiskReadLineText = DiskWriteLineText = "—";
        DiskReadSparkline = IsUnavailable(MetricSources.Disk) ? Array.Empty<float>() : NextSparkline(MetricSeries.DiskReadBytesPerSec, _diskReadSparkline, ref _diskReadSparklineSpare);
        DiskWriteSparkline = IsUnavailable(MetricSources.Disk) ? Array.Empty<float>() : NextSparkline(MetricSeries.DiskWriteBytesPerSec, _diskWriteSparkline, ref _diskWriteSparklineSpare);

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
        for (int i = StorageRows.Count - 1; i >= 0; i--)
        {
            if (!_desiredStorageKeysBuffer.Contains(StorageRows[i].Key))
            {
                StorageRows.RemoveAt(i);
            }
        }

        int rowIndex = 0;

        bool showAllDisks = _settings.ShowAllDisks;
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
        // 各行の AlertLevel は上の更新ループで StorageRows に反映済みなので、ここでまとめて読む。
        AlertLevel storageAlertLevel = AlertLevel.None;
        for (int i = 0; i < StorageRows.Count; i++)
        {
            storageAlertLevel = MaxLevel(storageAlertLevel, StorageRows[i].AlertLevel);
        }

        StorageAlertLevel = storageAlertLevel;
    }

    /// <summary>ストレージ見出しのパルスを抑止するか（B-29）。見出しのレベルを出している計測（ディスク温度、Busy、
    /// ボリューム容量）のすべてが、取得不能・その復帰の最初の更新・Busy 継続警告の解除待ちのいずれかなら true。
    /// 別の計測が取得不能でも、正常な計測が最高レベルを出していればパルスする。添字で走査し、確保しない。</summary>
    private bool ComputeStoragePulseSuppressed(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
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
                temperatureLevel = MaxLevel(temperatureLevel, AlertEvaluator.DiskTemperature(_thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, _thresholds.ForDisk(d.BusType, d.IsSsd)));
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
                    volumeLevel = MaxLevel(volumeLevel, AlertEvaluator.DriveCapacity(_thresholds, v.UsedPercent, v.FreeBytes));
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

    private AlertLevel EvaluateStorageAlertLevel(DiskSnapshot disk, IReadOnlyList<VolumeSnapshot> volumes, ThermalSnapshot thermal)
    {
        AlertLevel level = AlertLevel.None;
        IReadOnlyList<DiskDeviceSnapshot> devices = disk.Devices;
        for (int i = 0; i < devices.Count; i++)
        {
            DiskDeviceSnapshot d = devices[i];
            if (IsUnavailable(MetricSources.Disk)) continue;
            double? temperature = d.TemperatureC ?? StorageTemperatureLookup.Find(thermal.StorageTemperatures, d.Model);
            level = MaxLevel(level, AlertEvaluator.DiskTemperature(_thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, _thresholds.ForDisk(d.BusType, d.IsSsd)));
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
                level = MaxLevel(level, AlertEvaluator.DriveCapacity(_thresholds, v.UsedPercent, v.FreeBytes));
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
        AlertLevel temperatureAlertLevel = AlertEvaluator.DiskTemperature(_thresholds, temperature, d.WarningTemperatureC, d.CriticalTemperatureC, _thresholds.ForDisk(d.BusType, d.IsSsd));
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
        d.BusyAlertLevel != AlertLevel.None && d.BusyPercent < _thresholds.ForDisk(d.BusType, d.IsSsd).BusyCautionPercent;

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
            : (hasCapacity ? AlertEvaluator.DriveCapacity(_thresholds, usedPercent, v.FreeBytes) : AlertLevel.None);

        row.UpdateAsVolume(
            kind, driveLetterText, labelText, isReady, hasCapacity, usedPercent, usagePercentText, capacityText, tooltipText, alertLevel);
    }

    /// <summary><paramref name="key"/> に一致する行を <see cref="StorageRows"/> から探して返す（無ければ
    /// 生成するが、まだコレクションへは挿入しない）。<paramref name="existingIndex"/> には見つかった位置、
    /// 新規生成した場合は -1 を返す。<see cref="UpdateProcesses"/> と同様、行の更新はコレクションへ挿入する
    /// 前に済ませたいので、探索/生成と配置（<see cref="PlaceStorageRow"/>）を分けている。</summary>
    private StorageRowViewModel FindOrCreateStorageRow(string key, out int existingIndex)
    {
        for (int j = 0; j < StorageRows.Count; j++)
        {
            if (StorageRows[j].Key == key)
            {
                existingIndex = j;
                return StorageRows[j];
            }
        }

        existingIndex = -1;
        return new StorageRowViewModel(key);
    }

    /// <summary><paramref name="row"/> を <see cref="StorageRows"/> 内の <paramref name="desiredIndex"/> の
    /// 位置へ配置する。<paramref name="existingIndex"/> が -1（新規行）なら挿入し、既存行なら必要な場合のみ
    /// 移動する。呼び出し側は先に <c>ApplyDiskRow</c>/<c>ApplyVolumeRow</c> で値を反映してから呼ぶこと
    /// （<see cref="UpdateProcesses"/> と同じ順序）。</summary>
    private void PlaceStorageRow(StorageRowViewModel row, int existingIndex, int desiredIndex)
    {
        if (existingIndex < 0)
        {
            int insertIndex = Math.Min(desiredIndex, StorageRows.Count);
            StorageRows.Insert(insertIndex, row);
            return;
        }

        if (existingIndex != desiredIndex)
        {
            StorageRows.Move(existingIndex, desiredIndex);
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
    }

    private const string NetworkLinkDownSummary = "リンク切断";

    /// <summary>プロセスの CPU 張り付きの警告を見出しに反映する（折りたたみ中も更新）。要約は警告の対象のプロセスに替える。</summary>
    private void ApplyProcessAlert(AlertLevel level, ProcessAlertInfo? info)
    {
        bool unavailable = IsUnavailable(MetricSources.Processes);
        ProcessPulseSuppressed = NextPulseSuppressed(unavailable, ref _processWasUnavailable);
        if (unavailable)
        {
            // 要約の "—" は UpdateAvailability が出す。
            ProcessAlertLevel = AlertLevel.None;
            return;
        }

        // 警告の対象はトラッカーから読む（スナップショットには載せない）。対象が取れなければ、要約は通常のまま。
        ProcessAlertInfo? alert = level == AlertLevel.None ? null : info;
        ProcessAlertLevel = level;
        if (alert is null)
        {
            if (_processAlertSummaryPid >= 0)
            {
                _processAlertSummaryPid = -1;
                _processAlertSummaryName = null;
                ProcessSummary = _defaultProcessSummary;
            }

            return;
        }

        if (_processAlertSummaryPid != alert.Pid || !string.Equals(_processAlertSummaryName, alert.Name, StringComparison.Ordinal))
        {
            _processAlertSummaryPid = alert.Pid;
            _processAlertSummaryName = alert.Name;
            ProcessSummary = string.Create(CultureInfo.InvariantCulture, $"{alert.Name} が CPU を占有");
        }
    }

    private void ApplyNetwork(NetworkSnapshot network, AlertLevel linkAlertLevel)
    {
        NetworkPulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Network), ref _networkWasUnavailable);
        NetworkAlertLevel = IsUnavailable(MetricSources.Network) ? AlertLevel.None : linkAlertLevel;
        if (IsUnavailable(MetricSources.Network))
        {
            NetworkSummary = NetworkAllSummary = NetworkNicName = NetworkDownText = NetworkUpText = "—";
            NetworkDownSparkline = NetworkUpSparkline = Array.Empty<float>();
            if (IsNetworkExpanded && IsNetworkAllExpanded)
                UpdateNetworkAllRows(network.Interfaces, FindPrimaryNicIndex(network.Interfaces));
            return;
        }

        string downText = TextInterner.Concat("↓ ", ByteFormatter.Bits(network.TotalReceiveBytesPerSec));
        string upText = TextInterner.Concat("↑ ", ByteFormatter.Bits(network.TotalSendBytesPerSec));
        NetworkSummary = linkAlertLevel != AlertLevel.None
            ? NetworkLinkDownSummary
            : TextInterner.Concat(downText, " ", upText);

        if (!IsNetworkExpanded)
        {
            return;
        }

        int primaryIndex = FindPrimaryNicIndex(network.Interfaces);
        NetworkInterfaceSnapshot nic = primaryIndex >= 0 ? network.Interfaces[primaryIndex] : NetworkInterfaceSnapshot.Empty;

        NetworkNicName = nic.Name.Length > 0 ? nic.Name : "ネットワーク未接続";
        NetworkDownText = downText;
        NetworkUpText = upText;
        NetworkDownSparkline = NextSparkline(MetricSeries.NetReceiveBytesPerSec, _networkDownSparkline, ref _networkDownSparklineSpare);
        NetworkUpSparkline = NextSparkline(MetricSeries.NetSendBytesPerSec, _networkUpSparkline, ref _networkUpSparklineSpare);

        int secondaryCount = Math.Max(0, network.Interfaces.Count - 1);
        NetworkAllSummary = TextInterner.Format(CultureInfo.InvariantCulture, $"{secondaryCount} 個");

        if (IsNetworkAllExpanded)
        {
            UpdateNetworkAllRows(network.Interfaces, primaryIndex);
        }
    }

    private static int FindPrimaryNicIndex(IReadOnlyList<NetworkInterfaceSnapshot> interfaces)
    {
        int primaryIndex = -1;
        double primaryTotal = -1;
        for (int i = 0; i < interfaces.Count; i++)
        {
            NetworkInterfaceSnapshot candidate = interfaces[i];
            double total = candidate.ReceiveBytesPerSec + candidate.SendBytesPerSec;
            if (total > primaryTotal)
            {
                primaryTotal = total;
                primaryIndex = i;
            }
        }

        return primaryIndex;
    }

    private void UpdateNetworkAllRows(IReadOnlyList<NetworkInterfaceSnapshot> interfaces, int primaryIndex)
    {

        // 副 NIC から外れた行（削除された NIC または主表示へ移った NIC）だけを削除する。
        for (int i = _networkAllRows.Count - 1; i >= 0; i--)
        {
            bool stillPresent = false;
            for (int j = 0; j < interfaces.Count; j++)
            {
                if (j != primaryIndex && _networkAllRows[i].Matches(interfaces[j]))
                {
                    stillPresent = true;
                    break;
                }
            }

            if (!stillPresent)
            {
                _networkAllRows.RemoveAt(i);
            }
        }

        int desiredIndex = 0;
        for (int i = 0; i < interfaces.Count; i++)
        {
            if (i == primaryIndex)
            {
                continue;
            }

            NetworkInterfaceSnapshot nic = interfaces[i];
            int existingIndex = -1;
            for (int j = 0; j < _networkAllRows.Count; j++)
            {
                if (_networkAllRows[j].Matches(nic))
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                var row = new NetworkInterfaceRowViewModel(nic, IsUnavailable(MetricSources.Network));
                _networkAllRows.Insert(Math.Min(desiredIndex, _networkAllRows.Count), row);
            }
            else
            {
                _networkAllRows[existingIndex].Update(nic, IsUnavailable(MetricSources.Network));
                if (existingIndex != desiredIndex)
                {
                    _networkAllRows.Move(existingIndex, desiredIndex);
                }
            }

            desiredIndex++;
        }
    }

    private void ApplyThermal(ThermalSnapshot thermal)
    {
        ThermalPulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Thermal), ref _thermalWasUnavailable);
        if (IsUnavailable(MetricSources.Thermal))
        {
            ThermalSummary = ThermalCpuPackageText = ThermalCpuPowerText = ThermalMotherboardText = ThermalVrmText = "—";
            ThermalAlertLevel = AlertLevel.None;
            IsThermalElevated = thermal.IsElevated;
            IsThermalDataAvailable = thermal.IsAvailable;
            // 保持しているセンサーの行数・表示条件は変えない。
            ThermalCoreTemperatures = BuildSensorRows(thermal.CpuCoreTemperatures, _ => "—");
            ThermalOtherTemperatures = BuildSensorRows(thermal.OtherTemperatures, _ => "—");
            ThermalFans = BuildSensorRows(thermal.Fans, _ => "—");
            return;
        }
        ThermalAlertLevel = AlertEvaluator.CoolingFault(_thresholds, thermal.CpuPackageTemperatureC, thermal.MotherboardTemperatureC, thermal.Fans);

        if (!thermal.IsElevated)
        {
            ThermalSummary = "管理者権限が必要";
        }
        else
        {
            string? cpuPart = thermal.CpuPackageTemperatureC is double cpuTemp
                ? TextInterner.Concat("CPU ", ByteFormatter.Temperature(cpuTemp))
                : null;
            string? mbPart = thermal.MotherboardTemperatureC is double mbTemp
                ? TextInterner.Concat("M/B ", ByteFormatter.Temperature(mbTemp))
                : null;
            ThermalSummary = cpuPart is null ? (mbPart ?? "センサー無し") : JoinSummary(cpuPart, mbPart, null);
        }

        if (!IsThermalExpanded)
        {
            return;
        }

        IsThermalElevated = thermal.IsElevated;
        IsThermalDataAvailable = thermal.IsAvailable;

        ThermalCpuPackageText = ByteFormatter.Temperature(thermal.CpuPackageTemperatureC);
        ThermalCpuPowerText = ByteFormatter.Watts(thermal.CpuPackagePowerWatts);
        ThermalMotherboardText = ByteFormatter.Temperature(thermal.MotherboardTemperatureC);
        ThermalVrmText = ByteFormatter.Temperature(thermal.VrmTemperatureC);

        ThermalCoreTemperatures = BuildSensorRows(thermal.CpuCoreTemperatures, v => ByteFormatter.Temperature(v));
        ThermalOtherTemperatures = BuildSensorRows(thermal.OtherTemperatures, v => ByteFormatter.Temperature(v));
        ThermalFans = BuildSensorRows(thermal.Fans, v => ByteFormatter.Rpm((int)Math.Round(v)));
    }

    private static IReadOnlyList<SensorRowViewModel> BuildSensorRows(IReadOnlyList<SensorReading> readings, Func<double, string> formatValue)
    {
        if (readings.Count == 0)
        {
            return Array.Empty<SensorRowViewModel>();
        }

        var rows = new SensorRowViewModel[readings.Count];
        for (int i = 0; i < readings.Count; i++)
        {
            rows[i] = new SensorRowViewModel(readings[i].Name, formatValue(readings[i].Value));
        }

        return rows;
    }

    /// <summary>
    /// 全ドライブを PhysicalDriveNumber で照合しながら差分更新する。毎回 Clear→Add するとちらつくため、
    /// 足りない/余る分だけ追加削除する（プロセス一覧の差分更新と同じ方針）。
    /// </summary>
    /// <summary>
    /// 上位N件のプロセスを、既存行を PID で照合しながら差分更新する。
    /// 毎回 Clear→Add するとちらつくため、足りない/余る分だけ追加削除する。
    /// </summary>
    private void UpdateProcesses(IReadOnlyList<ProcessInfo> processes)
    {

        int topCount = Math.Min(_topProcessCount, processes.Count);

        // 上位に残っていない既存行を削除する。
        for (int i = Processes.Count - 1; i >= 0; i--)
        {
            int pid = Processes[i].Pid;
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
                Processes.RemoveAt(i);
            }
        }

        for (int i = 0; i < topCount; i++)
        {
            ProcessInfo info = processes[i];

            int existingIndex = -1;
            for (int j = 0; j < Processes.Count; j++)
            {
                if (Processes[j].Pid == info.Pid)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex < 0)
            {
                var row = new ProcessRowViewModel(info.Pid);
                row.Update(info, IsUnavailable(MetricSources.Processes));
                int insertIndex = Math.Min(i, Processes.Count);
                Processes.Insert(insertIndex, row);
            }
            else
            {
                Processes[existingIndex].Update(info, IsUnavailable(MetricSources.Processes));
                if (existingIndex != i)
                {
                    Processes.Move(existingIndex, i);
                }
            }
        }
    }

    private static string FormatClockOrDash(double? mhz) => mhz is double v && v > 0 ? ByteFormatter.Clock(v) : "—";

    /// <summary>2つの <see cref="AlertLevel"/> のうち高い方を返す。列挙値は None &lt; Caution &lt; Critical の
    /// 深刻度順に並んでいるため、素直な比較で「高い方」を判定できる。</summary>
    private static AlertLevel MaxLevel(AlertLevel a, AlertLevel b) => a >= b ? a : b;

    /// <summary>GPU コア温度とホットスポット温度を "62 / 71 °C" のように1つのStatRowへ統合する。
    /// 単位は末尾に1回だけ付ける。片方だけ取得できない場合は
    /// <see cref="ByteFormatter.Temperature"/> と同じ表記（値単独 or "—"）にフォールバックし、
    /// "62 / — °C" のような不自然な表示にはしない。</summary>
    private static string FormatTemperaturePair(double? primary, double? hotspot)
    {
        if (primary is not double t)
        {
            // 本体温度が取れなければホットスポットだけを表示する（両方 null なら "—"）。
            return ByteFormatter.Temperature(hotspot);
        }

        if (hotspot is not double hs)
        {
            return ByteFormatter.Temperature(t);
        }

        return TextInterner.Format(CultureInfo.InvariantCulture, $"{t:F0} / {hs:F0} °C");
    }

    private static string FormatFan(double? percent, int? rpm)
    {
        string? p = percent is double pv ? ByteFormatter.Percent(pv) : null;
        string? r = rpm is int rv ? ByteFormatter.Rpm(rv) : null;

        if (p is null && r is null)
        {
            return "—";
        }

        if (p is null)
        {
            return r!;
        }

        if (r is null)
        {
            return p!;
        }

        return TextInterner.Concat(p, SummarySeparator, r);
    }

    private static string FormatPower(double? watts, double? limitWatts)
    {
        if (watts is not double w)
        {
            return "—";
        }

        return limitWatts is double lim
            ? TextInterner.Format(CultureInfo.InvariantCulture, $"{w:F1} / {lim:F1} W")
            : TextInterner.Format(CultureInfo.InvariantCulture, $"{w:F1} W");
    }

    private bool GetExpanded(string key, bool defaultValue = true) =>
        _settings.ExpandedSections.TryGetValue(key, out bool value) ? value : defaultValue;

    private void SetExpanded(string key, bool value, ref bool field, [CallerMemberName] string? propertyName = null)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        _settings.ExpandedSections[key] = value;
        PropertyChanged?.Invoke(this, GetPropertyChangedEventArgs(propertyName));
        // UI スレッドでは JSON のスナップショット化だけを行い、ファイル書き込みは debounce してバックグラウンドで行う。
        _saveSettings(_settings);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _clockTimer.Stop();
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, GetPropertyChangedEventArgs(propertyName));
    }

    private static PropertyChangedEventArgs GetPropertyChangedEventArgs(string? propertyName) =>
        PropertyChangedEventArgsCache.Get(propertyName);
}
