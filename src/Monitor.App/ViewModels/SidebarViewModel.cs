using System.ComponentModel;
using System.Windows.Threading;
using Monitor.App.Settings;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>
/// サイドバー全体の表示状態。セクションごとの表示は <see cref="SectionViewModel"/> の派生（B-09）が持ち、
/// ここは最新のスナップショットを各セクションへ配ることと、取得不能の情報源の管理、ヘッダーの時刻を受け持つ。
/// UI スレッドのタイマーから最新スナップショットだけを反映するため、UI が一時的に詰まっても古い更新が Dispatcher キューに蓄積しない。
/// </summary>
public sealed class SidebarViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly MetricsHub _hub;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _clockTimer;
    private readonly SidebarContext _context;
    private bool _disposed;
    private DateTimeOffset _lastAppliedSnapshotTimestamp = DateTimeOffset.UnixEpoch;

    public SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings)
        : this(hub, dispatcher, settings, SettingsStore.SaveDebounced)
    {
    }

    /// <param name="saveSettings">展開状態の変更時に呼ぶ保存処理。テストではファイルへ書かない処理に差し替える。</param>
    internal SidebarViewModel(MetricsHub hub, Dispatcher dispatcher, AppSettings settings, Action<AppSettings> saveSettings)
    {
        _hub = hub;
        _dispatcher = dispatcher;
        _context = new SidebarContext(hub, settings, saveSettings);

        // 展開状態は各セクションが設定から復元する（CPU とプロセスは Hub の計測の切り替えも行う）。
        Cpu = new CpuSectionViewModel(_context);
        Gpu = new GpuSectionViewModel(_context);
        Memory = new MemorySectionViewModel(_context);
        Storage = new StorageSectionViewModel(_context);
        Network = new NetworkSectionViewModel(_context);
        Thermal = new ThermalSectionViewModel(_context);
        Process = new ProcessSectionViewModel(_context, Math.Max(1, settings.TopProcessCount));
        _context.AvailabilityChanged = OnAvailabilityChanged;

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

    public CpuSectionViewModel Cpu { get; }

    public GpuSectionViewModel Gpu { get; }

    public MemorySectionViewModel Memory { get; }

    /// <summary>メモリセクションの中の「メモリモジュール」（<see cref="MemorySectionViewModel.Modules"/> と同じ）。</summary>
    public MemoryModulesSectionViewModel MemoryModules => Memory.Modules;

    public StorageSectionViewModel Storage { get; }

    public NetworkSectionViewModel Network { get; }

    public ThermalSectionViewModel Thermal { get; }

    public ProcessSectionViewModel Process { get; }

    // ----- ヘッダー -----
    private string _headerTime = string.Empty;
    public string HeaderTime
    {
        get => _headerTime;
        private set
        {
            if (_headerTime == value)
            {
                return;
            }

            _headerTime = value;
            PropertyChanged?.Invoke(this, PropertyChangedEventArgsCache.Get(nameof(HeaderTime)));
        }
    }

    internal void ApplyLatestSnapshot()
    {
        if (_hub.TryGetLatest(out MetricsSnapshot latest, out AlertDetails details) && latest.Timestamp != _lastAppliedSnapshotTimestamp)
        {
            Apply(latest, details);
            _lastAppliedSnapshotTimestamp = latest.Timestamp;
        }
    }

    private void OnAvailabilityChanged(MetricSources changed)
    {
        Memory.OnAvailabilityChanged(changed);
        MemoryModules.OnAvailabilityChanged(changed);
        Thermal.OnAvailabilityChanged(changed);
        Process.OnAvailabilityChanged(changed);
    }

    private void Apply(MetricsSnapshot s, AlertDetails details)
    {
        _context.UpdateAvailability(s);
        Cpu.Apply(s.Cpu, s.Thermal);
        Gpu.Apply(s.Gpu);
        Memory.Apply(s.Memory);
        Storage.Apply(s.Disk, s.Volumes, s.Thermal);
        Network.Apply(s.Network, s.NetworkAlertLevel);
        Process.ApplyAlert(s.ProcessAlertLevel, details.Process);

        // モジュール、ページファイル、温度、プロセスは低頻度プロバイダが返す同じリスト/インスタンスを
        // fast tick にそのまま載せている。参照が変わった時だけ行 VM を作り直す。
        MemoryModules.ApplyIfChanged(s.Memory);
        Memory.ApplyPageFilesIfChanged(s.Memory.PageFiles);
        Thermal.ApplyIfChanged(s.Thermal);
        Process.ApplyIfChanged(s.Processes.Processes);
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
}
