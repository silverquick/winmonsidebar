using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Monitor.App.Diagnostics;

namespace Monitor.App.Settings;

/// <summary>
/// <see cref="AppSettings"/> の読み書き。失敗しても例外を外へ投げない
/// （設定の読み書きに失敗してもアプリ本体は動き続ける）。
/// </summary>
public static class SettingsStore
{
    private static readonly object SyncRoot = new();

    /// <summary>展開トグルなど UI 起因の保存をまとめる待ち時間。</summary>
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(500);

    private static readonly string DefaultFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WinMonSidebar",
        "settings.json");

    private static readonly DebouncedSettingsWriter Debouncer =
        new(static json => WriteJson(FilePath, json), DebounceDelay);

    private static volatile string? s_filePathOverride;

    // 終了時の待機が時間切れになった保存を「破棄」にする。以降（遅れて進んだ書き込みを含む）はファイルへ書かない
    // （ミューテックスを手放したあとの旧プロセスが、新しいプロセスの設定を古い内容で上書きしないように）。
    private static volatile bool s_abandoned;

    /// <summary>保存を破棄の扱いにする。終了時の待機が時間切れになったら、ミューテックスを解放する前に呼ぶ。</summary>
    public static void AbandonPendingSaves() => s_abandoned = true;

    internal static bool IsAbandoned => s_abandoned;

    /// <summary>テスト用: 破棄の状態を戻す。</summary>
    internal static void ResetAbandonedForTest() => s_abandoned = false;

    public static string FilePath => s_filePathOverride ?? DefaultFilePath;

    /// <summary>
    /// テスト用の seam。保存先を差し替え、実ユーザーの設定ファイルへ書かないようにする。null で既定へ戻す。
    /// </summary>
    internal static void SetFilePathForTest(string? path) => s_filePathOverride = path;

    /// <summary>
    /// 設定を読み込む。ファイルが無い/壊れている/読めない等どのような理由でも
    /// 例外を投げず、既定値の <see cref="AppSettings"/> を返す。
    /// </summary>
    public static AppSettings Load()
    {
        lock (SyncRoot)
        {
            try
            {
                string? directory = Path.GetDirectoryName(FilePath);
                if ((!string.IsNullOrEmpty(directory) && AppLog.HasReparsePointInDirectoryPath(directory)) ||
                    AppLog.IsReparsePoint(FilePath))
                {
                    return new AppSettings();
                }

                if (!File.Exists(FilePath))
                {
                    return new AppSettings();
                }

                string json = File.ReadAllText(FilePath);
                AppSettings? settings;
                try
                {
                    settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
                }
                catch (JsonException)
                {
                    // 型が合わない値（閾値に文字列を書いたなど）があっても、ほかの設定を捨てない。型が合わない項目だけを
                    // 既定値へ戻して読み直す。JSON として壊れている（構文エラー）場合は、ここでも JsonException になり、
                    // 従来どおり .bak へ退避する（B-05）。
                    settings = ParseLeniently(json);
                }

                if (settings is null)
                {
                    TryBackupCorruptedFile(FilePath);
                    return new AppSettings();
                }

                settings.Normalize();
                return settings;
            }
            catch (JsonException)
            {
                TryBackupCorruptedFile(FilePath);
                return new AppSettings();
            }
            catch
            {
                // 破損した設定ファイル/権限不足/その他 I/O エラーはすべて既定値へフォールバックする。
                return new AppSettings();
            }
        }
    }

    /// <summary>
    /// 型が合わない項目だけを取り除いて読み込む（B-34）。項目ごとに、その項目だけを持つ最小の JSON を読めるかを確かめ、
    /// 読めない項目を捨てる（入れ子のオブジェクトは中の項目まで掘り下げる）。捨てた項目はログに残す。ファイルはこの場では
    /// 書き換えない（次の保存で、捨てた項目を除いた内容になる）。構文エラーや、ルートがオブジェクトでない JSON は
    /// <see cref="JsonException"/> のままにして、破損として退避させる。
    /// </summary>
    internal static AppSettings? ParseLeniently(string json)
    {
        if (ParseLastWins(json) is not JsonObject root)
        {
            throw new JsonException("設定のルートがオブジェクトではありません。");
        }

        var dropped = new List<string>();
        DropInvalidMembers(root, root, new List<string>(), dropped);
        if (dropped.Count > 0)
        {
            AppLog.Write("settings: 型が合わない項目を既定値に戻した: " + string.Join(", ", dropped));
        }

        return root.Deserialize(AppSettingsJsonContext.Default.AppSettings);
    }

    /// <summary>
    /// JSON を <see cref="JsonNode"/> に読む。同じキーが複数あるときは、通常の読み込み（<see cref="JsonSerializer"/>）と同じく
    /// 最後のものを採用する（<see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/> は重複キーで例外になるため、
    /// 型違いの救済中に無関係な設定まで捨てないよう自前で読む）。構文エラーは <see cref="JsonException"/>。
    /// </summary>
    internal static JsonNode? ParseLastWins(string json)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read())
        {
            throw new JsonException("設定が空です。");
        }

        JsonNode? node = ReadNode(ref reader);
        if (reader.Read())
        {
            throw new JsonException("設定の末尾に余分な内容があります。");
        }

        return node;
    }

    private static JsonNode? ReadNode(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
                var obj = new JsonObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    string name = reader.GetString()!;
                    reader.Read();
                    obj[name] = ReadNode(ref reader); // 同じキーは後のもので置き換える
                }

                return obj;
            case JsonTokenType.StartArray:
                var array = new JsonArray();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    array.Add(ReadNode(ref reader));
                }

                return array;
            case JsonTokenType.Null:
                return null;
            default:
                return JsonValue.Create(JsonElement.ParseValue(ref reader));
        }
    }

    private static void DropInvalidMembers(JsonObject root, JsonObject node, List<string> path, List<string> dropped)
    {
        foreach (string key in node.Select(static pair => pair.Key).ToList())
        {
            JsonNode? value = node[key];
            path.Add(key);
            if (!CanRead(root, path, value))
            {
                if (value is JsonObject child)
                {
                    DropInvalidMembers(root, child, path, dropped);
                }

                if (!CanRead(root, path, node[key]))
                {
                    node.Remove(key);
                    dropped.Add(string.Join('.', path));
                }
            }

            path.RemoveAt(path.Count - 1);
        }
    }

    /// <summary>ルートからの経路 <paramref name="path"/> の位置に <paramref name="value"/> だけを置いた JSON が読めるか。</summary>
    private static bool CanRead(JsonObject root, List<string> path, JsonNode? value)
    {
        JsonNode? leaf = value?.DeepClone();
        for (int i = path.Count - 1; i >= 0; i--)
        {
            leaf = new JsonObject { [path[i]] = leaf };
        }

        try
        {
            return leaf.Deserialize(AppSettingsJsonContext.Default.AppSettings) is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 設定を即座に（呼び出し元スレッドで同期的に）保存する。書き込み中のクラッシュでファイルが壊れないよう、
    /// 一時ファイルへ書いてから置き換える。debounce 中の保留内容は破棄する
    /// （<paramref name="settings"/> の方が新しい状態を表すため）。失敗しても例外は外へ投げない。
    /// </summary>
    public static void Save(AppSettings settings)
    {
        if (TrySerialize(settings) is { } json)
        {
            Debouncer.WriteNow(json);
        }
    }

    /// <summary>
    /// UI 起因・高頻度の保存用。呼び出し元スレッドで JSON のスナップショットを取り、書き込みは
    /// 約 500ms の debounce 後にバックグラウンドで行う（最後の内容が勝つ）。失敗しても例外は外へ投げない。
    /// 終了時は <see cref="FlushPendingSaves"/> で保留分を書き出すこと。
    /// </summary>
    public static void SaveDebounced(AppSettings settings)
    {
        if (TrySerialize(settings) is { } json)
        {
            Debouncer.Schedule(json);
        }
    }

    /// <summary>debounce 中の保存があれば呼び出し元スレッドで同期的に書き出す。例外は外へ投げない。</summary>
    public static void FlushPendingSaves() => Debouncer.Flush();

    /// <summary>保留中の保存の書き出しを、上限付きで待つ。上限を超えたら false（書き込みは背景で続き、
    /// 一時ファイル→置き換えのため途中で壊れない）。UI スレッドを無期限に待たせないための入口。</summary>
    public static bool FlushPendingSaves(TimeSpan timeout) => s_abandoned || FlushPendingSavesAsync().Wait(timeout);

    /// <summary>保留中の保存をバックグラウンドで書き出す Task。呼び出し側が上限を付けて待つ。</summary>
    public static Task FlushPendingSavesAsync() => Task.Run(Debouncer.Flush);

    private static string? TrySerialize(AppSettings settings)
    {
        try
        {
            return JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
        }
        catch
        {
            // シリアライズ失敗も保存失敗と同様に扱い、アプリの継続動作を妨げない。
            return null;
        }
    }

    /// <summary>
    /// シリアライズ済みの JSON を一時ファイルへ書いてから置き換える。高頻度呼び出しに耐えるよう内部で lock する。
    /// 失敗しても例外は外へ投げない。
    /// </summary>
    internal static void WriteJson(string filePath, string json)
    {
        lock (SyncRoot)
        {
            if (s_abandoned)
            {
                return;
            }

            string tempPath = filePath + ".tmp";
            try
            {
                string? directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    if (AppLog.HasReparsePointInDirectoryPath(directory))
                    {
                        return;
                    }

                    Directory.CreateDirectory(directory);
                    if (AppLog.HasReparsePointInDirectoryPath(directory))
                    {
                        return;
                    }
                }

                if (AppLog.IsReparsePoint(filePath) || AppLog.IsReparsePoint(tempPath))
                {
                    return;
                }

                File.WriteAllText(tempPath, json);
                if (s_abandoned)
                {
                    // 書き込みが遅れている間に破棄された。置き換えず、一時ファイルを片付ける。
                    File.Delete(tempPath);
                    return;
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                // 保存失敗はアプリの継続動作を妨げない。次回起動時は既定値/前回値のまま扱われる。
                try
                {
                    if (File.Exists(tempPath) && !AppLog.HasReparsePointInDirectoryPath(Path.GetDirectoryName(tempPath)!) && !AppLog.IsReparsePoint(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // 一時ファイルの削除失敗も無視する。
                }
            }
        }
    }

    private static void TryBackupCorruptedFile(string filePath)
    {
        try
        {
            string backupPath = filePath + ".bak";
            string? directory = Path.GetDirectoryName(filePath);
            if ((directory is null || !AppLog.HasReparsePointInDirectoryPath(directory)) &&
                !AppLog.IsReparsePoint(filePath) && !AppLog.IsReparsePoint(backupPath) && File.Exists(filePath))
            {
                File.Move(filePath, backupPath, overwrite: true);
            }
        }
        catch
        {
            // バックアップ退避の失敗は無視して既定値へのフォールバックを継続する。
        }
    }
}
