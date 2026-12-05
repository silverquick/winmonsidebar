# winmonsidebar

デスクトップの右端に領域を確保して常駐する、Windows 用のシステムモニタ サイドバー。

```
┌──────────────────────────────┬──────────┐
│                              │ System   │
│                              │ Monitor  │
│                              ├──────────┤
│      通常のウィンドウは       │ CPU  32% │
│      この領域までしか         │ 4.45 GHz │
│      広がらない               │ ▁▃▂▅▃▁▂ │
│      （最大化しても）         │ ██▁▃▂▅▃ │
│                              ├──────────┤
│                              │ GPU  58% │
│                              │ 55°C 76W │
│                              ├──────────┤
│                              │ MEM  68% │
│                              ├──────────┤
│                              │ DISK ... │
│                              │ NET  ... │
└──────────────────────────────┴──────────┘
                                 └ 340px
```

タスクバーと同じ Win32 の **AppBar**（`SHAppBarMessage`）として登録するため、単なる最前面
オーバーレイとは違い、**他のウィンドウを最大化してもこの領域を避ける**。

## 動作環境

| 項目 | 要件 |
| --- | --- |
| OS | Windows 11（Windows 11 Pro build 26200 で開発・動作確認） |
| ランタイム | .NET 10 |
| アーキテクチャ | x64 のみ（`Directory.Build.props` で固定） |
| GPU 詳細 | NVIDIA GPU のとき有効（NVAPI / NVML）。他ベンダーでは DXGI + PDH の範囲まで |
| CPU・マザボ温度 | 任意。[PawnIO](https://github.com/namazso/PawnIO.Setup) のインストールと管理者起動が必要 |
| ビルド | .NET 10 SDK（10.0.400 で確認） |

Visual Studio も Windows SDK も不要。`dotnet` CLI だけでビルドできる。

## ビルドと実行

```powershell
# ビルド
dotnet build WindowsMonitor.sln -c Debug

# 実行
.\src\Monitor.App\bin\x64\Debug\net10.0-windows\Monitor.App.exe
```

出力先が `bin\Debug\` ではなく `bin\x64\Debug\` になるのは、`Directory.Build.props` で
`Platforms` / `PlatformTarget` を x64 に固定しているため。

### 単一 exe として発行する

```powershell
dotnet publish src\Monitor.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o out
```

`out\Monitor.App.exe`（約 130MB）に .NET ランタイムごと同梱される。WPF 等の
ネイティブ DLL（`wpfgfx_cor3.dll` / `PresentationNative_cor3.dll` / `D3DCompiler_47_cor3.dll` 等）は
単一ファイルに埋め込めないため exe と同じ場所に並ぶ。`out\` の内容を丸ごと配置すれば
.NET のインストールなしで動く（`*.pdb` は配布に不要）。

### サイドバーの画面撮影

WPF の描画内容を含むスクリーンショットを Windows.Graphics.Capture で取得するツールが `tools\WindowCapture` にある。

```powershell
dotnet run --project tools\WindowCapture
```

`obj\shots\sidebar-<日時>.png` に保存される。

## 表示する情報

| セクション | 内容 |
| --- | --- |
| **CPU** | モデル名 / 使用率 / 論理コアごとの使用率と動作クロック / 現在・ベースクロック / 物理・論理コア数 / パッケージ温度・電力<sup>※</sup> |
| **GPU** | アダプタ名 / 使用率 / エンジン別（3D・Copy・Video・Compute） / VRAM 使用量と総量 / 温度・ホットスポット温度 / ファン % と RPM / 消費電力と電力上限 / コア・メモリクロック |
| **メモリ** | 物理 / 使用中・変更済み・スタンバイ・空き の内訳バー / 圧縮済み / キャッシュ / ページプール・非ページプール / システムキャッシュ / コミットと上限（ピークはツールチップ） / ハードウェア予約 / ハンドル・プロセス・スレッド数 |
| **メモリ（モジュール）** | SMBIOS 由来のスロット構成・容量・規格・動作クロック・メーカー・型番 |
| **ページファイル** | ファイルごとのパス / 割当・使用・ピーク / 使用率 |
| **ストレージ** | 物理ディスクごとにグループ化した一覧。見出し行は型番・バス種別・読み書き B/s・Busy%・温度<sup>※</sup>と、そのディスク単体の書き込み履歴グラフ。配下に論理ボリュームの使用率と使用/合計容量が並び、字下げにツリー線（├ / └）を描いてどのディスクに属するかを示す（最後のボリュームだけ └）。見出し行は少し明るい背景と左端の 3px マーカーで区別し、Busy% と温度は細い枠（バッジ）で囲む。読み書きが 0 の「·」と Busy の「0%」は暗い灰に沈め、背面の書き込み履歴グラフは文字とにじまないよう薄く（不透明度 0.22）している。使用率バーの通常色は青灰で、色が付くのは空き容量の警告のときだけ。ネットワークドライブは末尾にまとめる。管理者で動かしているときだけ、UAC の分割トークンで見えない、`HKCU\Network` に記憶されている接続先（再ログオン後も残る割り当て）を補い、UNC パスへ直接問い合わせて表示する |
| **ネットワーク** | NIC ごとの受信・送信。主要 NIC を大きく、残りは折りたたみ |
| **温度・ファン** | CPU Tctl/Tdie・コア温度・パッケージ電力 / マザーボード温度 / VRM 温度 / ファン RPM<sup>※</sup> |
| **プロセス** | 上位 N 件の CPU・メモリ・ディスク・GPU |

<sup>※</sup> 取得条件については「温度の取得可否」を参照。

各セクションは見出しをクリックして折りたためる。折りたたむと見出しの右に要約
（`72% · 4.25 GHz · 68°C` など）が出る。開閉状態は設定ファイルに保存される。

見出し左のアクセントバーは、通常はセクションごとの色だが、警告状態になると色が変わる。
詳細は次の「警告表示」を参照。

## 警告表示

見出し左の3pxアクセントバーと、該当する値のテキストが、注意（琥珀）/危険（赤）の2段階
（`AlertLevel`: `None` / `Caution` / `Critical`）で色を変える。閾値は `AlertThresholds.cs` に、
判定ロジックは `AlertEvaluator.cs` に集約してあり、各セクションの ViewModel には閾値を
散らばらせていない。

### 警告する条件を絞った理由

使用率が高いこと自体は原則として警告にしない。CPU / GPU の使用率 100% はビルド中やゲーム中なら正常、
瞬間的なディスク Busy 100% は大きなコピー中なら正常、物理メモリの使用率が高いのは Windows がキャッシュ
で空きを埋める正常な挙動である。ここに閾値を置くと常時どこかが点灯し続け、色が警告として
機能しなくなる。警告するのは「枯渇」「温度」「障害」および異常に長く継続した場合のディスク高 Busy（観測警告）
など、ユーザーが実際に手を打つべき・把握すべき状態に絞った。

### 閾値

| カテゴリ | 対象 | 注意 (Caution) | 危険 (Critical) |
| --- | --- | --- | --- |
| 枯渇 | ドライブ空き容量（使用率 かつ 絶対空き容量） | 90%以上 かつ 32GB未満 | 95%以上 かつ 10GB未満 |
| 枯渇 | メモリコミット（使用中 / 上限） | 85%以上 | 95%以上 |
| 温度 | CPU (Tctl/Tdie) | 85°C以上 | 95°C以上 |
| 温度 | GPU コア | 80°C以上 | 87°C以上 |
| 温度 | GPU ホットスポット | 95°C以上 | 105°C以上 |
| 温度 | ディスク | ドライブ申告値を優先<sup>※2</sup> | 同左 |
| 障害 | 冷却異常 | CPU/マザーボード温度 ≥ 85°C<sup>※3</sup> かつ 全認識ファンが 0 RPM | （無し） |
| 障害 | ネットワークドライブ切断 | 即座に警告 | （無し） |
| 観測警告 | ディスク高 Busy 継続 | 95%以上が5秒継続<sup>※4</sup> | 99%以上が15秒継続<sup>※4</sup> |

<sup>※2</sup> 次項「ディスク温度はドライブ自身の申告値を使う」を参照。
<sup>※3</sup> マザーボード側専用の「注意」閾値表が無いため、CPU の注意閾値をそのまま暫定流用している。
<sup>※4</sup> コピーが正常か、I/O 詰まりが異常かを Busy% だけで断定するものではなく、「高負荷が継続」という観測事実を知らせる警告。発報後は 85% 未満が 15 秒継続するまで維持する（ヒステリシス）。

閾値は `AlertThresholds.cs` に定数として置いてあるだけで、`settings.json` から変更する機能は
無い（今回は未実装）。

### ドライブ容量は率と絶対値の AND

率だけで判定すると、16TB のドライブが 3.9TB 残した状態でも警告になってしまう（率は高いが
実際には余裕がある）。絶対値だけで判定すると、120GB のドライブが 32GB（27%）残した状態で
警告になってしまう（残量の数字は小さいが、そのドライブにとってはまだ余裕がある）。どちらの
単独判定も逼迫していないドライブを点灯させるため、「使用率が高い」かつ「残り容量が実際に
少ない」の両方が揃って初めて警告する。

### ディスク温度はドライブ自身の申告値を使う

SSD は 70°C 前後、HDD は 55°C 前後と、機種によって「正常」な温度がまったく違う。一律の定数を
置くと誤警告になるため、`IOCTL_STORAGE_QUERY_PROPERTY` のバッファにドライブ自身が申告している
警告温度・臨界温度があればそれを優先して使う。開発機の実機7台のうち温度を返した4台で確認した
ところ、**警告温度は 55 / 60 / 70 / 84°C と機種ごとに大きくばらついた**。臨界温度まで申告して
いたのは NVMe 1台だけだった。

申告が欠けている場合は二段でフォールバックする。

1. 警告温度・臨界温度とも申告されていればそれをそのまま使う。
2. 警告温度だけ申告があれば、臨界温度は「警告温度 + 10°C」で補う。
3. どちらも申告が無ければ、SSD/HDD 別の既定値（SSD: 70°C/80°C、HDD: 55°C/65°C）を使う。

### 冷却異常は温度との AND でしか判定しない

最近のマザーボードはアイドル時にファンを止める（Zero RPM）のが正常な挙動なので、RPM 0 単独
では絶対に警告にしない。CPU またはマザーボードの温度が注意閾値を超えていて、かつ認識している
ファンがすべて 0 RPM のときだけ Caution にする（このカテゴリに Critical は無い）。ファンを
1つも認識できない非管理者起動時は、判定そのものを行わない。「1台も認識していない」場合と
「認識した全台が 0 RPM」の場合は、取得できる情報からは区別が付かないため。

### 表示は高さを1pxも増やさない

サイドバーは全セクションが画面に収まるところまで縦を詰めてあり、行を1つ増やすとそこが崩れる。
そのため専用の警告行は作らず、見出し左にもともとあった3pxのアクセントバーの色を差し替える
方式にした。折りたたんだままでも気づけるという利点もある。加えて、該当する値のテキスト自体も
同じ色に変える（例: ストレージ一覧の使用率や温度の数字）。CPU・GPU・メモリ・ストレージ・温度の
各セクションでは、注意または危険へ切り替わったときに見出しのアクセントバーと折りたたみ時の要約を
数回パルスさせる。ストレージの物理ディスク見出し行は、「どの行の、どの値が原因か」を示す。

- **左端のマーカー**: 見出し行の左端に常に置いている 3px のマーカーを、警告中は警告色にする。
  色は Busy 継続と温度のうち高い方のレベルに合わせる。セクション見出しのアクセントバーと同じ文法。
- **原因のバッジ**: Busy% と温度を囲むバッジのうち、警告の原因になっている値のバッジだけを
  不透明な警告色の枠と文字色にする（Busy 継続なら Busy、温度なら温度。2 つは別々に判定する）。
- **破線の解除待ち**: Busy 継続警告は、解除（85% 未満が 15 秒続く）まで発報時のレベルを保つ。
  その間に今の Busy が発報閾値（95%）を下回っていると、警告色なのに数字は 0% という矛盾した
  見た目になる。そこで、この解除待ちの間は Busy バッジの枠を破線にし、数字を通常色に戻す。
  マーカーは警告色のままで、ツールチップには「高 Busy が継続（解除待ち）」と出す。

発報したとき（None から注意・危険へ）と昇格したとき（注意から危険へ）は、マーカーと原因の
バッジの枠を数回パルスさせる（共通の `AlertPulse` の Storyboard を使う）。降格したとき（危険から注意へ
下がったとき）はパルスせず、前のパルスを止めて静的な注意色だけを示す。セクション見出しも同じ。
パルスの許可は添付プロパティ `AlertPulse.IsArmed`（前のレベルと比べ、値が変わったときだけ更新する）で
持つので、警告中に OS のアニメーション設定を無効から有効へ戻しても、降格後や解除待ちの間は始まらない。
枠の太さは常に 1px で色だけを差し替えるので、行の高さ・幅は変わらない。
以前は行全体を警告色の枠で囲んでいたが、原因の値が分からないため、バッジとマーカーに替えた。
解除待ちに入ったときは Busy バッジのパルスを止め、解除待ちから出ただけでは始めない。
Windows のアニメーション効果が無効な場合は、色の変化だけで警告を示す（常駐中に設定を切り替えても追従し、
無効にすれば進行中のパルスも止まる）。
`DropShadowEffect` によるグロー効果や行背景の全面塗りつぶしも試したが、環境（GPU/RDP等）に
よってはほぼ見えず実機で「気づけない」との指摘が続いたため不採用にした。

### 色の衝突を解消した

従来の警告色（`WarningBrush`, `#F05A8C`）は、書き込み量を示す `DiskWriteAccentBrush` と全く
同じ色で、「書き込み量」と「警告」が同じピンクという衝突が起きていた。そのため注意（琥珀
`#F0C23C`）と危険（赤 `#F04A4A`）の2色に分離した。琥珀は `DiskAccentBrush` のオレンジと
色相が近すぎるため、G成分を持ち上げて金色寄りにずらしてある。

## パフォーマンス

常時デスクトップ端に常駐するシステムモニタとして、CPU・メモリ負荷および UI スレッドの停滞を
極限まで抑える設計を採用している。第1弾の基盤設計に加え、監査に基づく最適化を施している。

### 計測・描画の基盤設計

- **レーン分割サンプリング**: 高速（1秒: CPU/GPU/RAM/Disk/Net）、中速（5秒: ボリューム容量）、低速（30秒: 静的構成・温度等）に分離し、重い WMI や IOCTL による不要な高頻度ポーリングを抑止。
- **折りたたみセクションの詳細サンプリング停止**: 非表示のセクションはプロバイダ層での重い取得処理（プロセス一覧やモジュール情報等）そのものをスキップ。
- **スナップショット pull モデル**: プロバイダは不変スナップショットを生成して保持し、UI 側が必要なタイミングで pull する疎結合構造によりスレッド競合と UI 描画ブロックを排除。
- **ディスク温度・ブロッキング処理のキャッシュ**: 応答が遅延・ブロックしうる SMART/IOCTL 取得をバックグラウンドスレッドで実行し、直前値をキャッシュして即時返却。
- **描画リソースのキャッシュ**: `Sparkline` や `CoreGrid` 等のカスタムコントロールにおいて、WPF の `Brush` / `Pen` / `StreamGeometry` の毎フレーム再生成を防止。

### ゼロアロケーションと常時監視の最適化

毎秒サンプリング時の GC 負荷と Win32 API 呼び出しのオーバーヘッドを徹底的に削減している。

- **wildcard PDH のアロケーション除去**: `PdhMultiCounter` が結果を再利用ネイティブバッファとゼロアロケーション列挙（`Enumerate()` / `PdhItemSpan`）で返す。バッファ不足時は PDH の ABI 仕様に準拠して `NULL`/0 で必要サイズを再照会。CPU コア別・GPU Engine・ディスク R/W/Busy の毎秒取得による文字列・オブジェクト生成を排除。
- **折りたたみ中セクションの UI 更新分離**: `SidebarViewModel` の更新を「見出し要約・警告レベル（常時更新）」と「展開時のみ更新する詳細（履歴コピー・詳細文字列・行生成）」に分離。折りたたみ中は詳細更新をスキップし、展開された瞬間に最新スナップショットから即時反映。
- **プロセス上位 K 件のみ生成**: 全プロセスの CPU 時間を走査して順位精度を保ちつつ、`ProcessInfo` の実体化と並べ替えを bounded min-heap により表示件数 K 件（`TopProcessCount`）のみに限定。
- **未参照 GPU メトリクス・重複取得の除去**: App 層で未参照の `Shared Usage`（wildcard PDH）の取得を停止し、PDH と重複していた NVAPI 経由の使用率・メモリの毎秒取得を削減。
- **CPU コア instance 比較のゼロアロケーション化**: instance 名を文字列分割（`Split(',')`）せず `TryParseCoreInstance` で数値キーへ直接パースしてソート。
- **ディスク静的ボリューム情報のキャッシュ**: ボリューム一覧・表示名・容量などの静的構成を 30 秒更新時のみ構築し、毎秒の `Sample` では単一参照の atomic 交換により再利用。
- **GPU ベンダー初期化のバックグラウンド遅延化**: NVAPI/NVML の初期化を遅延ファクトリ化しバックグラウンドで実行。初回ウィンドウ表示のクリティカルパスからネイティブ DLL の cold load を排除。
- **フルスクリーン判定のキャッシュ**: 1 秒ポーリング時に毎回取得していた shell HWND、クラス名、サイドバーモニタ矩形をキャッシュし、ディスプレイ/DPI/AppBar 位置変更イベントでのみ無効化。

## 温度の取得可否

温度センサーは項目ごとに難易度がまったく違う。ここが本プロジェクトで最も注意が要る部分。

| センサー | 取得手段 | 管理者権限 | 状態 |
| --- | --- | --- | --- |
| GPU 温度 / ホットスポット | NVAPI（`nvapi64.dll`） | 不要 | 取得可 |
| GPU ファン % / RPM | NVAPI | 不要 | 取得可 |
| GPU 消費電力 / 電力上限 | NVML（`nvml.dll`） | 不要 | 取得可 |
| ディスク温度 | `IOCTL_STORAGE_QUERY_PROPERTY`（`StorageDeviceTemperatureProperty` = 52） | 不要 | ドライブ依存 |
| **CPU 温度（Tctl/Tdie）** | LibreHardwareMonitorLib + **PawnIO** | **必要** | 管理者起動時のみ |
| **CPU パッケージ電力** | 同上 | **必要** | 管理者起動時のみ |
| **マザーボード / VRM 温度** | 同上（Super I/O） | **必要** | 管理者起動時のみ |
| **ファン RPM（ケース・CPU）** | 同上 | **必要** | 管理者起動時のみ |

IOCTL のバッファには現在温度だけでなく、ドライブ自身が申告する警告温度・臨界温度も入っている。
これは表示には出さず、警告表示（前述）のディスク閾値としてのみ使っている。

管理者で起動した場合、ディスク温度も IOCTL より広く取れる（開発機では 4/7 台 → 6/7 台）。
IOCTL で取れなかったドライブは LibreHardwareMonitor 側の値をフォールバックとして使う。

### なぜ CPU 温度だけ特別扱いなのか

CPU 温度には統一された Windows API が存在しない。

- WMI の `MSAcpi_ThermalZoneTemperature` は多くのデスクトップ機で「サポートされていません」を返す
- WMI の `Win32_TemperatureProbe.CurrentReading` は Microsoft 自身が「現在の実装では設定されない」と
  明記している
- AMD Ryzen の Tctl/Tdie は **SMN レジスタを PCI コンフィグ空間経由で読む**必要があり、
  これはカーネルモードでしか行えない

HWiNFO や LibreHardwareMonitor がカーネルドライバを必要とするのはこのため。
本プロジェクトもこの一点だけ `LibreHardwareMonitorLib` に委ね、**管理者権限で起動されたときだけ**
有効化する。

### PawnIO のインストールが必要

`LibreHardwareMonitorLib` 0.9.6 は**ドライバを同梱していない**。かつて使われていた `WinRing0` は
MSR や PCI コンフィグ空間への生アクセスをそのまま呼び出し側に開放する設計で、Microsoft の
脆弱ドライバブロックリストに掲載された。その後継として、サンドボックス化された Pawn バイトコードの
モジュールだけを実行する **PawnIO** という別配布の署名済みドライバに移行している。
DLL に埋め込まれているのはドライバ本体ではなくモジュール（`PawnIo.AMDFamily17.bin`、
`PawnIo.RyzenSMU.bin`、`PawnIo.LpcIO.bin`、`PawnIo.SmbusNCT6793.bin` など）である。

つまり **PawnIO を入れないと、管理者で起動しても CPU・マザーボードの温度は取れない。**
このとき LibreHardwareMonitor は例外を投げず `0.00` を返すため、気付きにくい
（本プロジェクトはこの値を「取得不能」として弾いている。後述）。

```powershell
winget install namazso.PawnIO
```

インストールすると `PawnIO` という名前のカーネルドライバサービスが登録される。
アンインストールは `winget uninstall namazso.PawnIO`。

非管理者で起動した場合、「温度・ファン」セクションには説明と「管理者で再起動」ボタンが出るだけで、
**それ以外の機能はすべて通常どおり動く**。

> 非管理者でも `LibreHardwareMonitor` の API 自体は呼べてしまうが、温度が `0.00` という
> 紛らわしい偽の値で返ってくる。そのため権限を判定して**プロバイダごと無効化**し、
> `null`（UI では `—`）を返す設計にしている。

### 管理者権限が使えるかどうかの前提

カーネルドライバのロードは Windows 側の設定に左右される。

- **コア分離（メモリ整合性 / HVCI）が有効**だと、この種のドライバはブロックされることがある
- 脆弱ドライバブロックリスト（`VulnerableDriverBlocklistEnable`）は既定で有効。旧世代の
  `WinRing0x64.sys` を使うライブラリはこれに掲載されており弾かれる

確認コマンド:

```powershell
Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard |
  Select-Object SecurityServicesRunning   # 2 が含まれていれば HVCI 稼働中

Get-CimInstance Win32_SystemDriver | Where-Object Name -eq 'PawnIO'   # Running なら準備完了
```

開発機（HVCI 無効・脆弱ドライバブロックリスト有効）では PawnIO は問題なくロードでき、
CPU パッケージ 72.9°C / CPU 電力 72.5W / CCD1 (Tdie) 70.8°C / マザーボード 48.5°C /
ファン 6 基の取得を確認している。

## アーキテクチャ

UI を差し替え可能にするため、計測層は UI にも OS にも依存しない。

```
Monitor.App              WPF シェル（AppBar / 自前描画コントロール / ViewModel）
      ↓
Monitor.Core             IMetricProvider<T> / モデル / MetricsHub / 履歴
      ↑                        ↑                        ↑
Monitor.Windows    Monitor.Vendors.Nvidia    Monitor.Optional.Lhm
      ↓                        ↓                        ↓
kernel32 / psapi        nvapi64.dll             LibreHardwareMonitorLib
pdh / iphlpapi          nvml.dll                （カーネルドライバ）
dxgi / mpr / ntdll
```

```
winmonsidebar/
├─ WindowsMonitor.sln
├─ Directory.Build.props            Nullable / ImplicitUsings / x64 固定
└─ src/
   ├─ Monitor.Core/                 TFM: net10.0        ← OS 非依存
   │  ├─ Abstractions/              IMetricProvider<T> / IThermalProvider / IGpuVendorSensors
   │  ├─ Models/                    各 Snapshot 型
   │  ├─ Collections/RingBuffer.cs  スパークライン用の固定長リングバッファ
   │  ├─ MetricsHistory.cs          系列ごとの履歴
   │  ├─ MetricsHub.cs              サンプリングの司令塔
   │  └─ Formatting/                バイト・温度・クロック・電力の整形
   ├─ Monitor.Windows/              TFM: net10.0-windows
   │  ├─ Native/                    Kernel32 / Psapi / Pdh / PdhQuery / IpHlpApi /
   │  │                             Dxgi / StorageApi / Smbios / Shell32 / User32 / DwmApi
   │  └─ Providers/                 Cpu / Memory / Disk / Volume / Network / Gpu / Process
   ├─ Monitor.Vendors.Nvidia/       NVAPI + NVML
   ├─ Monitor.Optional.Lhm/         LibreHardwareMonitorLib（管理者時のみ）
   └─ Monitor.App/
      ├─ Shell/                     AppBarHost / AppBarWindow
      ├─ Controls/                  Sparkline / GaugeBar / CoreGrid / StackedBar / SectionExpander
      ├─ Settings/                  settings.json の読み書き
      ├─ ViewModels/
      ├─ Views/SidebarWindow.xaml
      └─ Themes/Dark.xaml
```

### 計測手段

| 項目 | 手段 |
| --- | --- |
| CPU 使用率（全体） | `GetSystemTimes()` の差分 |
| CPU コア別使用率・クロック | PDH `\Processor Information(*)` |
| CPU モデル名・ベースクロック | レジストリ `HARDWARE\DESCRIPTION\System\CentralProcessor\0` |
| 物理コア数 | `GetLogicalProcessorInformationEx(RelationProcessorCore)` |
| メモリ | `GlobalMemoryStatusEx()` / `GetPerformanceInfo()` / PDH `\Memory\*` |
| メモリモジュール | `GetSystemFirmwareTable('RSMB')` → SMBIOS Type 16 / Type 17 を直接パース |
| 圧縮済みメモリ | `Memory Compression` プロセスのワーキングセット |
| ページファイル | `NtQuerySystemInformation(SystemPagefileInformation)` |
| ディスク R/W・Busy | PDH `\PhysicalDisk(*)` |
| ディスク型番・容量・SSD 判定 | `IOCTL_STORAGE_QUERY_PROPERTY` |
| ディスク温度・警告/臨界温度 | `IOCTL_STORAGE_QUERY_PROPERTY`（PropertyId = 52） |
| 論理⇔物理の対応 | `IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS` |
| ドライブ容量 | `GetDiskFreeSpaceExW` / `GetVolumeInformationW` / `WNetGetConnectionW` |
| ネットワーク | IP Helper `GetIfTable2()` の Octets 差分（LUID で NIC を追跡） |
| GPU 使用率・VRAM 使用量 | PDH `\GPU Engine(*)` / `\GPU Adapter Memory(*)` |
| GPU アダプタ名・VRAM 総量 | DXGI `IDXGIAdapter1::GetDesc1`（vtable 直呼び） |
| GPU 温度・ファン・クロック | NVAPI |
| GPU 電力 | NVML |
| プロセス | `Process` + `GetProcessTimes()` |
| AppBar | `SHAppBarMessage()` |
| 見た目（Acrylic・ダーク） | `DwmSetWindowAttribute()` |

## 依存関係の方針

直接の外部 NuGet 依存は `Monitor.Optional.Lhm` が参照する **`LibreHardwareMonitorLib` 0.9.6（MPL-2.0）の 1 つだけ**。
他のプロジェクト（`Monitor.Core` / `Monitor.Windows` / `Monitor.Vendors.Nvidia` / `Monitor.App`）は外部 NuGet や `System.Management`（WMI）を直接使わず、Windows 標準 DLL とベンダー DLL への P/Invoke だけで完結している（なお `LibreHardwareMonitorLib` 自体は推移的依存として `DiskInfoToolkit`・`HidSharp`・`RAMSPDToolkit-NDD`・`Mono.Posix.NETStandard`・`System.Management` 等を含む）。メモリのモジュール情報は SMBIOS を直接読み、ディスク情報は IOCTL で取っている。

これは「出所不明な依存を持ち込まない」ためと、WMI 経由の値がしばしば壊れている
（例: `Win32_VideoController.AdapterRAM` は 4GB で頭打ちになる）ためでもある。

## 設定とログ

| ファイル | パス |
| --- | --- |
| 設定 | `%LOCALAPPDATA%\WinMonSidebar\settings.json` |
| ログ | `%LOCALAPPDATA%\WinMonSidebar\app.log` |

```json
{
  "ThicknessDip": 340,
  "Edge": "Right",
  "ExpandedSections": {
    "cpu": true, "gpu": true, "memory": false, "memory-modules": false,
    "storage": true, "network": true, "network-all": false,
    "thermal": false, "process": true
  },
  "ShowAllDisks": true,
  "TopProcessCount": 8,
  "SensorAliases": {
    "Temperature #3": "VRM",
    "Fan #1": "CPU ファン",
    "Fan #2": "ケース前面"
  },
  "HiddenSensors": ["Temperature #3", "Temperature #6"]
}
```

`SensorAliases` は Super I/O の総称的なセンサー名を読める名前に差し替える。生の名前は起動時に
`app.log` へ `thermal: others = ...` / `thermal: fans = ...` として記録されるので、そこから拾う。
別名は表示だけでなく分類にも効き、`"VRM"` を含む名前を与えるとその値は「その他温度」ではなく
VRM の欄に入る。

`HiddenSensors` は表示しない温度センサーの一覧。生のセンサー名または LHM の識別子を指定する。
照合は大文字小文字を区別せず、別名適用前の名前で判定する。空欄は無視される（上限 128 件）。

`TopProcessCount` は `1`〜`16` の範囲にクランプされ、`Edge` に不正値が指定された場合は `"Right"` になる。`settings.json` の JSON が破損していた場合は `settings.json.bak` へ移動（古い `.bak` は上書き）してから既定値へフォールバックする。設定・ログの親ディレクトリからユーザープロファイル直下までの全パス成分（`WinMonSidebar`、`%LOCALAPPDATA%` とその祖先）と、最終ファイル・設定の `.tmp`・`.bak` がリパースポイント（ジャンクション／シンボリックリンク）なら読み書き・退避を拒否する。検証後から使用までの差し替え競合（TOCTOU）は防げない（B-19）。

`app.log` は非同期で書く。`AppLog.Write` は呼び出し元ではファイル I/O をせず、メモリ上の上限付きキュー（1024 件）に積むだけで、専用のバックグラウンドスレッド 1 本が書く。積みきれないときは古いものを捨て、捨てた件数を後で 1 行記録する。終了時（`OnExit` と `ProcessExit`）は残りを最大 1 秒だけ待って書き出す。設定の保存も、終了時は最大 2 秒だけ待ち、超えたらその旨をログに残して終了に進む（書き込みは一時ファイル→置き換えで、途中で壊れない）。

`app.log` は、読み書き共有で追記する（新旧のプロセスが同時に書いても片方を失わない）。書き込みに失敗したら短い間隔で再試行し、それでも書けなければ次に書けるときまで保持する（保持も上限付きで、超える分は古いものから捨てて件数を記録する）。

サイドバーを右クリックすると「最前面表示」「管理者で再起動」「幅をリセット」「終了」が出る。管理者として昇格しているときは「管理者で再起動」を出さない（温度欄の同じボタンも隠す）。

### 警告の遷移のログ

警告の発報・昇格・降格・解除を、`app.log` に 1 行ずつ残す（B-13）。通知（トースト）は出さない。
対象ごとに前のレベルを覚え、レベルが変わったときだけ書く（同じレベルの間は書かず、文字列も作らない）。
最初から正常な対象は書かない。

```
2026-12-06 10:00:00.000  alert: 発報 Storage disk #0 temperature (Samsung SSD 990) None→Caution value=71°C
2026-12-06 10:05:00.000  alert: 昇格 Storage disk #0 busy (WDC WD40EZAX) Caution→Critical value=100%
2026-12-06 10:09:00.000  alert: 降格 CPU Critical→Caution value=88.5°C
2026-12-06 10:12:00.000  alert: 解除 Storage volume C: capacity Caution→None value=84.2%
```

| 種別 | 対象 | 値 |
| --- | --- | --- |
| 発報 / 昇格 / 降格 / 解除 | `CPU`、`GPU`（core / hotspot の高い方）、`Memory commit`、`Thermal`（冷却異常）、`Storage disk #N temperature`、`Storage disk #N busy`（Busy 継続警告）、`Storage volume X: capacity`、`Storage network drive X:` | 温度は `°C`、Busy・コミット・使用率は `%`、取れない値や切断は `n/a` |

ストレージはディスク（物理ディスク番号と型番）、ボリューム（ドライブ文字）、ネットワークドライブごとに記録し、欄が折りたたまれていても書く。
計測が `—`（未取得）の間は観測しないので、その間のレベルは据え置き、復帰後に変わっていれば書く。

### Busy% の分布のログ

Busy 継続警告の解除条件（85% 未満が 15 秒続く）を見直すための判断用データとして、物理ディスクごとの Busy% の分布を `app.log` に残す（B-28）。警告の仕様と判定は変えない。約 1 時間（計測が進んだ時間）ごとと、終了時に、その区間の分を書いて数え直す。

```
2026-12-06 11:00:00.000  busy-distribution: disk #1 (WDC WD40EZAX) window=3600s 0-85=3400s 85-95=120s 95-99=50s 99+=30s hold-extensions=7
```

- `0-85` / `85-95` / `95-99` / `99+`: Busy% が各区間にいた秒数（下端を含む）。スリープ復帰などで間隔が空いた分は含めない。
- `hold-extensions`: 警告の解除待ち（85% 未満が続いていた）が、85〜95% の帯の 1 サンプルで 0 に戻された回数。連続して帯にいる間は 1 回と数える。この回数が多いほど、HDD の一瞬のスパイクで解除が延びている。
- 集計は固定長の配列に足すだけで、毎秒の経路では確保しない。データの無いディスクの行は書かない。

### 終了経路のログ

アプリが終了するときの経路を `app.log` に残す（B-30）。どれも終了時に 1 回だけ通る処理で書き、サンプリングの経路では書かない。再起動では新旧のプロセスのログが混ざるので、どの行にも `pid=` を付ける。

| 行 | 出るとき |
| --- | --- |
| `menu: 「終了」を選択` / `menu: 「管理者で再起動」を選択 source=menu\|button elevated=...` | 右クリックメニューやボタンを選んだとき |
| `restart: 管理者での起動に失敗したため継続する exception=...` | UAC のキャンセルなどで新しいプロセスを起動できなかったとき（アプリは動き続ける） |
| `startup: 既に起動中のインスタンスがミューテックスを保持しているため終了する（15 秒待機後）` | 多重起動の判定で抜けるとき（`startup: begin` より前） |
| `exit: SessionEnding reason=Logoff\|Shutdown` | ログオフやシャットダウンでセッションが終わるとき |
| `window: <メッセージ> received wParam=... lParam=... origin=... shutdownReason=...` | ウィンドウが `WM_CLOSE` / `WM_SYSCOMMAND(SC_CLOSE)` / `WM_QUERYENDSESSION` / `WM_ENDSESSION` / `WM_DESTROY` を受け取ったとき。セッションの終了では `flags=shutdown\|logoff\|closeapp\|critical` も出す |
| `window: SidebarWindow OnClosing cancel=... shutdownReason=...` / `window: SidebarWindow OnClosed shutdownReason=...` | ウィンドウを閉じる処理の開始と完了 |
| `exit: OnExit pid=... code=<終了コード> reason=<経路>` | `Application.OnExit`（正常な終了処理） |
| `exit: ProcessExit pid=... onExit=passed\|not-passed reason=<経路>` | プロセスの終了直前。`not-passed` なら OnExit を通らずに終わった |

`reason` は最初に記録された経路で、`exit-menu`（メニューの「終了」）、`restart-as-admin`（管理者で再起動）、`mutex-not-acquired`（ミューテックスを取れなかった）、`startup-failure`（起動時の失敗）、`last-window-closed`（Shutdown を呼ぶ経路を通らずに最後のウィンドウが閉じた）、`session-ending`（セッションの終了）、`unknown`（どれにも当たらない）のどれか。

`WM_CLOSE` の送り主（プロセスやウィンドウ）は Win32 では取得できない。`origin` で分かるのは、別スレッド（他プロセスを含む）から `SendMessage` で送られたか（`other-thread`）、そうでないか（`same-thread-or-posted`）だけ。アプリ自身の `Shutdown()` でも `WM_CLOSE` は届くので、`shutdownReason` と合わせて読む。`shutdownReason=unknown` のまま `WM_CLOSE` が届き、`reason=last-window-closed` で終わっていれば、外から閉じられたことになる。昇格しているときは、UIPI により同じかそれ以上の整合性レベルのプロセスしか送れない。強制終了（TerminateProcess）やネイティブのクラッシュでは、どの行も出ない。

## 実装上の注意点

これらは自明でない上に、間違えたときの影響が大きい。

### AppBar の解除は必ず行う

`SHAppBarMessage(ABM_REMOVE)` を呼ばずにプロセスが終わると、**デスクトップの作業領域が
縮んだまま元に戻らない**。ユーザーの環境を壊すので、解除は多重の安全網で保証している。

- `WM_DESTROY`（`AppBarHost` のメッセージフック）
- `Window.OnClosed`
- `Application.SessionEnding`（ログオフ・シャットダウン）
- `AppDomain.ProcessExit`
- `AppDomain.UnhandledException`

`OnClosing` では解除**しない**。閉じる操作はキャンセルされうるため、そこで解除すると
「生きているのに領域を確保しないウィンドウ」が残ってしまう。

二重登録を防ぐため、名前付き Mutex `Global\WinMonSidebar_SingleInstance` で単一インスタンス化
している（AppBar が 2 つ登録されると作業領域が二重に削られる）。

解除時は `ABM_REMOVE` を最初に試み、例外時もタイマー停止・フック解除を続ける。
Dispatcher 外から呼ばれた場合、その Dispatcher に後片付けを予約し、実行までは参照を保持する。

計測の終了待機は `MetricsHubOptions.DisposeTimeout`（既定 2 秒）をループ停止と全プロバイダ破棄の合計期限とする。
期限を過ぎても初期化・Sample の実行中には破棄せず、ループ完了後に一度だけバックグラウンドで破棄する。
GPU の PDH クエリ初期化と LHM のオープン・初期走査の一時的な失敗は、サンプル時に再試行を予約する。
待機間隔は初回 30 秒、次は 60 秒、以後は最大 120 秒（失敗完了時からの実時間）。再試行は
プロバイダ所有のバックグラウンド処理で 1 本ずつ行い、その間もサンプリングレーンは待たない。
待機・再試行中は対応するソースの取得失敗として扱い、B-02 と同じく 3 回連続失敗で「—」にし、
取得成功で戻す。ログは既存のヘルス判定から失敗開始時と回復時に各 1 回だけ出力する。
GPU カウンターの明示的な不存在、LHM の非昇格・正常走査後のセンサーなしは従来の未対応表示のまま再試行しない。
終了開始時に予約中の再試行を止め、実行中の初期化と破棄は同じ排他制御で直列化する。
再試行処理自体の停止が長引いた場合も、B-15 の期限後に所有権を維持して後片付けを続ける。

NVIDIA の追加センサー（温度・ファン・クロック等、NVAPI）の初期化が一時的に失敗した場合は、GPU の PDH 本体
（使用率・VRAM）は止めず作り直さず、PDH 本体が使える状態になってから追加センサーの初期化だけを同じ間隔
（30 秒→60 秒→最大 120 秒）でバックグラウンド再試行する（B-22）。PDH 本体が未対応（`IsAvailable=false`）の
ときは、`Sample()` を直接呼んでも予約しない。待機中の GPU は取得成功のまま追加センサーの項目だけが空になり、
回復した次のサンプルから表示される。次のいずれかは未対応・非搭載として再試行しない。
- システムディレクトリに nvapi64.dll がない（属性の取得が FileNotFound / DirectoryNotFound になる。NVIDIA 以外の PC）
- nvapi64.dll が不正なイメージである、または `nvapi_QueryInterface` をエクスポートしていない
- 必須の入口 `NvAPI_Initialize` / `NvAPI_Unload` のどちらか（または両方）を解決できない（`NvAPI_Initialize` は呼ばない）
- 必須の `NvAPI_Initialize` / `NvAPI_EnumPhysicalGPUs` が `NVAPI_LIBRARY_NOT_FOUND`(-2) / `NVAPI_NO_IMPLEMENTATION`(-3) /
  `NVAPI_NVIDIA_DEVICE_NOT_FOUND`(-6) / `NVAPI_NOT_SUPPORTED`(-104) を返す
- GPU の列挙は成功したが 0 台

DLL の存在を確かめられない場合（アクセス拒否などの I/O エラー）、DLL はあるのに読み込めない場合（依存 DLL の
不足や DLL の初期化失敗）、そのほかの NVAPI エラー（-1、-4 など）、例外は、一時的な失敗として再試行する。
DLL と必須の入口（`NvAPI_Initialize` と `NvAPI_Unload`）を使える試行では、毎回 `NvAPI_Initialize` を実際に呼び、
初期化済みの状態はキャッシュしない。初期化に成功したのにセンサーを作れずに終わった試行は、その場で同じ
`NvAPI_Unload` を 1 回呼んで参照を返すため、解放が成功する限り、再試行を繰り返しても参照は増えない。センサーのインスタンスは
作られた時点の `NvAPI_Unload` を自分で持ち、破棄は並行して呼ばれても 1 回だけ行う。一度解決した関数ポインタは
後の試行で上書きしない。`NvAPI_Unload` 自体が失敗コード（`NVAPI_API_IN_USE` など）を返した場合の再試行はしない。
ログは一時的な失敗の開始時と回復時に各 1 行だけ、排他を手放してから記録する。
NVML（消費電力・電力上限）の初期化結果も同じく「未対応」と「一時的な失敗」に分ける。未対応は `nvml.dll` / 入口がない、`NVML_ERROR_LIBRARY_NOT_FOUND` / `NOT_SUPPORTED` / `FUNCTION_NOT_FOUND`、NVAPI とのデバイス数の不一致で、再試行しない。`DRIVER_NOT_LOADED` を含むそれ以外の失敗は（ドライバー再ロードで回復しうるため）一時的として、NVAPI のインスタンスを保ったまま NVML だけを 30 秒→60 秒→最大 120 秒の間隔でバックグラウンド再初期化する（サンプルは待たない。待機中は電力値だけ `null`）。再初期化は実行中に重ねて予約せず、`nvmlShutdown` に失敗した参照が残るあいだは次の `nvmlInit` をせず、終了開始（`StopInitializationRetries`）以降は新しい再初期化を始めない。成功した `nvmlInit` ごとに `nvmlShutdown` を 1 回呼び、Dispose は実行中の再初期化を待ってから解放する（B-24）。

破棄自体が停止しても終了待機は期限で戻る。アプリ自身が始める終了（メニューの「終了」・管理者で再起動・起動失敗）は `App.RequestShutdown` を通り、UI スレッドを同期で待たせずに Hub の終了（上限は同じ期限）と設定の保存（最大 2 秒）を待ってから `Shutdown` する（AppBar の解除は、そのあとのウィンドウのクローズで走る）。設定の保存が時間切れになったら、その保存を破棄の扱いにしてログに残し（以降、遅れて進んだ書き込みもファイルに書かない。新しいプロセスの設定を古い内容で上書きしないため）、`OnExit` では再び待たない。最後のウィンドウが閉じた・セッション終了など通らない経路では、`OnExit` が Hub の破棄を始めるだけで待たず、設定の保存を最大 2 秒だけ同期で待つ。永久停止した処理の回収やプロセス終了後の後片付けは保証しない（B-15）。

### フルスクリーン検出は ABN_FULLSCREENAPP だけに頼れない

サイドバーは常時最前面なので、フルスクリーンのアプリが出たら最背面へ降りる必要がある。
AppBar にはそのための通知 `ABN_FULLSCREENAPP` があるが、Windows 10/11 では取りこぼしがあり、
**ブラウザのフルスクリーン（YouTube など）では飛んでこないことがある**。通知だけを信じると
動画の上にサイドバーが乗ったままになる。

そのため 1 秒間隔で前面ウィンドウを自分で調べ、同じモニタの矩形を丸ごと覆っていれば
最前面を降ろす。フルスクリーンのウィンドウは作業領域ではなくモニタ全体を占めるので、
AppBar で領域を確保していてもモニタ矩形との比較で判定できる。デスクトップ（`Progman` /
`WorkerW`）とタスクバー（`Shell_TrayWnd`）は常に画面を覆っているため除外する。
`ABN_FULLSCREENAPP` を受け取ったときも同じ判定処理を通し、通知とポーリングで判断が
食い違わないようにしている。なお、ポーリング時のオーバーヘッドを抑えるため、シェル HWND や
除外クラス名、サイドバー自身のモニタ矩形などの不変情報はキャッシュし、ディスプレイ構成や
DPI、AppBar 位置の変更イベント時のみ無効化している（判定精度を保つため前面ウィンドウ矩形と
モニタの照会は毎秒行う）。

復帰時は、利用者が右クリックメニューで最前面表示を切っている場合に勝手に戻さないよう
`Window.Topmost` を見てから戻す。

### 管理者への昇格は単一インスタンス判定と競合する

「管理者で再起動」は `Process.Start(Verb = "runas")` で自分を起動し直し、元のインスタンスを
`Shutdown()` する。`Process.Start` は**プロセス生成の時点で戻る**一方、昇格した新プロセスが
.NET/WPF の起動を終えて単一インスタンス用ミューテックスに到達するまでには 1 秒近くかかる。
素直に「取れなければ即終了」と書くと、新旧どちらが先に到達するかがタイミング任せになり、
新プロセスが先だと「既に起動中」と誤判定して即終了 → 続いて旧プロセスも終了する。
症状は「UAC を承認したのにアプリが消える」または「昇格しないまま残る」。

そのため起動時は即諦めず、ミューテックスを最大 15 秒待ってから判断する（旧プロセスがミューテックスを手放すまでの待機枠は、Hub 2 秒 + 設定 2 秒（`ShutdownAsync`）+ 設定 2 秒（`OnExit` での再待機。時間切れで破棄していれば待たない）で最大 6 秒。ログの 1 秒 × 2 は手放したあと）。真の多重起動では
その待ち時間のあとに終了するだけ。

ミューテックスを開けずに `UnauthorizedAccessException`（昇格した側が作ったミューテックスを通常の権限から開けない場合）になったときも、素通りさせず「既に起動中」とみなす（B-31）。その間も最大 15 秒は開き直しを繰り返し、旧プロセスが終了すれば引き継げる。それ以外の理由でミューテックスを作れない異常な環境だけ、起動を優先する。将来センサーのホストを同じ exe で `--sensor-host` として昇格起動する場合は、この判定の対象外にする（`SingleInstanceGuard.IsExempt`）。

昇格した状態で「管理者で再起動」を選ぶと、UAC を出さずに新しいプロセスが起動する。そのうえで旧プロセスの終了が 15 秒を超えると、
新しいプロセスもミューテックスを取れずに終わり、2 つとも消える。そのため、昇格しているときは入口（右クリックメニューと
温度欄のボタン）を隠し、ハンドラでも無視する。ミューテックスを取れずに抜けるときは、`startup: begin` より前でも
`app.log` に 1 行残す（B-30）。「管理者で再起動」では、終了の開始を昇格プロセスの起動より前に一度だけ確保し（2 回目以降や別の入口からの押下は無視、ウィンドウの入力も止める）、UAC のキャンセルなどで起動に失敗したときは確保を取り消して操作を戻す。

### 座標は物理ピクセルで扱う

AppBar API が扱う矩形は物理ピクセル、WPF の `Window.Left/Top/Width/Height` は DIP。
混ぜると高 DPI 環境で位置がずれるため、位置決めは `GetDpiForWindow()` で DPI を取ってから
`SetWindowPos()` を物理ピクセルで直接呼んでいる。マニフェストで `PerMonitorV2` を宣言済み。

### ネットワークドライブでサンプリングを止めない

`GetDiskFreeSpaceExW` はネットワークドライブが不通のとき数十秒ブロックしうる。これを
サンプリングスレッドで行うとサイドバー全体が固まる。`VolumeProvider` は容量取得を別スレッドで
5 秒間隔に回し、`Sample()` は直前の結果のキャッシュを即座に返す。

管理者で動かすと、通常権限で割り当てたネットワークドライブは `DriveInfo.GetDrives()` に出ない。
プロセスが昇格しているとき（起動時に 1 回、トークンで判定）だけ、`HKCU\Network\<文字>` に記憶されている
接続先（`RemotePath`。形式は `\\サーバー\共有` で、後ろにフォルダーが続いてもよい。ドライブ文字は A〜Z の 1 文字）
のうち見えていない文字を補う。レジストリが表すのは「記憶されている接続先」で、現在その割り当てが有効かは
示さない（切断済みで記憶だけ残った割り当ても現れうる）。容量は割り当てたパスへ `GetDiskFreeSpaceExW` で直接読み、
ファイルシステム名は共有のルートで読む。補ったドライブは文字ごとに別タスクで読み、遅い UNC は次の更新へ
持ち越す（待つのは補完の UNC だけで、猶予は 2 秒。ほかのドライブは待たせない）。UNC の照会は、パスを正規化
（末尾の `\` を除く）し、比較は大文字小文字を区別しない形に揃えたうえで、ドライブ文字ごとに同時に 1 本まで。進行中の
あいだにパスが変わっても新しい照会は起動せず、終わった時点で最後に観測した記憶先と一致しなければ結果を捨て、次の更新で
新しいパスの照会を始める（レジストリを読めなかった回は消失とは扱わず、前回の記憶先を保つ）。更新の途中でも
500 ms 間隔で完了分と除去を公開する。補完先が変わった・消えた文字、または見えるドライブへ切り替わった文字は、旧共有の
キャッシュとログの状態を捨てる。補ったドライブの取得失敗（想定外のエラー・照会の例外）は、プロバイダ全体の失敗にせず、
その行の取得不能（`—`、切断の警告なし）と診断ログだけで表し、次の更新で再試行する（ほかのドライブの容量は `—` にならない）。
診断ログはロックの外で出す。
終了（Dispose）の後は、照会タスクの開始時の確認と結果の取り込み時の確認で、終了済みなら中止する（キュー済みで未開始の照会は Win32 を呼ばずに抜ける）。
ただし、終了前に開始を許可した照会（実行中の Win32 呼び出しを含む）と、終了前に組み立てたログは残りうる。

補ったドライブの容量取得が、アクセス拒否 5・ログオン失敗 1326・資格情報の競合 1219 など（認証系 10 コード）で
失敗したときは、切断の警告にせず容量を `—` とし、理由を `app.log` に失敗の開始時だけ 1 回記録する。5 は原因を
特定できない（資格情報のほか、共有の ACL の変更や署名検証の失敗でも出うる）ため、ログは「アクセス拒否」と中立に書く。
53・67・1231 などの不通と、接続拒否 1225・正常切断 1226・接続無効 1229・プロトコル/ポート到達不能 1233/1234・ホスト停止 1256 などの
接続障害は、切断として警告する。接続障害のコードは、見えているネットワークドライブにも同じく効く。

### 取得できない値は 0 ではなく null

`0°C` と「温度が取れない」を混同させないため、取得不能な値はすべて `double?` / `int?` の
`null` で表し、UI では `—` と表示する。

これは飾りではない。LibreHardwareMonitor は必要なカーネルモジュールが使えないとき、
例外を投げずに `0.00` を返す。PawnIO を入れる前の CPU パッケージ温度がまさにそれで、
未接続の Super I/O 入力や一部の古い SATA SSD も同じ値を返す。素通しすると画面に
「0.0°C」と表示され、正常値と区別が付かなくなる。そのためプロバイダ層で
0 以下と 150°C 超を取得不能として捨てている。

### サンプル取得失敗の診断

CPU のコア別使用率・クロック項目は厳密に判定し、1 コアでも無効ならサンプルを失敗にする（正常な `_Total` で覆い隠さない）。CPU コア別クロック取得 API の `PDH_CALC_NEGATIVE_DENOMINATOR`（`0x800007D6`）だけは詳細を省略し、全体クロックのベースクロック代替を許容する。負の時間基準・負の値など、ほかの API エラーは失敗のままとする。GPU は LUID ごとに判定し、同じアダプターに正常なエンジン項目が残る場合だけ一時的な項目エラーを許容する。観測されたアダプターのエンジンが全滅した場合や、以前取得できた専用メモリが取得できない場合は GPU 全体を失敗として前回値を保持し、無効項目だけでアダプターを削除しない。空配列・API/Collect の失敗、初回の PDH warm-up と、2 回まで前回値保持・3 回連続失敗で「—」の規則は変わらない。

メモリの PDH Collect が失敗した場合は、前回の scalar 値が読み取り成功でも採用しない。コミット量・上限は `GlobalMemoryStatusEx`、プール量は `GetPerformanceInfo` の値で代用する。代替できない内訳カウンターがある場合や Win32 の取得も失敗した場合は失敗サンプルとし、2 回まで前回値を保持、3 回連続失敗で「—」にする。ページファイル使用率の scalar も Collect 失敗時は破棄し、同じ収集に依存する wildcard 値からの一覧生成も行わない。Collect 失敗または使用率 scalar の読み取り失敗時にページファイル一覧の容量集計が使えない場合は失敗サンプルとする。初回の PDH warm-up と未搭載・未対応カウンターの扱いは変わらない。

`MetricsHub` の失敗開始ログには、CPU/GPU/メモリならカウンター名または Collect と PDH コード（アダプター単位の GPU 失敗はカウンター名と LUID、メモリの Win32 取得失敗は API 名）、ボリュームなら最初に失敗したドライブ文字・種別・Win32 コードまたは例外型を添える。ドライブ列挙自体の失敗は `drive enumeration/refresh` と記す。理由文字列は失敗開始時だけ生成し、継続中はログを繰り返さず回復時に連続失敗回数を記録する。ボリュームの過去の長時間失敗の原因は旧ログに詳細がなく未確定。

### PDH のカウンター名は英語で指定する

日本語 Windows でもカウンターを引けるよう、`PdhAddEnglishCounter` を使っている。
また GPU 使用率は 100 を超えうるので `PDH_FMT_NOCAP100` を指定している。

### プロバイダは例外を外に出さない

`Initialize()` / `Sample()` / `Dispose()` はいずれも例外を漏らさない。センサーが無い環境や
権限が足りない環境でも、その項目だけが `null` になってアプリ全体は動き続ける。

## 既知の制限

- **CPU 温度・マザーボード温度・ファン RPM には PawnIO のインストールと管理者起動の両方が要る。**
  どちらか欠けるとその欄は `—` になる。
- **Super I/O のセンサー名が総称的で、どれが VRM か特定できない。** 開発機の
  ASUS TUF GAMING B550-PLUS では `Temperature #2/#3/#4/#6` としか返ってこず、部位は
  ボードごとに違う。推測でラベルを付けると根拠なく断定することになるため、既定では
  そのまま「その他温度」に並べている。BIOS や他ツールと突き合わせて特定できたら
  `settings.json` の `SensorAliases` で名前を与えられる（"VRM" を含む名前にすれば
  VRM の欄に入る）。ファン名（`Fan #1`〜）も同様。
- ディスク温度は非管理者だと `IOCTL_STORAGE_QUERY_PROPERTY` に対応するドライブでしか取れない。
  古い SATA ドライブは `ERROR_INVALID_FUNCTION` を返す（開発機では 7 台中 4 台）。
  管理者起動なら LibreHardwareMonitor 側の SMART 経由でフォールバックし 6 台まで増えるが、
  それでも応答しない個体はある（開発機の INTEL SSDSC2CT120A3 は `0.0` を返すため取得不能扱い）。
- GPU の詳細（温度・ファン・電力）は NVIDIA のみ。AMD / Intel は未対応（`IGpuVendorSensors`
  を実装すれば差し込める設計にはなっている）。
- ネットワークインターフェースの列挙数が `Get-NetAdapter` より多い。IP Helper は Hyper-V の
  vSwitch 拡張アダプタや WAN Miniport の疑似インターフェースまで返すため。
- プロセス別のネットワーク使用量は未対応（ETW が必要）。
- マルチモニタ環境は未検証。実装上は対応しているが、開発機が 1 画面のため確認が取れていない。
- 管理者で動かしているとき、再ログオン後に残らない一時的なネットワークドライブの割り当て
  （`net use` に `/persistent:no` を付けたものなど）は `HKCU\Network` に無く、見えない。
- 管理者の側で SMB の認証が通らない、補ったネットワークドライブは、容量が取得不能（`—`）になる（切断の警告は出さない）。
- 補ったネットワークドライブでは、アクセス拒否（5）は原因を特定できないが切断の警告にしない。共有の ACL が変わった場合や
  署名検証の失敗でも 5 になりうるが、その場合も警告にならない（見えているドライブの 5 は従来どおり切断の警告）。
- `HKCU\Network` は「記憶されている接続先」で、切断済みの割り当ての記憶が残っていると、管理者では現れる
  （通常権限では現れない）。昇格していないときは補完しない。
- 警告の閾値（`AlertThresholds.cs`）は固定値で、`settings.json` から変更する機能は無い。

## ライセンス

MIT License（[LICENSE](LICENSE)）。サードパーティ製コンポーネントの表記は [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) を参照（`LibreHardwareMonitorLib` は MPL-2.0）。
