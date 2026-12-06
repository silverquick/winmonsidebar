using System.ComponentModel;
using System.Runtime.CompilerServices;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Collections;

namespace Monitor.App.ViewModels;

/// <summary>「ストレージ」セクション一覧の行種別。<see cref="StorageSectionViewModel"/> が
/// <see cref="StorageRowViewModel.Kind"/> を見て XAML 側のテンプレートを切り替える
/// （ContentPresenter + DataTrigger。階層コレクションにはせず StorageRows はフラットなまま）。</summary>
public enum StorageRowKind
{
    /// <summary>物理ディスクの見出し行。モデル名・バス種別・R/W・Busy%・温度を持つ。</summary>
    Disk,

    /// <summary>ローカルの論理ボリューム行。</summary>
    Volume,

    /// <summary>ネットワークドライブ行。列構成は Volume と共通。</summary>
    Network,
}

/// <summary>
/// 「ストレージ」セクション一覧の1行分。物理ディスクの見出し行（<see cref="Kind"/> = <see cref="StorageRowKind.Disk"/>）、
/// ローカルボリューム行（<see cref="StorageRowKind.Volume"/>）、ネットワークドライブ行
/// （<see cref="StorageRowKind.Network"/>）のいずれかを表す。
/// <see cref="StorageSectionViewModel"/> が <see cref="Key"/>（ドライブレターなら "C:"、物理ディスク見出しなら
/// "#3" のような合成キー）で照合しながら差分更新する。行種別ごとに使うプロパティが異なるため、
/// 更新メソッドも <see cref="UpdateAsDisk"/> / <see cref="UpdateAsVolume"/> に分けている。
/// </summary>
public sealed class StorageRowViewModel : INotifyPropertyChanged
{
    private StorageRowKind _kind;

    // ----- 共通 -----
    private bool _isReady = true;
    private string _tooltipText = "";
    private AlertLevel _alertLevel;
    private AlertLevel _busyAlertLevel;
    private AlertLevel _temperatureAlertLevel;
    private bool _isBusyAlertHolding;
    private bool _isMarkerPulseSuppressed;
    private bool _isBusyPulseSuppressed;
    private bool _isTemperaturePulseSuppressed;
    // 取得不能（MarkDiskUnavailable / MarkVolumeUnavailable）の直後の最初の更新。その更新ではレベルが上がっても
    // 発報とみなさない（復帰を新しい警告として光らせない）。
    private bool _recoveringFromUnavailable = true; // 行の最初の更新は、すでにある警告を初めて見るだけなので発報としない
    // 温度が取れていなかった（個別の欠測）あとの更新。温度の警告が戻っても発報としない。
    private bool _temperatureWasUnknown = true;
    private bool _isReadZero;
    private bool _isWriteZero;
    private bool _isBusyZero;

    // ディスク見出し行のツールチップを組み立てた入力。同じなら組み直さない（毎秒の文字列確保を避ける）。
    private bool _diskTooltipInputsValid;
    private string? _diskTooltipModel;
    private int _diskTooltipDriveNumber;
    private ulong _diskTooltipCapacity;
    private string? _diskTooltipBusyText;
    private bool _diskTooltipHasBusyAlert;
    private bool _diskTooltipHolding;

    // ----- ディスク見出し行 (Kind = Disk) -----
    private string _modelText = string.Empty;
    private string _busTypeText = string.Empty;
    private string _readText = "";
    private string _writeText = "";
    private string _busyPercentText = "";
    private string _temperatureText = "";
    private float[] _writeHistory = Array.Empty<float>();
    private RingBuffer<float>? _writeHistoryBuffer;
    // 公開中の配列とは別の、次に書き込む予備の配列（B-07）。履歴が満杯になった後は毎秒の配列の確保をなくす。
    private float[]? _writeHistorySpare;

    // ----- ボリューム/ネットワーク行 (Kind = Volume / Network) -----
    private string _driveLetterText = string.Empty;
    private string _labelText = string.Empty;
    private bool _isNetwork;
    private bool _hasCapacity;
    private string _usagePercentText = "—";
    private double _gaugeValue;
    private string _capacityText = "";
    private bool _isInDiskGroup;
    private bool _isLastInGroup;

