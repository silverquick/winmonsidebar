using System.Globalization;
using Monitor.Core;
using Monitor.Core.Formatting;
using Monitor.Core.Models;

namespace Monitor.App.ViewModels;

/// <summary>「メモリモジュール」セクション（メモリセクションの中の入れ子）。詳細を作るのは、メモリとこのセクションの両方を展開している間だけ。
/// 警告は持たない（<see cref="SectionViewModel.AlertLevel"/> は常に None）。</summary>
public sealed class MemoryModulesSectionViewModel : SectionViewModel
{
    private readonly MemorySectionViewModel _memory;
    // モジュールは低頻度プロバイダが返す同じリストを fast tick にそのまま載せている。参照が変わった時だけ行 VM を作り直す。
    private IReadOnlyList<MemoryModuleInfo>? _lastModules;

    internal MemoryModulesSectionViewModel(SidebarContext context, MemorySectionViewModel memory)
        : base(context, "memory-modules", defaultExpanded: false)
    {
        _memory = memory;
    }

    private string _slotSummaryText = "—";
    public string SlotSummaryText { get => _slotSummaryText; private set => SetProperty(ref _slotSummaryText, value); }

    private IReadOnlyList<MemoryModuleRowViewModel> _rows = Array.Empty<MemoryModuleRowViewModel>();
    public IReadOnlyList<MemoryModuleRowViewModel> Rows { get => _rows; private set => SetProperty(ref _rows, value); }

    private protected override void OnExpandedChanged(bool expanded)
    {
        if (expanded && Context.TryRefreshFromLatest(out MetricsSnapshot? latest))
        {
            Refresh(latest.Memory);
        }
    }

    internal override void OnAvailabilityChanged(MetricSources changed)
    {
        if ((changed & MetricSources.Memory) != 0) _lastModules = null;
    }

    /// <summary>モジュールの一覧の参照が変わったときだけ反映する。</summary>
    internal void ApplyIfChanged(MemorySnapshot memory)
    {
        if (!ReferenceEquals(memory.Modules, _lastModules))
        {
            Refresh(memory);
        }
    }

    internal void Refresh(MemorySnapshot memory)
    {
        Apply(memory);
        _lastModules = memory.Modules;
    }

    private void Apply(MemorySnapshot memory)
    {
        Summary = !IsUnavailable(MetricSources.Memory) && memory.Modules.Count > 0
            ? TextInterner.Format(CultureInfo.InvariantCulture, $"{memory.Modules.Count} 本")
            : "—";

        if (!_memory.IsExpanded || !IsExpanded)
        {
            return;
        }

        SlotSummaryText = IsUnavailable(MetricSources.Memory) ? "—" : BuildSlotSummary(memory);
        Rows = BuildRows(memory.Modules);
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

    private IReadOnlyList<MemoryModuleRowViewModel> BuildRows(IReadOnlyList<MemoryModuleInfo> modules)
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
}
