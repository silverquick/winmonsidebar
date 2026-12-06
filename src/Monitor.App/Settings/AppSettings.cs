using System.Text.Json.Serialization;
using Monitor.Core.Alerts;

namespace Monitor.App.Settings;

/// <summary>
/// %LOCALAPPDATA%\WinMonSidebar\settings.json に保存されるユーザー設定。
/// </summary>
public sealed class AppSettings
{
    /// <summary>既定の幅（DIP）。これより狭くはできない（広げる方向だけに対応する）。</summary>
    public const int DefaultThicknessDip = 340;
    public const int MinTopProcessCount = 1;
    public const int MaxTopProcessCount = 16;
    public const int MaxHiddenSensorsCount = 128;

    /// <summary>右クリックメニューで選べる幅（DIP）。</summary>
    public static IReadOnlyList<int> ThicknessChoicesDip { get; } = new[] { DefaultThicknessDip, 380, 420, 480 };

    /// <summary>サイドバーの幅（DIP）。<see cref="ThicknessChoicesDip"/> のいずれか。340 未満や選択肢にない値は 340 に丸める。</summary>
    public int ThicknessDip { get; set; } = DefaultThicknessDip;

    /// <summary>AppBar を登録する端。"Left" か "Right"。Top / Bottom など対応しない値は "Right" に丸める。</summary>
    public string Edge { get; set; } = "Right";

    /// <summary>幅を選択肢のいずれかに丸める（選択肢にない値・340 未満は 340）。</summary>
    public static int NormalizeThicknessDip(int value)
    {
        foreach (int choice in ThicknessChoicesDip)
        {
            if (choice == value)
            {
                return value;
            }
        }

        return DefaultThicknessDip;
    }

    /// <summary>端の文字列を "Left" / "Right" に丸める（大文字小文字は問わない。それ以外は "Right"）。</summary>
    public static string NormalizeEdge(string? edge) =>
        string.Equals(edge, "Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right";

    /// <summary>SectionExpander.SectionKey をキーとした展開状態（"cpu" → true など）。</summary>
    public Dictionary<string, bool> ExpandedSections { get; set; } = new();

    /// <summary>
    /// true（既定）なら全ての物理ディスクの見出し行を表示する。false ならドライブ文字を持つボリュームが
    /// 1 つもない物理ディスクの見出し行を隠す。隠したディスクの警告の評価は続け、セクション見出しに反映する。
    /// </summary>
    public bool ShowAllDisks { get; set; } = true;

    public int TopProcessCount { get; set; } = 8;

    /// <summary>
    /// センサーの表示名の差し替え（生の名前 → 表示したい名前）。
    ///
    /// マザーボードの Super I/O が返す名前は "Temperature #3" や "Fan #1" のような総称で、
    /// どれがどの部位かはボードごとに違ううえ、ソフトウェア側からは判別できない
    /// （実機の ASUS TUF GAMING B550-PLUS でも "Temperature #2/#3/#4/#6" としか出てこない）。
    /// 推測でラベルを付けると根拠なく断定することになるので、利用者が BIOS や他のツールと
    /// 突き合わせて特定した名前をここで与えられるようにする。生の名前は起動時に
    /// %LOCALAPPDATA%\WinMonSidebar\app.log へ "thermal: others = ..." として記録される。
    ///
    /// 別名は表示だけでなく分類にも効く。"VRM" を含む名前を与えればその値は
    /// 「その他温度」ではなく VRM の欄に入る。
    /// 例: { "Temperature #3": "VRM", "Fan #1": "CPU ファン" }
    /// </summary>
    public Dictionary<string, string> SensorAliases { get; set; } = new();

    /// <summary>表示しないセンサーの生の名前または LHM 識別子（大文字小文字を区別しない）。</summary>
    public List<string> HiddenSensors { get; set; } = new();

    /// <summary>
    /// 警告閾値の上書き（B-06）。省略した項目は既定値（<see cref="AlertThresholds"/>）。範囲外の値は範囲へ丸め、
    /// 注意と危険が逆転した組は既定値へ戻す（<see cref="ResolveAlertThresholds"/>）。実行中の変更は反映せず、
    /// 起動時に 1 回だけ読む。値の一覧は README の「設定とログ」を参照。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlertThresholdOverrides? AlertThresholds { get; set; }

    /// <summary>設定の上書きを既定値に重ねた、評価用の閾値を作る。起動時に 1 回呼ぶ。</summary>
    public AlertThresholdSet ResolveAlertThresholds() => AlertThresholdSet.FromOverrides(AlertThresholds);

    /// <summary>
    /// 読み込んだ設定値を安全な範囲に正規化し、null コレクションを補う。
    /// </summary>
    public void Normalize()
    {
        AlertThresholds?.DropNonFinite();
        ThicknessDip = NormalizeThicknessDip(ThicknessDip);
        Edge = NormalizeEdge(Edge);

        TopProcessCount = Math.Clamp(TopProcessCount, MinTopProcessCount, MaxTopProcessCount);
        ExpandedSections ??= new Dictionary<string, bool>();
        SensorAliases ??= new Dictionary<string, string>();
        HiddenSensors ??= new List<string>();

        int writeIndex = 0;
        for (int i = 0; i < HiddenSensors.Count && writeIndex < MaxHiddenSensorsCount; i++)
        {
            string entry = HiddenSensors[i];
            if (!string.IsNullOrWhiteSpace(entry))
            {
                HiddenSensors[writeIndex++] = entry;
            }
        }

        if (writeIndex < HiddenSensors.Count)
        {
            HiddenSensors.RemoveRange(writeIndex, HiddenSensors.Count - writeIndex);
        }
    }
}

/// <summary>
/// AOT/trim 環境でも壊れないよう、リフレクションベースのシリアライザを使わないソースジェネレータ コンテキスト。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext
{
}