    public StorageRowViewModel(string key)
    {
        Key = key;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>差分更新のキー。ボリューム/ネットワーク行なら "C:"、物理ディスク見出し行なら "#3"。
    /// 見出し行は "#" 始まり、ボリューム行はドライブレター（英字+":"）始まりなので衝突しない。</summary>
    public string Key { get; }

    /// <summary>行種別。XAML 側のテンプレート切り替えに使う。</summary>
    public StorageRowKind Kind { get => _kind; private set => SetProperty(ref _kind, value); }

    public bool IsReady { get => _isReady; private set => SetProperty(ref _isReady, value); }

    /// <summary>見出し行: 物理ディスク番号・総容量など行に出ていない情報。
    /// ボリューム/ネットワーク行: ファイルシステム・ボリューム総容量。</summary>
    public string TooltipText { get => _tooltipText; private set => SetProperty(ref _tooltipText, value); }

    /// <summary>この行の総合警告レベル。ディスク見出し行は温度とBusy警告の高い方、
    /// ボリューム行は空き容量（<see cref="AlertEvaluator.DriveCapacity"/>）、ネットワーク行は切断
    /// （<see cref="AlertEvaluator.NetworkDriveDisconnected"/>）から呼び出し側（<c>StorageSectionViewModel</c>）が
    /// 判定して渡す。XAML 側で使用率バー・値テキスト、ディスク見出し行の左端マーカーの警告色切り替えに使う。</summary>
    public AlertLevel AlertLevel { get => _alertLevel; private set => SetProperty(ref _alertLevel, value); }

    /// <summary>物理ディスクの Busy 継続警告レベル。</summary>
    public AlertLevel BusyAlertLevel { get => _busyAlertLevel; private set => SetProperty(ref _busyAlertLevel, value); }

    /// <summary>物理ディスクの温度警告レベル（温度テキストの前景色バインド用）。</summary>
    public AlertLevel TemperatureAlertLevel { get => _temperatureAlertLevel; private set => SetProperty(ref _temperatureAlertLevel, value); }

    /// <summary>Busy 継続警告は発報中（<see cref="BusyAlertLevel"/> が None 以外）だが、現在の Busy% は発報閾値
    /// （<see cref="DiskMediaThresholds.BusyCautionPercent"/>）を下回り、解除待ち（ヒステリシスで保持中）である。
    /// XAML 側は Busy バッジの枠を破線にし、Busy の数字を通常色に戻す（左端マーカーは警告色のまま）。
    /// bool なので、解除待ちに入るとき・出るときだけ通知する。</summary>
    public bool IsBusyAlertHolding { get => _isBusyAlertHolding; private set => SetProperty(ref _isBusyAlertHolding, value); }

    /// <summary>左端マーカーのパルスを抑止する。原因が Busy 継続警告の解除待ちだけ（温度が行のレベルに届かない）のとき、
    /// または取得不能からの復帰の更新のとき。レベルより先に更新する（<see cref="Controls.AlertPulse.IsSuppressedProperty"/>）。</summary>
    public bool IsMarkerPulseSuppressed { get => _isMarkerPulseSuppressed; private set => SetProperty(ref _isMarkerPulseSuppressed, value); }

    /// <summary>Busy バッジのパルスを抑止する（解除待ち、または取得不能からの復帰の更新）。</summary>
    public bool IsBusyPulseSuppressed { get => _isBusyPulseSuppressed; private set => SetProperty(ref _isBusyPulseSuppressed, value); }

    /// <summary>温度バッジのパルスを抑止する（取得不能からの復帰の更新）。</summary>
    public bool IsTemperaturePulseSuppressed { get => _isTemperaturePulseSuppressed; private set => SetProperty(ref _isTemperaturePulseSuppressed, value); }

    /// <summary>読み込みがゼロ（<see cref="ReadText"/> が "·"）。XAML 側で文字を沈める色の切り替えに使う。
    /// 色のトリガーが <see cref="ReadText"/> を直接購読すると、非ゼロの値同士の変化（"12M"→"13M"）でも
    /// トリガー側のバインドが毎回動いて確保が増えるため、ゼロかどうかの変化だけを bool で伝える。</summary>
    public bool IsReadZero { get => _isReadZero; private set => SetProperty(ref _isReadZero, value); }

    /// <summary>書き込みがゼロ（<see cref="WriteText"/> が "·"）。<see cref="IsReadZero"/> と同じ理由で bool にしている。</summary>
    public bool IsWriteZero { get => _isWriteZero; private set => SetProperty(ref _isWriteZero, value); }

    /// <summary>Busy% がゼロ（<see cref="BusyPercentText"/> が "0%"）。<see cref="IsReadZero"/> と同じ理由で bool にしている。</summary>
    public bool IsBusyZero { get => _isBusyZero; private set => SetProperty(ref _isBusyZero, value); }

    // ----- ディスク見出し行用プロパティ -----

    /// <summary>モデル名。空なら "Disk {番号}"。</summary>
    public string ModelText { get => _modelText; private set => SetProperty(ref _modelText, value); }

    /// <summary>"NVMe SSD" / "SATA HDD" 形式。</summary>
    public string BusTypeText { get => _busTypeText; private set => SetProperty(ref _busTypeText, value); }

    /// <summary>読み込み速度の短縮表示（"12M" 等）。ディスク見出し行にのみ表示する
    /// （旧: 配下ボリュームの先頭行にのみ表示していたが、見出し行に集約したため重複回避ロジックは不要になった）。</summary>
    public string ReadText { get => _readText; private set => SetProperty(ref _readText, value); }

    public string WriteText { get => _writeText; private set => SetProperty(ref _writeText, value); }

    public string BusyPercentText { get => _busyPercentText; private set => SetProperty(ref _busyPercentText, value); }

    public string TemperatureText { get => _temperatureText; private set => SetProperty(ref _temperatureText, value); }

    /// <summary>この物理ディスクの書き込みレート履歴（サンプル数は <see cref="MetricsHistory.DefaultCapacity"/> に揃える）。
    /// <see cref="Controls.Sparkline.Values"/> にそのままバインドする。行が使い回される限りリングバッファは
    /// 保持し続け、<see cref="UpdateAsDisk"/> のたびに1点だけ push する（作り直さない）。</summary>
    public float[] WriteHistory { get => _writeHistory; private set => SetProperty(ref _writeHistory, value); }

    // ----- ボリューム/ネットワーク行用プロパティ -----

    /// <summary>ドライブレター（"C:"）。</summary>
    public string DriveLetterText { get => _driveLetterText; private set => SetProperty(ref _driveLetterText, value); }

    /// <summary>ボリュームラベル、またはネットワークドライブの UNC パス。</summary>
    public string LabelText { get => _labelText; private set => SetProperty(ref _labelText, value); }

    public bool IsNetwork { get => _isNetwork; private set => SetProperty(ref _isNetwork, value); }

    /// <summary>使用率バー・使用率・容量を表示するか（未準備ドライブ等では false）。</summary>
    public bool HasCapacity { get => _hasCapacity; private set => SetProperty(ref _hasCapacity, value); }

    public string UsagePercentText { get => _usagePercentText; private set => SetProperty(ref _usagePercentText, value); }

    public double GaugeValue { get => _gaugeValue; private set => SetProperty(ref _gaugeValue, value); }

    /// <summary>"使用 / 合計" 容量（例: "1.4 / 2.0 TB"）。未準備・容量不明なら "—"。</summary>
    public string CapacityText { get => _capacityText; private set => SetProperty(ref _capacityText, value); }

    /// <summary>ボリューム行が物理ディスク見出し行の配下にある（ツリー線を描く）。未解決のボリュームと
    /// ネットワーク行は false。行の構成が変わったときだけ値が変わる。</summary>
    public bool IsInDiskGroup { get => _isInDiskGroup; private set => SetProperty(ref _isInDiskGroup, value); }

    /// <summary>ボリューム行がその物理ディスクの最後の子である（ツリー線を ├ ではなく └ にする）。
    /// 行の構成が変わったときだけ値が変わる。</summary>
    public bool IsLastInGroup { get => _isLastInGroup; private set => SetProperty(ref _isLastInGroup, value); }

    /// <summary>R/W のゼロ表示（<c>StorageSectionViewModel.ShortRate</c> が 1 B/s 未満で返す文字）。</summary>
    internal const string ZeroRateText = "·";

    /// <summary>Busy% のゼロ表示（<see cref="Monitor.Core.Formatting.ByteFormatter.Percent"/> の 0 の結果）。</summary>
    internal const string ZeroPercentText = "0%";

    /// <summary>ディスク見出し行のツールチップの入力を前回と比べ、変わっていれば記憶して true を返す。
    /// false なら現在の <see cref="TooltipText"/> をそのまま使えばよい（文字列を組み直さない）。
    /// 比較は値の等値比較だけで、確保しない。</summary>
    internal bool UpdateDiskTooltipInputs(string? model, int driveNumber, ulong capacity, string busyPercentText, bool hasBusyAlert, bool holding)
    {
        if (_diskTooltipInputsValid &&
            string.Equals(_diskTooltipModel, model, StringComparison.Ordinal) &&
            _diskTooltipDriveNumber == driveNumber &&
            _diskTooltipCapacity == capacity &&
            string.Equals(_diskTooltipBusyText, busyPercentText, StringComparison.Ordinal) &&
            _diskTooltipHasBusyAlert == hasBusyAlert &&
            _diskTooltipHolding == holding)
        {
            return false;
        }

        _diskTooltipInputsValid = true;
        _diskTooltipModel = model;
        _diskTooltipDriveNumber = driveNumber;
        _diskTooltipCapacity = capacity;
        _diskTooltipBusyText = busyPercentText;
        _diskTooltipHasBusyAlert = hasBusyAlert;
        _diskTooltipHolding = holding;
        return true;
    }

    /// <summary>ツリー線の位置を設定する。<c>StorageSectionViewModel</c> が行の並びを組み立てるときに呼ぶ。
    /// 見出し行・未解決ボリューム・ネットワーク行は (false, false)。</summary>
    public void SetTreePosition(bool isInDiskGroup, bool isLastInGroup)
    {
        IsInDiskGroup = isInDiskGroup;
        IsLastInGroup = isInDiskGroup && isLastInGroup;
    }

    public void MarkDiskUnavailable()
    {
        Kind = StorageRowKind.Disk;
        ModelText = BusTypeText = ReadText = WriteText = BusyPercentText = TemperatureText = TooltipText = "—";
        EnterUnavailable();
        AlertLevel = BusyAlertLevel = TemperatureAlertLevel = AlertLevel.None;
        IsBusyAlertHolding = IsReadZero = IsWriteZero = IsBusyZero = false;
        _diskTooltipInputsValid = false;
        WriteHistory = Array.Empty<float>();
    }

    public void MarkVolumeUnavailable(StorageRowKind kind, bool hasCapacity)
    {
        Kind = kind;
        HasCapacity = hasCapacity;
        IsNetwork = kind == StorageRowKind.Network;
        DriveLetterText = LabelText = UsagePercentText = CapacityText = TooltipText = "—";
        GaugeValue = double.NaN;
        EnterUnavailable();
        AlertLevel = BusyAlertLevel = TemperatureAlertLevel = AlertLevel.None;
        IsBusyAlertHolding = false;
    }

    private void EnterUnavailable()
    {
        _recoveringFromUnavailable = true;
        IsMarkerPulseSuppressed = IsBusyPulseSuppressed = IsTemperaturePulseSuppressed = true;
    }

    private bool _isHideCandidate;
    private bool _isHiddenByFilter;

    /// <summary>ボリュームのないディスクとして、「ボリュームのないディスクを隠す」の対象になりうるか（通常の更新が計算する）。</summary>
    internal bool IsHideCandidate => _isHideCandidate;

    /// <summary>「ボリュームのないディスクを隠す」で行を隠すか。行は常に作り、表示だけを切り替える（警告・パルス・履歴は変えない）。</summary>
    public bool IsHiddenByFilter { get => _isHiddenByFilter; private set => SetProperty(ref _isHiddenByFilter, value); }

    /// <summary>隠す候補かどうかと設定から <see cref="IsHiddenByFilter"/> を計算し直す。値が変わったときだけ通知する。</summary>
    internal void UpdateFilter(bool hideCandidate, bool showAllDisks)
    {
        _isHideCandidate = hideCandidate;
        IsHiddenByFilter = hideCandidate && !showAllDisks;
    }

    /// <summary>物理ディスク見出し行として更新する。</summary>
    public void UpdateAsDisk(
        string modelText,
        string busTypeText,
        string readText,
        string writeText,
        string busyPercentText,
        string temperatureText,
        double writeBytesPerSec,
        string tooltipText,
        AlertLevel alertLevel,
        AlertLevel busyAlertLevel = AlertLevel.None,
        AlertLevel temperatureAlertLevel = AlertLevel.None,
        bool isBusyAlertHolding = false,
        bool temperatureKnown = true)
    {
        // パルスの抑止はレベルより先に更新する（同じ更新でレベルが上がるとき、新しい抑止の状態で判断するため）。
        bool recovering = _recoveringFromUnavailable;
        _recoveringFromUnavailable = false;
        bool holding = isBusyAlertHolding && busyAlertLevel != AlertLevel.None;
        bool temperatureRecovering = recovering || _temperatureWasUnknown;
        _temperatureWasUnknown = !temperatureKnown;
        IsMarkerPulseSuppressed = recovering
            || (holding && temperatureAlertLevel < alertLevel)
            || (temperatureRecovering && temperatureAlertLevel == alertLevel && busyAlertLevel < alertLevel);
        IsBusyPulseSuppressed = recovering || holding;
        IsTemperaturePulseSuppressed = temperatureRecovering;
        Kind = StorageRowKind.Disk;
        ModelText = modelText;
        BusTypeText = busTypeText;
        ReadText = readText;
        WriteText = writeText;
        BusyPercentText = busyPercentText;
        TemperatureText = temperatureText;
        TooltipText = tooltipText;
        AlertLevel = alertLevel;
        BusyAlertLevel = busyAlertLevel;
        TemperatureAlertLevel = temperatureAlertLevel;
        IsBusyAlertHolding = isBusyAlertHolding && busyAlertLevel != AlertLevel.None;
        IsReadZero = string.Equals(readText, ZeroRateText, StringComparison.Ordinal);
        IsWriteZero = string.Equals(writeText, ZeroRateText, StringComparison.Ordinal);
        IsBusyZero = string.Equals(busyPercentText, ZeroPercentText, StringComparison.Ordinal);

        PushWriteHistory(writeBytesPerSec);
    }

    /// <summary>ボリューム行、またはネットワークドライブ行として更新する。</summary>
    public void UpdateAsVolume(
        StorageRowKind kind,
        string driveLetterText,
        string labelText,
        bool isReady,
        bool hasCapacity,
        double usedPercent,
        string usagePercentText,
        string capacityText,
        string tooltipText,
        AlertLevel alertLevel)
    {
        bool recovering = _recoveringFromUnavailable;
        _recoveringFromUnavailable = false;
        IsMarkerPulseSuppressed = recovering;
        IsBusyPulseSuppressed = false;
        IsTemperaturePulseSuppressed = false;
        Kind = kind;
        DriveLetterText = driveLetterText;
        LabelText = labelText;
        IsNetwork = kind == StorageRowKind.Network;
        IsReady = isReady;
        HasCapacity = hasCapacity;
        UsagePercentText = usagePercentText;
        GaugeValue = hasCapacity ? Math.Clamp(usedPercent, 0.0, 100.0) : 0.0;
        CapacityText = capacityText;
        TooltipText = tooltipText;
        AlertLevel = alertLevel;
        BusyAlertLevel = AlertLevel.None;
        TemperatureAlertLevel = AlertLevel.None;
        IsBusyAlertHolding = false;
    }

    /// <summary>書き込みレートを1点 push し、Sparkline 用のスナップショット配列を再生成する。
    /// リングバッファ自体は行が使い回される限り保持し続ける（毎回作り直すと履歴が途切れる）。</summary>
    private void PushWriteHistory(double writeBytesPerSec)
    {
        _writeHistoryBuffer ??= new RingBuffer<float>(MetricsHistory.DefaultCapacity);
        _writeHistoryBuffer.Add((float)writeBytesPerSec);

        // MetricsHistory.Snapshot と同じ流儀: ロック不要（UI スレッド専属）だが、
        // Sparkline は AffectsRender の DependencyProperty なので新しい配列を渡して再描画を誘発する。
        // 公開中の配列と予備の配列を交互に使う。Sparkline は公開中の配列だけを読む。
        float[] published = _writeHistory;
        float[]? spare = _writeHistorySpare;
        int count = _writeHistoryBuffer.Count;
        float[] snapshot = spare is not null && spare.Length == count ? spare : new float[count];
        _writeHistoryBuffer.CopyTo(snapshot);
        _writeHistorySpare = published.Length == 0 ? null : published;
        WriteHistory = snapshot;
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, PropertyChangedEventArgsCache.Get(propertyName));
    }
}
