using System.Globalization;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「メモリ」セクション。入れ子の「メモリモジュール」セクション（<see cref="Modules"/>）を持つ。</summary>
public sealed class MemorySectionViewModel : SectionViewModel
{
    private float[]? _sparklineSpare;
    private bool _wasUnavailable = true; // 最初の更新は、すでにある警告を初めて見るだけなので発報としない
    // ページファイルは低頻度プロバイダが返す同じリストを fast tick にそのまま載せている。参照が変わった時だけ行 VM を作り直す。
    private IReadOnlyList<PageFileInfo>? _lastPageFiles;

    internal MemorySectionViewModel(SidebarContext context)
        : base(context, "memory")
    {
        Modules = new MemoryModulesSectionViewModel(context, this);
    }

    /// <summary>メモリセクションの中のモジュール一覧。表示はこのセクションの展開中に限る。</summary>
    public MemoryModulesSectionViewModel Modules { get; }

    private string _usageText = string.Empty;
    public string UsageText { get => _usageText; private set => SetProperty(ref _usageText, value); }

    private string _usagePercentText = string.Empty;
    public string UsagePercentText { get => _usagePercentText; private set => SetProperty(ref _usagePercentText, value); }

    private double _gaugeValue;
    public double GaugeValue { get => _gaugeValue; private set => SetProperty(ref _gaugeValue, value); }

    private float[] _sparkline = Array.Empty<float>();
    public float[] Sparkline { get => _sparkline; private set => SetProperty(ref _sparkline, value); }

    // 積み上げバー: [使用中, 変更済み, スタンバイ, 空き]。圧縮済みは使用中セグメントへの重ね塗り (CompressedBytes) として渡す。
    private IReadOnlyList<double> _stackedValues = Array.Empty<double>();
    public IReadOnlyList<double> StackedValues { get => _stackedValues; private set => SetProperty(ref _stackedValues, value); }

    private double _compressedBytes;
    public double CompressedBytes { get => _compressedBytes; private set => SetProperty(ref _compressedBytes, value); }

    private string _cachedText = "—";
    public string CachedText { get => _cachedText; private set => SetProperty(ref _cachedText, value); }

    private string _standbyText = "—";
    public string StandbyText { get => _standbyText; private set => SetProperty(ref _standbyText, value); }

    private string _modifiedText = "—";
    public string ModifiedText { get => _modifiedText; private set => SetProperty(ref _modifiedText, value); }

    private string _freeText = "—";
    public string FreeText { get => _freeText; private set => SetProperty(ref _freeText, value); }

    private string _compressedText = "—";
    public string CompressedText { get => _compressedText; private set => SetProperty(ref _compressedText, value); }

    // ページプール・非ページプールは「プール」行に結合して1項目にする（レイアウト圧縮）。
    // 内訳の2値は単位を共有して整形するため ByteFormatter.BytesPair を使う。
    private string _poolText = "—";
    public string PoolText { get => _poolText; private set => SetProperty(ref _poolText, value); }

    private string _systemCacheText = "—";
    public string SystemCacheText { get => _systemCacheText; private set => SetProperty(ref _systemCacheText, value); }

    private string _commitText = string.Empty;
    public string CommitText { get => _commitText; private set => SetProperty(ref _commitText, value); }

    // メモリコミットの警告レベル。このセクションで判定している警告はこれ1つだけなので、
    // 値用（CommitAlertLevel）とセクション見出し用（AlertLevel）は常に同じ値になる。
    private AlertLevel _commitAlertLevel;
    public AlertLevel CommitAlertLevel { get => _commitAlertLevel; private set => SetProperty(ref _commitAlertLevel, value); }

    // コミットピークは専用行を持たず、「コミット」行の ToolTip に内訳として表示する
    // （情報は削らず、UI 上の占有面積だけ減らす）。
    private string _commitTooltipText = string.Empty;
    public string CommitTooltipText { get => _commitTooltipText; private set => SetProperty(ref _commitTooltipText, value); }

    private string _handlesLine = string.Empty;
    public string HandlesLine { get => _handlesLine; private set => SetProperty(ref _handlesLine, value); }

    private bool _hasHardwareReserved;
    public bool HasHardwareReserved { get => _hasHardwareReserved; private set => SetProperty(ref _hasHardwareReserved, value); }

    private string _hardwareReservedText = string.Empty;
    public string HardwareReservedText { get => _hardwareReservedText; private set => SetProperty(ref _hardwareReservedText, value); }

    private IReadOnlyList<PageFileRowViewModel> _pageFileRows = Array.Empty<PageFileRowViewModel>();
    public IReadOnlyList<PageFileRowViewModel> PageFileRows { get => _pageFileRows; private set => SetProperty(ref _pageFileRows, value); }

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Apply(latest.Memory);
            Modules.Refresh(latest.Memory);
            RefreshPageFiles(latest.Memory.PageFiles);
        }
    }

    internal override void OnAvailabilityChanged(MetricSources changed)
    {
        if ((changed & MetricSources.Memory) != 0) _lastPageFiles = null;
    }

    internal void Apply(MemorySnapshot memory)
    {
        PulseSuppressed = NextPulseSuppressed(IsUnavailable(MetricSources.Memory), ref _wasUnavailable);
        if (IsUnavailable(MetricSources.Memory))
        {
            Summary = UsageText = UsagePercentText = CachedText = StandbyText = ModifiedText = FreeText = CompressedText = PoolText = SystemCacheText = CommitText = CommitTooltipText = HandlesLine = HardwareReservedText = "—";
            GaugeValue = double.NaN; CompressedBytes = 0; StackedValues = Array.Empty<double>(); Sparkline = Array.Empty<float>();
            CommitAlertLevel = AlertLevel = AlertLevel.None;
            return;
        }

        // 警告レベル（見出しアクセントバー用）は折りたたみ中も常時更新
        CommitAlertLevel = AlertEvaluator.MemoryCommit(Context.Thresholds, memory.CommittedBytes, memory.CommitLimitBytes);
        AlertLevel = CommitAlertLevel;

        // 要約テキスト（折りたたみ時表示）も常時更新
        string usageText = TextInterner.Concat(
            ByteFormatter.Bytes(memory.UsedBytes), " / ", ByteFormatter.Bytes(memory.TotalBytes));
        string usagePercentText = ByteFormatter.Percent(memory.UsedPercent);
        Summary = TextInterner.Concat(usageText, " · ", usagePercentText);

        if (!IsExpanded)
        {
            return;
        }

        UsageText = usageText;
        UsagePercentText = usagePercentText;
        GaugeValue = memory.UsedPercent;
        Sparkline = Context.NextSparkline(MetricSeries.MemoryUsedPercent, _sparkline, ref _sparklineSpare);

        StackedValues = new double[]
        {
            memory.UsedBytes,
            memory.ModifiedBytes,
            memory.StandbyBytes,
            memory.FreeBytes,
        };
        CompressedBytes = memory.CompressedBytes;

        CachedText = ByteFormatter.Bytes(memory.CachedBytes);
        StandbyText = ByteFormatter.Bytes(memory.StandbyBytes);
        ModifiedText = ByteFormatter.Bytes(memory.ModifiedBytes);
        FreeText = ByteFormatter.Bytes(memory.FreeBytes);
        CompressedText = ByteFormatter.Bytes(memory.CompressedBytes);
        PoolText = ByteFormatter.BytesPair(memory.PoolPagedBytes, memory.PoolNonPagedBytes);
        SystemCacheText = ByteFormatter.Bytes(memory.SystemCacheBytes);
        CommitText = ByteFormatter.BytesPair(memory.CommittedBytes, memory.CommitLimitBytes);
        CommitTooltipText = TextInterner.Concat("コミットピーク ", ByteFormatter.Bytes(memory.CommitPeakBytes));

        HandlesLine = TextInterner.Format(
            CultureInfo.InvariantCulture,
            $"ハンドル {memory.HandleCount:N0} · プロセス {memory.ProcessCount:N0} · スレッド {memory.ThreadCount:N0}");

        HasHardwareReserved = memory.HardwareReservedBytes > 0;
        if (HasHardwareReserved)
        {
            double reservedMb = memory.HardwareReservedBytes / 1024.0 / 1024.0;
            HardwareReservedText = TextInterner.Format(
                CultureInfo.InvariantCulture,
                $"ハードウェア予約 {reservedMb:N0} MB");
        }
        else
        {
            HardwareReservedText = string.Empty;
        }
    }

    /// <summary>展開中で、ページファイルの一覧の参照が変わったときだけ行を作り直す。</summary>
    internal void ApplyPageFilesIfChanged(IReadOnlyList<PageFileInfo> pageFiles)
    {
        if (IsExpanded && !ReferenceEquals(pageFiles, _lastPageFiles))
        {
            RefreshPageFiles(pageFiles);
        }
    }

    private void RefreshPageFiles(IReadOnlyList<PageFileInfo> pageFiles)
    {
        PageFileRows = BuildPageFileRows(pageFiles);
        _lastPageFiles = pageFiles;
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
}
