# バックログ

作成日: 2026-11-08（`92f2d27` 時点のコード調査に基づく）

- 優先度: **P1** = 早めに対処（不具合や停止につながる）、**P2** = 次に着手、**P3** = 余力があれば・要判断
- 規模: S（〜半日）/ M（1〜2日）/ L（それ以上）
- 行番号は調査時点の値。着手前に再確認すること。
- 制約: サイドバーの縦 1392px はすべて使い切っている。**行を追加する案はレイアウトの取捨選択が前提**。

## P1

### ~~B-01 サンプリングレーンが例外で黙って停止する~~ ✅ 対応済み（2026-11-08）
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.Core/MetricsHub.cs:142` の `_diskAlertTracker.Update(...)` が `SampleSafe` の外にある。`RunLoopAsync`（:115-126）は `OperationCanceledException` しか捕捉しない。
- 影響: tracker が想定外の例外を投げると fast lane（CPU/メモリ/ディスク/ネットワーク/GPU）が止まる。アプリは生きて見え、表示だけが固まる。例外は Dispose まで表に出ない。
- 対応案: 各レーンのループ本体を try/catch で囲んで継続させ、ログに残す（B-02 と合わせて進める）。

### ~~B-02 プロバイダの失敗が記録されず、「取得不能」と「0」の区別がつかない~~ ✅ 対応済み（2026-11-14）
- 対応: 全プロバイダで 2 回までは前回値、3 回連続失敗で「—」を表示し、成功時に復帰する。取得不能中は履歴を追加せず、警告も抑止する。
- 種別: 信頼性 / 規模: M
- 根拠: `MetricsHub.cs:249-264` `SampleSafe` の `catch { return fallback; }`。`TryInitialize` と `Publish` も例外を握りつぶす。Core から AppLog を参照できない。
- 影響: センサーやプロバイダが連続して失敗しても app.log に何も残らない。UI は Empty 値（0 など）を表示し続ける。
- 対応案: ログ用 callback を `MetricsHubOptions` に注入し、初回の失敗と連続失敗回数を記録する。取得不能時は UI に「—」を表示する。

### ~~B-03 展開/折りたたみのたびに UI スレッドで設定ファイルを同期書き込みする~~ ✅ 対応済み（2026-11-08）
- 種別: 信頼性・性能 / 規模: S
- 根拠: `src/Monitor.App/ViewModels/SidebarViewModel.cs:1549-1559` `SetExpanded` → `SettingsStore.Save`（`Settings/SettingsStore.cs:56-72`、WriteAllText + Move）。
- 影響: AV スキャン中などで書き込みが遅いと UI が引っかかる。トグルを連打すると何度も書き込む。
- 対応案: debounce したうえでバックグラウンド保存にする。

### ~~B-30 管理者起動後に、操作なしでアプリが終了した~~ ✅ 対応済み（2026-12-05）（原因は Orca worker 終了時の強制終了で、アプリの不具合ではない。終了ログと昇格時の再起動メニュー非表示は残す）
- 種別: 信頼性 / 規模: M
- 根拠（`1719d9e` で調査）:
  - 2026-12-05 18:10:00 に「管理者で再起動」で昇格して起動した。18:10:07 の `thermal:` を最後に app.log が止まり、18:14 にはプロセスがなかった。ユーザーはその間何も操作しておらず、右端の帯はすぐに消えた（AppBar の解除が走った）。
  - Application ログに `.NET Runtime` / `Application Error` / `Windows Error Reporting` の記録はない。`LocalDumps` があるのに `%LOCALAPPDATA%\CrashDumps` に Monitor.App のダンプもない。同じ PC で、11-14 の `UpsMonitor.App.exe`（.NET 10 の WPF アプリ）のクラッシュでは 3 つともそろっていたので、ネイティブのクラッシュでもマネージドの未処理例外でもない可能性が高い。
  - 非昇格で、B-25 の補完の UNC 照会（`GetDiskFreeSpaceExW` / `GetVolumeInformationW`）を 8 スレッドから約 5 万回、アプリと同じ構成の `MetricsHub` に Z: の補完を強制して 5 分、失敗する UNC と照会中の Dispose を 90 秒試したが、どれも再現しなかった。B-22 の NVAPI はデリゲートの向きがマネージド → ネイティブだけで、GC による回収や `Unload` 後の呼び出しの経路もない。
  - 終了経路が記録に残らなかった。`App.OnExit`（`src/Monitor.App/App.xaml.cs:163`）、メニューの「終了」と「管理者で再起動」（`Views/SidebarWindow.xaml.cs:42-95`）、ミューテックスを取れずに抜ける経路（`App.xaml.cs:67-70`、`startup: begin` より前）、`SessionEnding`、最後のウィンドウが閉じた場合のどれも、app.log に何も書かなかった。
  - 「管理者で再起動」のメニュー（`Views/SidebarWindow.xaml:17`）は昇格後も表示されていた。昇格した状態で選ぶと UAC を出さずに新しいプロセスを起動する。旧プロセスの終了が新しいプロセスのミューテックス待ち（5 秒）を超えると、2 つとも消え、ログには何も残らない。
- 結論（2026-12-05）: 原因はアプリではなく、Orca の worker が `Start-Process` で起動した Monitor.App が、worker の終了（terminal の released）と一緒に強制終了されていたこと。消えた 3 回はどれも worker が起動したインスタンスか、その子として「管理者で再起動」で立ち上がった昇格プロセスだった。B-25 と B-27 を含まない bc3bb89 でも通常権限のまま消えた。ユーザーが自分で起動し管理者で再起動したインスタンス（18:55 起動）は 10 分以上問題なく動いた。終了ログにも WER にも何も残らないのは、外から止められたときの消え方と一致する。以下の終了ログと昇格時のメニュー非表示は、そのまま残す。
- 影響: 常駐するサイドバーが知らないうちに消える。終了経路のログがないため、外部からの WM_CLOSE なのか、自前の終了経路なのかを切り分けられなかった。
- 対応（2026-12-05）: `ShutdownTrace` で終了経路を記録するようにした。`exit: OnExit` には終了コードと経路を `exit-menu` / `restart-as-admin` / `mutex-not-acquired` / `startup-failure` / `last-window-closed` / `session-ending` / `unknown` で残す（最初に記録した経路を正とする）。あわせて `exit: SessionEnding`、`exit: ProcessExit`（OnExit を通ったか）、ミューテックスを取れなかったこと、メニューの操作、ウィンドウの `OnClosing` / `OnClosed`、`WM_CLOSE` / `WM_SYSCOMMAND(SC_CLOSE)` / `WM_QUERYENDSESSION` / `WM_ENDSESSION` / `WM_DESTROY` の受信（パラメーターと、別スレッドから送られたか）も残す。昇格しているときは、右クリックメニューと温度欄の「管理者で再起動」を隠して押せなくし、ハンドラでも無視する。テストでは AppLog の出力先を一時フォルダへ差し替える。`B30ShutdownTraceTests` で検証。
- 参考（原因が worker 起因だったため不要になった切り分け手順。再発したときだけ使う）: 次に消えたら、app.log の `exit:` / `window:` の行で経路を見る。`window: WM_CLOSE ... origin=other-thread shutdownReason=unknown` のあとに `last-window-closed` で終わっていれば、外部（同じかそれ以上の整合性レベルのプロセス）からの WM_CLOSE。どの行も出ていなければ強制終了なので、`auditpol /set /subcategory:"Process Termination" /success:enable`（Security 4689 の終了コード）と `procdump -ma -e -t -w Monitor.App.exe`（昇格した端末で実行し、終了時にダンプを取る）で調べる。

## P2

### ~~B-04 Core の基盤ロジックにテストがない~~ ✅ 対応済み（2026-12-06）
- 対応（2026-12-06）: 残っていた MemoryProvider と NvidiaGpuSensors の直接テストを `MemoryProviderDirectTests`（物理メモリ・GetPerformanceInfo・ページファイルの取得を既存の注入口で差し替え、PDH なしのフォールバック経路で値・失敗と復帰・例外の握りつぶし・2 秒ごとの slow refresh・未対応/一時失敗の Initialize・Dispose を検証）と `NvidiaGpuSensorsNvmlTests`（`INvApiSession` / B-24 で足した `INvmlApi` を注入し、NVAPI/NVML の取得・分類・参照の釣り合いを検証）で追加した。本番の挙動は変えていない。
- 種別: テスト / 規模: M
- 対応（2026-11-20）: `net10.0` の `Monitor.Core.Tests` を新設し、既存と同じ MSTest でリングバッファの容量・周回・順序、履歴全9系列の値・取得不能時のスキップと復帰・温度保持、単位境界と丸め、容量・コミット・温度・冷却・ネットワークドライブ警告の境界を検証する。既存 App.Tests のテストは移動・複製しない。
- 根拠（着手前の記述。対応済みの内容は上の「対応」を参照）: `src/Monitor.Core/Collections/RingBuffer.cs:15-89`、`MetricsHistory.cs:64-92`、`Formatting/ByteFormatter.cs:15-110`、`Alerts/AlertEvaluator.cs:87-230` は直接の境界テストが未整備だった。一方、App.Tests の `MetricsAvailabilityTests.cs:74` に履歴の一部、`DiskBusyAlertTrackerTests.cs:50,95` に Busy 警告、`MetricsHubResilienceTests.cs:29,65,184,212` に例外・キャンセル・停止期限、`SettingsDebounceTests.cs:95,157,203` に設定、`ProviderAvailabilityTests.cs:23,123,148` に Volume / Network、`LhmAvailabilityTests.cs:19-105` に LHM のテストが既にある。着手前は MemoryProvider と NvidiaGpuSensors を直接検証するテストが無かった（GPU の factory テストは `GpuProviderTests.cs:12-97` にある）。
- 影響（着手前）: Core の主要な境界条件と B-01 / B-02 の既存回帰は検証されるが、Windows / NVIDIA 固有の残りの直接テストは未整備だった。
- 対応案（着手前。2026-12-06 に実施済み）: 残っていた MemoryProvider / NvidiaGpuSensors の直接テストは各連携プロジェクト側で、実機に依存しない取得経路の差し替えを検討して追加する。Core.Tests は Core のみを参照し、既存の App.Tests にある B-01 / B-02 回帰はそのまま維持する。

### ~~B-05 設定ファイルの入力を検証しない・破損時に全設定が消える~~ ✅ 対応済み（2026-11-15）
- 対応: `AppSettings.Normalize()` で `TopProcessCount`（`1`〜`16`）・`Edge`・`ThicknessDip`・各種コレクション（非 `null` 化、`HiddenSensors` の空欄除去と上限 128 件）を正規化。破損 JSON は古い `.bak` を上書きして移動する。設定・ログの親からユーザープロファイル直下までの全パス成分（`WinMonSidebar`・`%LOCALAPPDATA%`・その祖先）と最終ファイル・`.tmp`・`.bak` のリパースポイントを拒否する（A2）。検証から使用までの差し替え競合は未対応（B-19）。
- 種別: 信頼性 / 規模: S
- 根拠: `Settings/AppSettings.cs:19` `TopProcessCount` に上限がない（下限 1 のみ）。不正な `Edge` は黙って Right 扱い。JSON が壊れていると既定値に戻り、次の保存で上書きされる（`SettingsStore.cs:38`）。
- 影響: TopProcessCount を大きくすると 1392px を溢れる。ユーザー設定が気づかないうちに消える。
- 対応案: 値をクランプする。破損したファイルは `.bak` に退避する。

### ~~B-06 警告閾値を設定から変えられない~~ ✅ 対応済み（2026-12-06）
- 対応: `settings.json` の `AlertThresholds`（`AlertThresholdOverrides`。省略した項目は既定値）で、ドライブ空き容量・メモリのコミット・CPU/GPU 温度・マザーボード温度・ディスク温度の補い・ディスクの媒体（`Hdd` / `Ssd` / `Nvme`）ごとの温度の既定値と高 Busy 継続の閾値（注意・危険・解除の % と秒数）を上書きできる。起動時に 1 回だけ、既定値（`AlertThresholds` の定数）に重ねて読み取り専用の `AlertThresholdSet` に解決し（`AppSettings.ResolveAlertThresholds()` → `MetricsHubOptions.Thresholds`）、Hub の `DiskBusyAlertTracker` と `AlertSnapshotObserver`、`SidebarViewModel`（`MetricsHub.Thresholds` 経由）が使う。評価は `AlertEvaluator` の `AlertThresholdSet` を受けるオーバーロードで行い、評価のたびの辞書の引き直しと確保はない（`Evaluation_DoesNotAllocate`）。引数なしの従来のシグネチャは既定値で動く。検証は B-05 の作法に合わせ、数値でない値は無視して既定値、範囲外は範囲へ丸め、注意と危険が逆転した組は（組ごとに）既定値へ戻す。媒体は、バス種別が `NVMe` なら NVMe、SSD なら SSD、それ以外は HDD（既定値は 3 媒体で今までと同じ）。Busy% の分布のログ（B-28）の境界は設定を変えても動かさない。README の「設定とログ」（キーと既定値と範囲の表）と閾値表を更新した。実行中の変更は反映せず、再起動が要る。
- 種別: 機能 / 規模: M
- 根拠: `src/Monitor.Core/Alerts/AlertThresholds.cs:3-9`（コード自身が「未実装」と明記）、README:121-122・既知の制限、`docs/storage-sustained-busy-alert-design.md:101,275`。マザーボードの注意閾値は CPU と同じ値を暫定採用（`AlertThresholds.cs:52`）。
- 対応案: `AppSettings` に閾値の上書き項目を追加する（未指定なら現行の定数を使う）。ディスクは媒体種別ごとの既定値も検討する。

### ~~B-07 ホットパスに残っている毎秒/2 秒ごとのアロケーション~~ ✅ 対応済み（2026-12-06）
- 対応: まず `GC.GetAllocatedBytesForCurrentThread` で経路ごとに 1 回あたりの確保を測り（実機相当: 約 500 プロセス・ディスク 8 台・ボリューム 9 行・NIC 3 本、全セクション展開、値は毎秒変わる）、確保の多い順に減らした。対応前 → 対応後（Debug ビルド）: **プロセス一覧（2 秒ごと）901,163〜929,254 B → 604〜656 B**、メモリの 2 秒ごとの更新（圧縮メモリ・ページファイル）7,768 B → 584 B（速い経路は 264 B のまま）、ネットワーク（実機）4,392 B → 1,128 B、ディスク（8 台）1,352 B → 136 B（待機中）、**SidebarViewModel の更新（全展開）24,358 B → 1,889 B**（新しいプロセス一覧を含む更新 25,255 B → 2,429 B、新しい温度を含む更新 26,070 B → 2,472 B、値が変わらない更新 22,682 B → 56〜172 B）、**全折りたたみ 1,659 B → 117 B**（値が変わらない更新 1,658 B → 9 B）、ストレージのみ展開 17,185 B → 1,190 B。CPU 329〜344 B・GPU 712 B・メモリの速い経路 264 B・ボリュームの読み取り 32 B・ハブの公開 120 B は、スナップショット自体の確保なので変えていない。方法: (1) プロセス一覧を `Process.GetProcesses()` から `NtQuerySystemInformation(SystemProcessInformation)` の使い回しのネイティブバッファ（`SystemProcessTable`）へ、CPU 時間の取得を `SafeProcessHandle` から生のハンドルへ、前回値の辞書を 2 つの交互利用へ、上位 K 件の名前を前回と同じなら使い回しへ。メモリの圧縮メモリの探索（`GetProcessesByName`）も同じ一覧へ。(2) 表示文字列を、スタック上のバッファへ整形して `TextInterner`（内容が同じなら同じ文字列を返す固定長の表）で引き当てる方式へ（補間は、ボックス化しない専用のハンドラー `InternHandler`。BCL の `DefaultInterpolatedStringHandler` は JIT が最適化する前の間、値型を毎回ボックス化して、テストの確保量が実行順で揺れた）。`ByteFormatter` の全関数、要約の `List` + `string.Join`、補間の `string.Create`、ストレージ行のバス種別・R/W・容量・ツールチップ・ネットワーク行（B-25 で補ったドライブの行を含む）に適用した。(3) スパークライン 8 本とディスク行の書き込み履歴を、公開中と予備の 2 本の交互利用へ（`MetricsHistory.Snapshot(series, reuse)`）。(4) 行のビューモデルの `PropertyChangedEventArgs` をプロパティ名ごとに使い回し、`IReadOnlyList` の `foreach` を添字の `for` へ。(5) ネットワークは行のコピーと列挙子をなくし、公開する配列を正確な長さにした。ディスクは前回と値が同じ物理ディスクのスナップショットを使い回し、ページファイルは内容が同じなら前回のリストを返す。表示は変えていない（従来の `ByteFormatter` との一致を約 16,000 の値で、VM の要約・行の文字列を対応前のコードでも同じ結果になることを確認）。回帰テスト: `HotPathAllocationTests`（経路ごとの上限）と `TextInternerAndFormatterEquivalenceTests`。
- ゼロ境界での色の切り替え（B-27 から回された分）: 実際の WPF 要素（`StorageReadStyle` / `StorageBusyStyle` を当てた `TextBlock`）で測ると、ゼロと非ゼロが切り替わるときの増分は 1 つのトリガーあたり約 250 B（R と Busy の 2 本で約 500 B）で、非ゼロ同士の変化ではトリガーのバインドは動かない。`Foreground` を VM のブラシへ直接バインドする案は切り替え 1 回あたり約 1,280 B と大きかったので、DataTrigger のまま変えない（上限を `StorageRow_ZeroBoundaryColorTrigger_CostsLittle_AndIsSilentForNonZeroChanges` で固定）。
- 補ったドライブの行の整形（B-25 から回された分）: VM 側の行の整形（使用率・容量・ツールチップ・ラベル）は上の `TextInterner` で、値が変わらない間は確保しない（`SidebarViewModel_Apply_SuppliedNetworkDriveRows_AreNotReformattedWhileUnchanged`）。`VolumeProvider` の 5 秒ごとの更新そのものは別項目（B-33）。
- 残り: LibreHardwareMonitor の温度の取得（5 秒ごと・管理者のときだけ）はライブラリ内部の確保が支配的で手を付けていない。`MemoryProvider` の PDH フォールバック経路（`ReadPageFilesFallback`）の Dictionary と List は、通常の経路が失敗したときだけ通るので残した。ヘッダーの時刻（`HeaderTime`、毎秒 1 本）は毎秒値が変わる文字列なので残した。
- 種別: 性能 / 規模: S〜M
- 根拠（着手前に `dc58ec7` で再確認。行番号は着手時のもの）:
  - `Monitor.Windows/Providers/ProcessProvider.cs:113,117,180`（記載の 108,112,175 から移動）: `Process.GetProcesses()` に加え、Dictionary と List を毎回生成（2 秒ごと）
  - `NetworkProvider.cs:77`（記載の 57 から移動）: `new List<NetworkInterfaceSnapshot>()`。ほかに `foreach` による行のコピーと列挙子
  - `MemoryProvider.cs:472,541,550`（記載の 415,484,493 から移動）: List と Dictionary を生成。:372 の `GetProcessesByName("Memory Compression")` は 2 秒ごと（`RefreshSlowMetrics`）に呼ばれ、約 7.5 KB を確保していた
  - `SidebarViewModel.cs:703,760,1382,1560`（記載の 625,671,1152,1186,1341 から移動）: `new List<string>` + `string.Join` によるサマリ生成。前回値と比べて再生成を省く処理がない。実測では、ほかに履歴のコピー（スパークライン 8 本＋ディスク行の書き込み履歴で約 12 KB/秒）と、行ごとの整形が大半だった
  - `Monitor.App/Themes/Dark.xaml` のストレージ見出し行のゼロ値の色（`IsReadZero` / `IsWriteZero` / `IsBusyZero` のトリガー）: ゼロと非ゼロが切り替わるたびに、1 行・1 更新あたり数百 B（B-27 の再レビューで最大約 1,000 B）の確保が増える。定常の更新では増えない（B-27 参照）
- 備考: 直近コミット（`8805b50` / `ea51757`）の続き。

### ~~B-08 警告パルスがストレージだけにある~~ ✅ 対応済み（2026-11-27）
- 種別: 機能・保守性 / 規模: S〜M
- 根拠: 着手前（`c312493`）の `Themes/Dark.xaml:253-310` の `StorageDiskHeaderStyle` だけに Caution/Critical のストーリーボードがあり、`Controls/SectionExpander.cs:354-355` には色を変えるトリガーのみがあった。
- 影響: CPU/GPU/メモリ/温度の警告は動きがなく、見落としやすい。
- 対応: パルスの設定を物理ディスク行と共通化し、CPU・GPU・メモリ・ストレージ・温度の見出しに適用した。Windows のアニメーション効果に従い、警告レベルが変わると進行中のパルスを停止する。

### ~~B-16 未接続と思われるマザーボード温度センサーが表示される~~ ✅ 対応済み（2026-11-14）
- 種別: 機能 / 規模: S〜M
- 根拠: 2026-11-10 に実機（ASUS TUF GAMING B550-PLUS / Nuvoton NCT6798D、LHM 0.9.6）の全センサーを書き出したところ、`/lpc/nct6798d/0/temperature/3`（`Temperature #3`、約 93°C）と `/temperature/6`（`Temperature #6`、82.0°C）は数秒間ほとんど値が動かなかった。未接続の入力が出す値の可能性が高い（未確定。BIOS の温度表示と見比べれば確定できる）。これらは `OtherTemperatures` として温度セクションの「その他」に表示される（`SidebarViewModel.cs` の `ThermalOtherTemperatures`）。
- 影響: 実在しない高温が画面に出て、異常と誤解しやすい。`SensorAliases` で名前は変えられるが、行を隠す方法がない。
- 対応案: `AppSettings` に非表示にするセンサー名の一覧（例: `HiddenSensors`）を追加し、`LhmThermalProvider` で別名を当てる前の名前で除外する。行が減る方向の変更なので 1392px の高さには影響しない。
- 使用例: `"HiddenSensors": ["Temperature #3", "Temperature #6"]`

### ~~B-17 一時的な初期化失敗からプロバイダが自動復旧しない~~ ✅ 対応済み（2026-11-20）
- 対応: GPU の PDH クエリ失敗・カウンター追加の一時的エラーと LHM の Open/初期走査例外を、明示的な未対応・非搭載から分離。30 秒→60 秒→最大 120 秒でプロバイダ所有のバックグラウンド再初期化を予約する。待機中は B-02 の失敗サンプルとし、3 回連続で「—」、成功で復帰、ログは失敗開始・回復時だけ。初期化・Sample・Dispose を排他制御し、Hub 終了開始時に予約を停止する。復旧・未対応・上限付きバックオフ・待機サンプルの確保ゼロ・破棄競合・B-15 遅延破棄・ヘルスとログを GPU/LHM 双方でテスト。
- 種別: 信頼性 / 規模: M
- 根拠: `LhmThermalProvider.cs:84-88` の初期化失敗経路、`GpuProvider.cs:84-88 / 106-108` は初期化に失敗すると IsAvailable=false のままになる（行番号は B-02 再レビュー時点）。
- 影響: LHM のオープンや GPU の PDH 初期化が一時的に失敗した場合も、アプリを再起動するまで取得を再試行できない。
- 対応案: 未対応・非搭載と一時的な初期化失敗を区別し、後者だけを低頻度で再初期化する。B-02 のサンプル失敗判定とは別に、キャンセル・破棄・再登録の競合もテストする。

### ~~B-18 メモリの PDH 収集失敗時に古いコミット/プール値を使い続けることがある~~ ✅ 対応済み（2026-11-20）
- 対応: Collect 失敗時は scalar 読み取りを無効扱いにし、コミットは GlobalMemoryStatusEx、プールは GetPerformanceInfo の新しい値に切り替える。代替できない内訳・ページファイル使用率や Win32 の取得失敗は LastSampleFailed で通知する。初回 warm-up と任意カウンター欠落を失敗にしない規則を維持し、失敗理由はログ開始時だけ遅延生成する。実際の MemoryProvider.Sample に Collect 失敗と成功した古い scalar 値を注入する回帰テスト、および Hub の 2 回保持・3 回目取得不能・回復の統合テストを追加した。
- 再レビュー対応: `MemoryProvider.cs:238-256 / 522-538`（840bec4 時点）を確認し、Collect 失敗時のページファイル wildcard フォールバックを禁止した。Collect 成功でも使用率 scalar が失敗し容量集計で代替できない場合は失敗サンプルにし、warm-up 除外を維持する。プール・使用率 scalar のカウンター名と PDH コードも遅延診断に含め、実際の Sample と低速更新経路の回帰テストを追加した。
- 種別: 信頼性 / 規模: S
- 根拠: 着手前の `MemoryProvider.cs:170-179 / 183-184 / 209-210` で再確認。`Collect` が失敗しても scalar の `GetDouble` が前回の有効値を返すと、committedOk / limitOk / poolPagedOk が true のままになり、Win32 の代替値（CommitFallback / GetPerformanceInfo）が選ばれない。内訳カウンタ 6 本がすべて欠けると LastSampleFailed も false のまま。
- 影響: 稀な条件で、メモリのコミット量・プール量が古い値のまま「取れている」扱いで表示される。B-02 の 3 回連続失敗で「—」にする仕組み自体は正しく動く。
- 対応案: `!collected` のときは scalar 読み取りを無効扱いにして代替経路を選ぶ（代替もなければ失敗サンプルにする）。Collect 失敗＋古い値成功を注入する回帰テストを追加する。

### ~~B-19 設定・ログのパス検証後の差し替え競合を防げない~~ ✅ 対応済み（2026-12-06）（権限分離で UI を通常の権限にした。アプリ全体を管理者として起動したときだけは従来どおり残る）
- 種別: セキュリティ / 規模: M
- 根拠: 2026-11-15 の独立レビューで指摘された `src/Monitor.App/Settings/SettingsStore.cs:137,149,154,180`、`src/Monitor.App/Diagnostics/AppLog.cs:31,43,50`（レビュー時点。着手前に再確認）。属性検証の後でパス名による書き込み・移動・ログ追記を行う。
- 影響: 祖先・最終ファイル・一時・バックアップの静的なリンクを拒否しても、検証と使用の間に同一ユーザーの別プロセスがリンクへ差し替えると、管理者 UI が意図しない場所を書き換える可能性が残る。
- 対応案: 根本対応は A1（UI を管理者権限で常駐させず、必要な計測を権限分離する）。併せてディレクトリ・ファイルハンドルを起点とする再解析拒否・同一性検証・排他的な一時ファイル作成を設計し、設定・退避・ログへ一貫して適用する。
- 設計（2026-12-06）: `docs/privilege-separation-design.md` を作成した。UI は通常の権限で動かし、温度欄のボタンで同じ exe を `--sensor-host` で昇格して起動し、LHM の値だけを名前付きパイプで受け取る案 (a) を推奨する（Windows サービス (b)、タスク スケジューラー (c) と比較）。昇格したプロセスはファイルを読まず書かず、設定とログは通常の権限の UI だけが書くので、差し替え競合は権限の昇格につながらなくなり、ハンドルを起点にした検証は不要とする。根拠の行番号は `3e66be4` で再確認した（`SettingsStore.cs:154,155,164,184`、`AppLog.cs:44,58`）。移行は段階 0〜5（任意で 6）に分け、ユーザーの決定事項は設計書の §7 にまとめた。実装は未着手。
- 対応: 設計書の案 (a) を段階 0〜5 で実装した（2026-12-06）。UI は通常の権限で起動し、温度欄の「管理者で温度を取得」で、同じ exe を `--sensor-host` で昇格して起動する（`Program.Main` で分岐し、ホストは WPF に触れない）。センサー ホストは `LhmThermalProvider` だけを動かし、名前付きパイプ（UI がサーバー、128 ビットの乱数の名前、現在のユーザーの SID だけを許可し NETWORK を拒否する DACL、`FirstPipeInstance`）で値を送る。UI はクライアントの PID を、ホストはサーバーの PID と親の作成時刻を照合し、ホストは `Identification` で接続する。ホストはファイルを読まず書かず、設定は `Configure` で受け取り、ログは `Log` で UI へ送る。これで設定とログを書くのは通常の権限の UI だけになり、検証後の差し替えで得られる権限はなくなった（ハンドルを起点にした検証は不要と判断。設計書 §5.2）。UI 側の `RemoteThermalProvider` は §4.4 の表のとおり、ホストの失敗・初期化の再試行待ち・10 秒の無応答を B-02 の失敗（3 回で「—」）に、ホストの終了をすぐの「停止」（説明とボタン）にする。自動では起動し直さない。バージョンの不一致・見張り（60 秒）・終了コードのログ・Hello の時間切れを扱う。受信は接続ごとに 1 つの非同期のループで、フレームごとの確保は 0 B。右クリックの「管理者で再起動」と `RestartAsAdmin`・`ShutdownReason.RestartAsAdmin` を外した。アプリ全体を管理者として起動したときは、決定事項 5 の (i) に従い、同じプロセスの中で LHM を使い、B-25 の補完も残す（この経路だけは昇格した UI が設定とログを書くので、本項の競合が残る）。段階 0 の計測で、非昇格の `OpenProcess` が 520 件中 183 件拒否されると分かったため、プロセスの CPU 時間を `SYSTEM_PROCESS_INFORMATION` から読むように変えた（決定事項 7）。UAC と昇格したホストとの実機の通信は未確認（ユーザーに依頼）。README・AGENTS.md・設計書を更新した。 レビュー後の追加対応: Configure の別名・非表示をフレーム上限（64 KiB）に収まる分だけ送り（超過分は件数をログに残す）、ホストのログの制御文字を置き換え、ホストの入口で `Environment.Exit` して LHM のスレッドが残っても終了させ、別の管理者アカウントで UAC を承認した場合の制限と環境変数を引き継ぐ残余リスクを記した。

### ~~B-20 AppBar の登録解除を UI スレッド外から重ねて呼ぶと、再登録後のメッセージフックまで外れる~~ ✅ 対応済み（2026-12-06）
- 対応: 登録ごとに `Registration`（フック・タイマー・完了フラグ）を持たせた。フックは登録ごとに別のデリゲートで、後始末（タイマー停止とフック解除）は UI スレッドで 1 回だけ完了する。UI スレッド外の `Unregister` は登録を取り外して UI スレッドへ予約し（重ねて呼んでも 2 回目は登録が無く何も予約しない）、予約の実行前に `Register` されたら、新しい登録の前に前回の後始末を `Register` が先に済ませる。予約が遅れて実行されても完了済みなので何もしない。`AppBarCleanupTests` に「重複した解除の予約→再登録→予約の実行」の順のテスト（新しい登録のタイマーとフックが残る）ほかを追加し、`MetricsHubDisposeTests` に MetricsHub の終了処理（同時 DisposeAsync、Dispose 後の Start、例外を投げる Dispose）のテストを追加した。 レビュー後の追加対応: 解除は `Interlocked.CompareExchange` で解除しようとしている登録を指定して所有権を取り、取れた 1 回だけが `ABM_REMOVE` と後始末を行う（別の登録に替わっていたら何もしない）。`IsRegistered` は登録の有無から導く。解除の途中で再登録が入る順序のテストを追加した。
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.App/Shell/AppBarHost.cs:381,408`（2026-11-16 再レビュー時点。着手前に再確認）。UI スレッド外からの `Unregister` はフック解除を UI スレッドへ予約する。予約が実行される前に同じウィンドウを再登録すると、等価な `WndProc` デリゲートが 2 つになり、予約済みの 2 回の解除で新しい登録のフックも外れる。
- 影響: 現在のアプリは `AppBarWindow.OnSourceInitialized` で 1 回だけ登録し、再登録しないので発生しない。将来、再登録の経路を足すと、登録済みなのに位置・全画面・破棄の通知を受け取れなくなる。
- 対応案: 登録ごとに後始末の状態を持ち、UI スレッドで 1 回だけ完了させる。再登録の前に前回の後始末を済ませ、予約済みの処理は完了後なら何もしない。重複した解除の予約→再登録→実行の順のテストを足す。あわせて MetricsHub の終了処理のテスト（同時に呼ぶ DisposeAsync、Dispose 後の Start、例外を投げる Dispose）も補う。

### ~~B-21 CPU/GPU の一過性サンプル失敗とボリューム失敗の診断不足~~ ✅ 対応済み（2026-11-19）（CPU/GPU 誤判定と診断は対応済み、過去のボリューム長時間失敗の原因は新ログ待ち）
- 種別: 信頼性・診断 / 規模: M
- 根拠: B-02（1573337）以降の実ログで GPU 487 streak（1 回 452 / 2 回 33 / 3 回 1）、CPU 312 streak（1 回 311 / 2 回 1）、Volume 2 streak（3 回 / 706 回）を依頼時点で観測。GPU の提示総数は内訳合計 486 と 1 件異なり、作業時の読み取りでは GPU 開始 488 / 回復 487、CPU 開始・回復 313。着手前の `Native/PdhQuery.cs:178-183` は 1 項目のエラーを配列全体へ伝播し、`Providers/CpuProvider.cs:256` / `GpuProvider.cs:150,164` は全体失敗へ反映。Volume の `VolumeProvider.cs:248` はドライブ・コードを残さない。
- 影響: 通常動作中の GPU インスタンス変化や CPU クロック計算不能でも全セクションが前回値となり、3 回で「—」。旧版の Volume は約 1 時間「—」だが原因を追跡できない。
- 対応案: CPU 項目は厳密判定を維持し、コア別クロック API の `0x800007D6` だけ既知ベースクロックへ退避可能とする（D7/D8 などは失敗）。GPU は LUID ごとに正常エンジンが残る場合だけ一時項目エラーを許容し、エンジン全滅・以前取得できた専用メモリの欠落は全体失敗として前回値を保持する。失敗開始時に遅延評価の理由を記録する。
- 対応: 180 秒の read-only PDH 採取で GPU `CSTATUS_INVALID_DATA` 14 項目（1 サンプル）、CPU コア別クロック API `CALC_NEGATIVE_DENOMINATOR` 1 回を再現。Volume のドライブ・種別・Win32/例外型と CPU/GPU のカウンター・コードを失敗開始時だけ記録し、注入テストを追加。独立レビュー後に CPU の過剰な項目許容を撤回し、API 例外を D6 に限定、GPU 判定を LUID ごとに厳格化して、名前付きインスタンスのプロバイダ出力と実ボリュームレーンのログを回帰テストする。
- 残り: 88f6145 より前の Volume 3 回 / 706 回の原因は旧ログから確定できない。今後の再発時に新しい診断ログで確認する（本項目の修正・診断追加は完了）。

### ~~B-22 NVIDIA 追加センサーの初期化結果が未対応と一時失敗を区別しない~~ ✅ 対応済み（2026-11-29）
- 対応: 追加センサーのファクトリ契約を `GpuVendorSensorsResult`（使える / 未対応・非搭載 / 一時的な失敗）に変更した。未対応とするのは、システムディレクトリに nvapi64.dll がない場合（属性取得が FileNotFound / DirectoryNotFound）、不正イメージまたは `nvapi_QueryInterface` がない場合、必須の入口 `NvAPI_Initialize` / `NvAPI_Unload` のどちらか（または両方）を解決できない場合（このとき `NvAPI_Initialize` は呼ばない）、必須の Initialize / EnumPhysicalGPUs が `NVAPI_LIBRARY_NOT_FOUND`(-2) / `NVAPI_NO_IMPLEMENTATION`(-3) / `NVAPI_NVIDIA_DEVICE_NOT_FOUND`(-6) / `NVAPI_NOT_SUPPORTED`(-104) を返す場合（`nvapi_lite_common.h` で確認）、列挙成功で 0 台の場合だけ。存在を確かめられない場合（アクセス拒否などの I/O エラー）、DLL はあるのに読み込めない場合、それ以外の NVAPI エラー、例外は一時的な失敗とする（分類は純粋関数と、存在確認を注入した経路でテスト）。DLL と必須の入口（Unload を含む）を使える試行では毎回 `NvAPI_Initialize` を呼び（初期化済みのキャッシュは持たない）、初期化に成功したのにインスタンスを作れなかった試行は同じ `NvAPI_Unload` で参照を 1 回返す（解放が成功する限り参照は増えない）。インスタンスは作成時の `NvAPI_Unload` を持ち、Dispose は Interlocked で 1 回だけ行う。解決済みの関数ポインタは後の試行で上書きしない。`NvAPI_Unload` が失敗コード（`NVAPI_API_IN_USE` 等）を返した場合の再試行は対象外。Initialize / Unload の対応は注入可能な `INvApiSession` で各経路をテストした。GPU の PDH 本体は止めず作り直さず、PDH 本体が Ready（Unsupported のときは直接の `Sample()` でも予約しない）のあとに追加センサーだけを B-17 の `InitializationRetry`（別の Gate）で 30 秒→60 秒→最大 120 秒の間隔でバックグラウンド再試行する。待機中の GPU サンプルは成功扱いで追加センサーの項目は null、回復後の次のサンプルから温度などが出る。インスタンスは volatile で公開し、Dispose は実行中の追加センサー初期化を待ってから破棄する。`StopInitializationRetries` と Dispose で追加センサーの予約も止める。`app.log` には一時的な失敗の開始時と回復時だけを 1 行ずつ、どの排他も手放してから記録する（ファクトリはプロバイダに再入しない契約を XML ドキュメントに明記）。回復・未対応・バックオフ・PDH 再試行中の非重複・PDH 未対応時の非予約・待機中/回復後の確保・停止/破棄競合・Hub の期限切れ後の遅延破棄・ログを `GpuVendorSensorsRetryTests` で検証。独立レビュー（must-fix 1、should-fix 6、nit 1）と再レビュー（must-fix 1、should-fix 3、nit 1。公開 API を直接並行利用した場合のログ順序の nit は対象外）を反映済み。NVML の初期化失敗は対象外として B-24 に分けた。
- 種別: 信頼性 / 規模: M
- 根拠: `src/Monitor.Vendors.Nvidia/NvidiaGpuSensors.cs:88-97` の `TryCreate` は DLL 不在・GPU 非搭載と NVAPI 初期化失敗をすべて null にする。`src/Monitor.Windows/Providers/GpuProvider.cs:98-109` はその null を受け入れ、PDH が正常なら追加センサーの初期化を再試行しない（B-17 作業で確認）。
- 影響: GPU の使用率・VRAM は正常でも、起動時だけ NVAPI が失敗すると温度・ファン等はアプリ再起動まで欠落する可能性がある。
- 対応案: NVAPI/NVML の利用可否と初期化失敗を分類した契約を追加し、PDH 本体を停止・再初期化せず低頻度で追加センサーだけを再試行する。B-17 は LHM と GPU PDH 本体の初期化を対象とし、この任意センサーの契約変更は別途行う。

### ~~B-23 AlertLevelToBrushConverter の DoNothing によるテキスト黒化・警告解除漏れとストレージ行の表示崩れ~~ ✅ 対応済み（2026-11-24）
- 種別: 不具合・UI / 規模: S
- 根拠: `src/Monitor.App/Converters/AlertLevelToBrushConverter.cs:25-27` が `AlertLevel.None` 時に `Binding.DoNothing` を返していた。`TextBlock.Foreground` の初期バインディング時にローカル値が設定されずメタデータ既定値（黒: `#FF000000`）で描画され、また Caution/Critical から None への遷移時に前回の警告色が保持されていた。さらに `SidebarWindow.xaml:298-326` でバス種別列（54px）が Segoe UI 11px の "NVMe SSD"（約 53px）およびマージンに対して不足して "NVMe SSI" とクリップされ、R/W レート列と重なり、温度列（36px）も右端枠線に近接して窮屈だった。
- 影響: ストレージ行の温度や Busy 0% が暗色背景でほぼ黒色になり視認できない。警告解除後も Busy 0% が黄色/赤色のまま残る。バス種別の欠落や数値の重複が生じる。
- 対応案: `AlertLevelToBrushConverter` で None 時に正常時 Brush（既定 `SidebarForegroundBrush`、または `NormalBrush` / ConverterParameter）を返すよう改修し、サブテキスト用 `AlertLevelToSubTextBrushConverter`（`SidebarSubTextBrush`）を追加。ストレージ見出し行の列幅をバス種別 60px（マージン 4px）、読み書き 34px（マージン 4px）、Busy 34px（マージン 4px）、温度 39px（マージン 2px）に再配分し、モデル名列（*、約 113px）に吸収させてクリップと重なりを解消。回帰テストおよびオフスクリーン描画検証を追加。

### ~~B-25 管理者権限で動かすとネットワークドライブが表示されない~~ ✅ 対応済み（2026-12-05）
- 対応: プロセスが昇格しているときだけ（起動時に 1 回、トークンで判定。`VolumeProvider` のコンストラクターで注入可能）、`RefreshCoreAsync` が `DriveInfo.GetDrives()` に無い文字を `HKCU\Network\<文字>` に記憶されている `RemotePath` から補う。レジストリが表すのは記憶されている接続先で、現在の割り当てが有効かは示さない。文字は A〜Z の 1 文字、パスは `\\サーバー\共有`（後ろにフォルダー可）のみ通し、`\\?\`・`\\.\`・NUL・サーバー名/共有名が空のもの、またそれらに `/ : * ? " < > |` や制御文字を含むものは無視する。容量は割り当てたパスへ `GetDiskFreeSpaceExW`、ファイルシステム名は共有のルートへ `GetVolumeInformationW` で問い合わせる。補った UNC の状態（進行中の照会・ログ済み・最後に観測した記憶先・キャッシュの照会元）は 1 つのクラスにまとめ、`_cacheGate` の 1 つのロックの下でだけ読み書きする（Dispose も同じロックで `_disposed` を立てる。ログはロックの外で出す）。照会はドライブ文字ごとに同時に 1 本まで（パスは末尾 `\` を除いて正規化し、比較は `OrdinalIgnoreCase`）。進行中にパスが変わっても新しく起動せず、終わった時点で最後に観測した記憶先と一致しなければ結果を捨て、次の更新で新しいパスの照会を始める。照会タスクは開始時にロックを取って終了済みか確かめ、終了済みなら Win32 を呼ばない。レジストリを読めなかった回は消失とは扱わず前回の記憶先とキャッシュを保つ。猶予 2 秒（補完の UNC の待機にだけ適用し、可視ドライブのタスクは引き続き待つ）を超えたら今回の更新は UNC を残して終え、更新の途中でも 500 ms 間隔で完了分と行の除去を公開する（時間は `TimeProvider` を注入可能）。キャッシュは照会元（補完か見えているドライブか）と接続先が同じときだけ再利用する。補った文字の取得失敗（想定外のエラー・照会の例外）はプロバイダ全体の失敗にせず、その行の取得不能（`IsAuthFailed`、警告なし）と診断ログだけで表し、次の更新で再試行する。認証系の失敗（Win32 5 / 86 / 1219 / 1244 / 1326 / 1327 / 1330 / 1331 / 1385 / 1909）は `VolumeSnapshot.IsAuthFailed` で切断の警告にせず容量を `—` 表示、`app.log` に失敗の開始時だけ 1 回記録する（5 は原因を特定できないため「アクセス拒否」と中立に書く）。接続障害（1225 / 1226 / 1229 / 1233 / 1234 / 1256）は、見えているネットワークドライブも含め切断として警告する。不明なエラーは、見えているドライブでは従来どおり取得失敗とし既存キャッシュを保持する（補ったドライブでは取得不能の行で旧容量を上書きする）。終了（Dispose）後は、開始確認と取り込みの時点で終了済みなら中止する（終了前に開始を許可した照会とログは残りうる）。レジストリ読み取りは `ReadPersistentMappingsForTest`、UNC の Win32 結果は `QueryUncCapacityForTest`、UNC 読み取り全体は `ReadUncVolumeForTest` で差し替え可能（ドライブ列挙を差し替えたテストは実レジストリを読まない）。`B25ElevatedNetworkDriveTests` と `SidebarViewModelDetailGatingTests` の B25 テストで検証。
- 対応案: 昇格時だけ `HKCU\Network` の記憶先を UNC で補い、認証系の失敗は切断の警告にせず `—` 表示、不通と接続障害は切断として警告する。読み取りは文字ごとのタスクで次の更新へ持ち越せるようにし、完了分は更新の途中でも一定間隔で公開する。補完で増える行の整形コスト（文字列確保）は B-07 の範囲とし、今回は対象外。
- 種別: 不具合 / 規模: M
- 根拠: UAC の分割トークンにより、管理者のログオンセッションには通常権限で割り当てたネットワークドライブが見えない。`src/Monitor.Windows/Providers/VolumeProvider.cs:212`（対応前）の `RefreshCoreAsync` は `DriveInfo.GetDrives()` だけでドライブ文字を数えるため、通常権限なら出る Z:（`\\yuzu.local\...`）が管理者だと一覧に出ない。割り当ては再ログオン後も残るものとして `HKCU\Network\Z` に `RemotePath` で登録されている。`EnableLinkedConnections` は未設定で、Windows の設定は変えずにアプリ側で補うことにした。
- 影響: 常用している管理者起動では、ネットワークドライブの容量表示と切断警告が働かない。

### ~~B-27 ストレージ欄が見づらい~~ ✅ 対応済み（2026-12-05）
- 対応: 物理ディスク見出し行の警告を、行全体の枠から「左端の 3px マーカー（常に置き、警告中は Busy と温度の高い方の色）」と「原因の値のバッジ（Busy% と温度を細い角丸の枠で囲み、`BusyAlertLevel` / `TemperatureAlertLevel` を別々に見て原因のバッジだけを不透明な警告色の枠と文字色にする）」に変えた。発報時はマーカーと原因のバッジの枠を、共通の `AlertPulse` の Storyboard でパルスさせる（`ExitActions` で停止）。OS のアニメーション設定は `x:Static`（読み込み時の値の固定）ではなく静的プロパティへのバインド `{Binding Path=(SystemParameters.ClientAreaAnimation)}` で参照し、常駐中に無効にすればパルスが止まり、無効の間は始まらない（B-08 の `SectionExpander` の見出しのパルスも同じ仕組みに直した）。Busy 継続警告の解除待ち（発報中で今の Busy が 95% 未満）を `StorageRowViewModel.IsBusyAlertHolding` として区別し、Busy バッジの枠を破線にして数字を通常色に戻す（マーカーは警告色のまま、ツールチップは「高 Busy が継続（解除待ち）」）。解除待ちに入ったときは Busy のパルスを止め、出ただけでは始めない。ボリューム行の字下げにツリー線（├ / └）を描き、最後の子だけ └ にする（`IsLastInGroup` / `IsInDiskGroup`、構成が変わったときだけ通知。未解決ボリュームとネットワーク行には描かない）。あわせて、ゼロ値（R/W の「·」、Busy の「0%」）を暗い灰に沈め（色のトリガーは表示文字列ではなく bool の `IsReadZero` / `IsWriteZero` / `IsBusyZero` を見る）、使用率バーの通常色をオレンジから青灰（色は容量の警告のときだけ）、背面の書き込み履歴を不透明度 0.4 から 0.22、バス種別を 9.5px の暗い文字で列 60px から 50px（空いた幅を型番へ）、ドライブ文字を通常の太さ、見出し行の背景を `#08` から `#0D` にした（常に表示する見出しの背景で、警告用の半透明の背景の禁止の対象外）。行数・各行の高さ（ディスク行 18.63px、ボリューム行 15px）・欄の高さ（346px）・幅は変えていない（オフスクリーン描画のテストで確認）。新しいプロパティは bool だけで、値が変わったときだけ通知する。毎秒の経路の確保は、定常の更新では増えない（むしろ減る）: 非ゼロの値同士の変化（`12M`→`13M`）ではゼロ値の色のトリガー側のバインドが動かず、ディスク見出し行のツールチップは表示に使う値が変わったときだけ組み直す（解除待ちで `0%` のまま止まっている間は作らない。組み直しも中間の List・部分文字列・Join をやめ、変更前の実装との比較をテストで確認）。再レビューの計測（1 行・1 更新あたり、VM・色の切り替え・ツールチップを含む）では、R/W が非ゼロで変動する場合は B-27 着手前の 2,424 B に対し 1,928 B、解除待ちが続く場合は 1,712 B に対し 1,200 B に減った。一方、ゼロと非ゼロが切り替わるときは、ゼロの bool の通知と色の切り替えの分だけ増える。同じ計測で、警告なしで R/W と Busy がゼロ↔非ゼロを往復する場合は着手前より 532 B（2,944 B → 3,476 B）、危険を保持して 0%↔100% を往復する場合は 1,004 B（2,972 B → 3,976 B）増えた。値が変わったときだけ通知するという既存の方式に沿った状態変化のコストとして受け入れ、下げる余地は B-07 の範囲とする。独立レビュー（must-fix 3、should-fix 4、nit 1）を反映済みで、温度の降格時のパルスは B-29 に分けた。`StorageDiskRowAlertStyleTests`（実際の要素に発報→昇格→解除待ち→解除を流したクロックと `Opacity`、設定変更の追従を含む）、`StorageRowTreeAndHoldingTests`、`SectionExpanderAlertPulseTests` で検証。
- 種別: UI / 規模: M
- 根拠: 実機スクリーンショット（2026-12-05、8 台・9 ボリューム）の分析。(1) ディスクの型番もボリュームのドライブ文字も白の SemiBold で強弱がなく、見出し行の背景 `#08FFFFFF` はほぼ見えず、字下げも 13px だけで、どのボリュームがどのディスクに属するかを目で組み立て直す必要があった（`src/Monitor.App/Views/SidebarWindow.xaml:270-368`、対応前）。(2) ディスク行の Busy% とボリューム行の使用率% が、約 47px ずれた隣の列に同じ等幅・灰色で並び、Busy% には見出しもなかった。(3) 9 本の使用率バーが常時オレンジ（`DiskAccentBrush` `#F0A63A`、`src/Monitor.App/Themes/Dark.xaml:220-230`、対応前）で、注意の琥珀（`#F0C23C`）と色相が近く、動いていないディスクの R/W の「·」もオレンジやピンクの点として散らばり、琥珀の警告枠が色の多い画面に埋もれた。(4) 不透明度 0.4 の書き込み履歴が型番や同じピンクの書き込み値の下でにじんだ。(5) 型番の列は約 109px で `TOSHIBA MN08AC...` のように切れる一方、8 台すべてで「SATA HDD」「SATA SSD」に 60px を使っていた。(6) 行全体の枠（`Dark.xaml:253-300`、対応前）は「どの行か」は示すが「どの値が原因か」（Busy か温度か）を示さず、WDC 行は「Busy 0% なのに赤枠・赤字」と値と色が矛盾していた。後者は仕様どおりで、危険（99% 以上が 15 秒）発報後、解除（85% 未満が 15 秒、`src/Monitor.Core/Alerts/AlertThresholds.cs:63-70`）までレベルを保つ間に今の Busy が下がっている状態（`src/Monitor.Core/Alerts/DiskBusyAlertTracker.cs:149-176`）。文字色は警告の状態を、文字の内容は今の値を表していたため矛盾して見えた。
- 影響: 所属・値の意味・警告の原因が一目で分からず、警告に気づきにくい。解除待ちの「0% なのに赤」は不具合に見える。
- 対応案: 3 案（A 静かな表 / B 親子を見せる / C 原因を指す）を製品の XAML と同じ条件で描いて比較し、ユーザーが C 案に B 案のツリー線を足した形を選んだ。B 案の Busy メーター（下線に見える・毎秒の数値バインドが増える）と見出しの帯を明るくする変更は入れない。

### ~~B-31 昇格したインスタンスの動作中に通常の権限で起動すると、多重起動の判定を素通りしうる~~ ✅ 対応済み（2026-12-06）
- 対応: 判定を `SingleInstanceGuard`（`src/Monitor.App/SingleInstanceGuard.cs`）に切り出し、ミューテックスの作成で `UnauthorizedAccessException` になったときは「別の権限の既存インスタンスがある」とみなす。B-15 の引き継ぎを壊さないよう、拒否の間も最大 15 秒は 250ms 間隔で開き直し、旧プロセスが終了すれば取得し、待ち切れなければ `AlreadyRunning`（B-30 の `mutex-not-acquired` のログと終了理由は従来どおり残る）。それ以外の例外は従来どおり起動を優先する。ACL は付けず（高い整合性レベルのラベルが残るため同じユーザーでも書き込み権は付かない）、アクセス拒否の判定側で解決した。`--sensor-host` の引数は `IsExempt` で判定の対象外にできる（権限分離で使う）。`Acquire` にミューテックスの作成を注入でき、`B31SingleInstanceGuardTests` でアクセス拒否の継続・解消後の取得・他例外・保持中の 2 つ目・対象外の引数を確認。実機の昇格インスタンスとの重なりは未確認。
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.App/App.xaml.cs:53` の `new Mutex(false, @"Global\WinMonSidebar_SingleInstance")` は、既存のミューテックスを開けないと例外を投げる。昇格したインスタンスが作ったミューテックスは、昇格したトークンの既定の DACL と高い整合性レベルのラベルにより、通常の権限のプロセスからは `MUTEX_MODIFY_STATE` で開けない可能性が高い（`UnauthorizedAccessException`）。この例外は `App.xaml.cs:64-69` の `catch` で握られ、「ミューテックス自体が作れない異常な環境では、多重起動チェックより起動を優先する」経路に入る（2026-12-06、B-19 の設計の調査で発見。実機では未確認）。
- 影響: 管理者で常駐しているときに、誤って通常の権限でもう 1 つ起動すると、2 つ目も起動して AppBar を二重に登録し、作業領域が二重に削られうる。権限分離（B-19）の移行中に、古い昇格したインスタンスと新しい非昇格のインスタンスが重なる場合にも起こる。
- 対応案: まず実機で、昇格したインスタンスの動作中に通常の権限で起動したときの例外の型と `app.log` を確かめる。`UnauthorizedAccessException` は「別の権限のインスタンスが既にある」とみなして終了する（ログを残す）。あわせて、`MutexAcl.Create` で現在のユーザーの SID に許可を与えた DACL と中の整合性レベルのラベルを付けて作るかを検討する。テストは名前を差し替えたミューテックスで、アクセス拒否の経路を注入して確かめる。

## P3

### ~~B-09 SidebarViewModel が 1586 行の巨大クラス~~ ✅ 対応済み（2026-12-06）
- 対応: セクションごとの VM（`ViewModels/Sections/`。`CpuSectionViewModel`・`GpuSectionViewModel`・`MemorySectionViewModel`・`MemoryModulesSectionViewModel`（メモリの中の入れ子）・`StorageSectionViewModel`・`NetworkSectionViewModel`・`ThermalSectionViewModel`・`ProcessSectionViewModel`）に分けた。展開状態は基底の `SectionViewModel.IsExpanded` に共通化し（設定のキーへの保存、変わったときだけの通知と保存、展開時の最新スナップショットの即時反映は `OnExpandedChanged`）、ネットワークの「すべての NIC」も同じ `SetExpanded` を使う。見出しの `Summary`・`AlertLevel`・`PulseSuppressed`（B-29）も基底に置いた。Hub・閾値・設定・取得不能の情報源・スパークラインの交互の配列は `SidebarContext` で共有し、取得不能の情報源が変わったときの保持中の参照の破棄（モジュール・ページファイル・温度・プロセス）は各セクションの `OnAvailabilityChanged` に分けた。`SidebarViewModel` はスナップショットの配布とヘッダーの時刻だけを持つ（約 150 行）。XAML のバインディングは `{Binding Cpu.Summary}` のようにセクションを通す形に書き換えた。表示・挙動・警告（B-11・B-12・B-13・B-29）は変えておらず、確保の回帰テスト（`HotPathAllocationTests`）はそのまま通る（セクションの間の受け渡しは参照だけで確保しない）。パスの誤りは実行時に黙って空の表示になるので、SidebarWindow を全展開・全折りたたみで組み立ててデータバインディングのトレースにエラーが出ないことを確かめるテスト（`B09SectionBindingTests`）を足した。
- 種別: 保守性 / 規模: L
- 根拠: `SidebarViewModel.cs` が全セクションと展開状態を持っており、展開プロパティはセクションごとにほぼ同じコード。テストの `SidebarViewModelDetailGatingTests.cs` も 910 行ある。
- 対応案: セクションごとの VM に分割し、展開状態の扱いを共通化する。B-04 でテストを固めてから着手する。

### ~~B-10 巨大な Provider とマジックナンバー~~ ✅ 対応済み（2026-12-06）
- 対応（部分、2026-12-06）: 挙動と確保は変えず、効果の大きい範囲に絞った。(1) 使用率の丸め `Math.Clamp(x, 0.0, 100.0)`（6 つの Provider に 17 箇所）と、`DiskProvider` / `VolumeProvider` が個別に持っていた私的な `ClampPercent` を `Monitor.Windows.Providers.Percent`（`Clamp` / `Max`）に集め、使用率の計算の `100.0` も `Percent.Max` にした。(2) `MemoryProvider` のページファイル読み取り（情報クラス 18・`STATUS_INFO_LENGTH_MISMATCH`・初期バッファ 4096・再試行 6 回・`SYSTEM_PAGEFILE_INFORMATION` のオフセット 4 / 8 / 12 / 16 / 24・既定のページサイズ 4096・`WIN32_FIND_DATA` の 260 / 14）を名前付きの定数にした。(3) `GpuProvider` の PDH ステータス `0xC0000BB8` / `0xC0000BB9` を `PdhCStatusNoObject` / `PdhCStatusNoCounter` にした。(4) `NvidiaGpuSensors` のファン回転数の上限 20000・回転率 100・温度の範囲 0〜150・8.8 固定小数点の 256・mW→W と kHz→MHz の 1000・ドライバーバージョンの 100 を名前付きにした。(5) `ProcessProvider` の 100ns 刻み 10,000,000 を名前付きにした。サンプリング間隔（`MetricsHub.cs` の `MetricsHubOptions`）は着手時点で名前付きの既定値だったため対象外。`AppBarHost.cs` の `FullscreenPollInterval` は App 側で、W5 が UI を触っているため触れていない。
- 対応（残り、2026-12-06）: 巨大ファイルを `partial class` で分けた（挙動・確保は不変で、移したのはメソッドとネストした型だけ）。`MemoryProvider.cs` 788 行 → 442 行（ページファイル取得を `MemoryProvider.PageFile.cs` 284 行、P/Invoke 宣言と構造体を `MemoryProviderNative.cs` 76 行へ）。`GpuProvider.cs` 958 行 → 477 行（ベンダー固有センサーの初期化・再試行・統合を `GpuProvider.Vendor.cs` 282 行、PDH インスタンス名の解析と `AdapterAccumulator` を `GpuProvider.Parsing.cs` 222 行へ）。`NvidiaGpuSensors.cs` 1067 行 → 445 行（NVML の対応付け・再初期化を `NvidiaGpuSensors.Nvml.cs` 258 行、個別センサーの読み取りと妥当性の定数を `NvidiaGpuSensors.Readers.cs` 386 行へ）。SMBIOS は `MemoryProvider` ではなく別の場所にあり、同居していなかった。`NvidiaGpuSensors` の `try { ... } catch { return null; }`（20 箇所）は、呼ぶ NVAPI の関数・本体・失敗時の既定値がそれぞれ違い、共通化すると毎秒の読み取りでデリゲートやクロージャを経由する（確保を増やさない制約に反する）ため、まとめなかった。`PdhCStatus*` などの Win32 / PDH の定数を共有の場所に集めることも、使う箇所が 1 つずつのため見送った。
- 種別: 保守性 / 規模: M
- 根拠: MemoryProvider 704 行（SMBIOS・ページファイル・圧縮メモリが同居）、GpuProvider 641 行、NvidiaGpuSensors 600 行（catch 15 箇所）。サンプリング間隔（`MetricsHub.cs:11-22`）、`AppBarHost.cs:29` の `FullscreenPollInterval` などがコードに直書き。

### ~~B-11 使われていない設定項目（ShowAllDisks / 幅 / Edge）~~ ✅ 対応済み（2026-12-06）
- 種別: 保守性 / 規模: S
- 根拠: `AppSettings.cs:17` の `ShowAllDisks` は定義だけで、どこからも参照されていない。幅は `SidebarWindow.xaml.cs:27-31` で 340 に固定され、`ThicknessDip` は毎回上書きされる。Edge は読み込まれるが UI から変更できない。
- 対応案: 使うのか削除するのかを決める（要判断）。
- 対応: 使う方に決めた。幅は 340 / 380 / 420 / 480 px から右クリックメニューで選べ（広げる方向のみ。340 未満・不正値は 340 に丸める）、Edge は左右のみ（Top / Bottom は Right に丸める）で、端の変更は AppBar を登録し直す。`ShowAllDisks=false`（メニューの「ボリュームのないディスクを隠す」）はボリュームのない物理ディスクの見出し行を隠し、そのディスクの警告はセクション見出しに反映する。

### ~~B-12 Network / Process・使用率に警告がない~~ ✅ 対応済み（2026-12-06）（最小限。CPU/GPU の使用率そのものの警告は対象外）
- 対応（ユーザーの決定は「最小限」）: 既存セクションのアクセントバーと要約の色だけを使い、行は増やしていない。(1) **ネットワーク**: 使っていた物理のアダプター（有線 LAN・Wi-Fi）が 1 つ以上 Up だったあとで、物理のアダプターが 1 つも Up でない状態が 最初の切断の観測から 3 秒（経過時間）続いたら見出しを注意にし、要約を「リンク切断」にする（`NetworkLinkAlertTracker`。Hub の fast レーンがサンプルごとに判定し、レベルを `MetricsSnapshot.NetworkAlertLevel`（1 バイト）に載せる）。レベルは注意のみ: 抜線・機内モード・スリープ復帰などの意図した切断と区別できず、ネットワークドライブの切断と同じ扱いにそろえた。仮想のアダプター（`MIB_IF_ROW2` のハードウェアのフラグと、説明の文字列 `virtual` / `hyper-v` / `vmware` / `tap-` / `vpn` など）と、一度も Up になっていないアダプター（もともと切断）は対象外。別の物理アダプターが Up のままなら通信は続くので警告しない（有線が落ちて Wi-Fi が残る場合など）。間隔が 3 秒を超える（スリープ復帰）と切断の観測時間だけを数え直す（Up だった履歴と発報済みの状態は保つ）。(2) **プロセス**: 1 つのプロセスが 1 コア分（全体の % × 論理プロセッサ数）の 95% 以上を 30 秒続けたら見出しを注意にし、要約を「（名前）が CPU を占有」にする（`ProcessCpuAlertTracker`、`MetricsSnapshot.ProcessAlertLevel`。警告の原因（アダプター名・対象のプロセス）は `AlertDetails` として、レベルと同じ公開で確定し、B-13 の観測と UI にレベルとの組で渡す）。基準は「全体の 90%」ではなく「1 コア分」にした: 暴走したプロセスは 1 スレッドが 1 コアを使い切る形が典型で、16 スレッドでは全体の約 6% にしかならず、全体の 90% では見逃す。全体の 90% 以上は 1 コア分の基準に含まれる。95 は計測の量子化誤差（約 15.6ms 刻み）への余裕。発報後は閾値の 80% 未満まで維持する。危険は設けない。**プロセスの警告は既定で無効**（`ProcessCpu.Enabled=true` で有効）。有効にすると折りたたみ中も 2 秒ごとに計測する（B-07 の取り込み後の増加は、計測 1 回あたり約 40 B と候補 1 件あたり約 80 B。README ※6）。既定では従来どおり折りたたみ中は計測しない。しきい値は B-06 の設定（`AlertThresholds.ProcessCpu` / `NetworkLink`）に含めた。(3) 警告の遷移は B-13 のセクション単位の記録に入れた（`AlertSection.Network` / `Process`）。パルスは B-29 のルール（`NextPulseSuppressed`。発報と昇格だけ。取得不能と復帰の最初の更新では出さない）。トラッカーは毎秒・2 秒ごとの経路で確保しない（定常の更新の確保ゼロをテスト）。README の閾値表（※5・※6）・設定とログ・パフォーマンスの項を更新した。
- 種別: 機能 / 規模: M
- 根拠: AlertLevel を持つのは CPU/GPU/Memory/Storage/Thermal のみ（`SidebarWindow.xaml:42,70,145,257,473`）。CPU/GPU の警告は温度だけで、使用率に張り付いても警告しない。
- 対応案: 既存のアクセントバー/サマリ色を流用すれば行は増えない。何を異常とみなすかの定義が要る（要判断）。

### ~~B-13 警告の履歴・通知がない~~ ✅ 対応済み（2026-12-06）（最小限: 遷移のログだけ。通知は対象外）
- 対応（範囲の決定、2026-12-06）: ユーザーの決定は「最小限（遷移のログだけ。通知はしない）」。遷移のログ（`app.log`）で完了とする。**現行の仕組み**は、Hub が公開ごとに、公開を確定するロックの中でセクション単位（CPU・GPU・Memory・Storage・Thermal・Network・Process の 7 つ）の遷移を判定し（`AlertSnapshotObserver`）、書き込みは AppLog の非同期のキューに渡す（README「警告の遷移のログ」）。下の 2 つの「対応（過去の経緯）」は、そこに至るまでの記録で、個別のディスク単位・VM からの記録・同期のファイル I/O の記述は現行ではない。トースト・トレイなどの通知は作らず、この項目の対象外とした（通知を加えるならラッチと無効化の設定が要る、という設計書の指摘は変わらない。必要になったら新しい項目として起こす）。
- 対応（過去の経緯: 最初の実装、2026-12-06）: 警告の発報・昇格・降格・解除を `app.log` に 1 行ずつ記録する。`Monitor.Core.Alerts.AlertTransitionLog` が対象（CPU・GPU・Memory commit・Thermal・ディスクごとの温度と Busy 継続・ボリュームの空き容量・ネットワークドライブ）ごとに前のレベルを覚え、変わったときだけ文字列を作って書く（変わらないサンプルでは確保しない。キーは struct のタプル）。`SidebarViewModel` の各 `Apply*` から呼ぶ（ストレージは折りたたみ中も）。README「設定とログ」に書式を追記。トースト・トレイ通知は作らない（ラッチと無効化設定が要る、のまま）。
- 対応（過去の経緯: 再レビュー反映、2026-12-06）: 個別のディスク・センサーごとの追跡をやめ、セクション単位（CPU・GPU・Memory・Storage・Thermal。見出しの AlertLevel と同じ単位）の遷移だけを記録する形に単純化した。1 行はセクション・前後のレベル・原因（最高レベルの項目の名前と値）。評価と記録は `MetricsHub.Publish` の公開を確定するロックの中で 1 回だけ（`AlertSnapshotObserver`）行い、並行する公開でも公開順に判定する。取得不能のセクションは前のレベルを保ち、持たない計測は None とする。個別センサーの一時欠測でセクションのレベルが下がり得る点は、最小限の仕組みとして許容する。ログの書き込みは同期のファイル I/O のまま（W2 の AppLog の非同期化で解消する想定）で、量は閾値をまたぐときに限られる。
- 種別: 機能 / 規模: M
- 根拠: 警告は見出しの色変化だけで、トレイ・トースト・ログ・履歴のいずれもない。設計書 `storage-sustained-busy-alert-design.md:218` は「通知を加えるならラッチと無効化設定が必要」としている。
- 対応案: まず警告の遷移を app.log に記録するところから始める（B-02 のログ基盤を使う）。

### ~~B-14 UI 更新が DispatcherTimer によるポーリング~~ ✅ 対応済み（2026-12-06）
- 対応: 画面の更新を Hub の公開に合わせた。Hub は履歴を進めた公開（fast レーン）のあとにだけ `MetricsHub.HistoryAppended` を出す（公開したレーン自身が出すので、ほかのレーンの公開と取り違えない）。`SidebarViewModel` はそのたびに、UI スレッドへの反映を 1 回だけ予約する。予約は UI スレッドのメッセージ専用のウィンドウへの `PostMessage`（`UiThreadSignal`）で、送る側では確保しない。予約中（UI が追いついていない間）の公開は合体させ、反映のときに最新のスナップショットだけを読むので、公開が UI の処理を上回ってもキューに溜まらない（反映の前に予約を解くので、反映中の公開は次の 1 回になる。合図を積めなかったとき、破棄したとき、Dispatcher が終了したとき（積んであった合図が捨てられる場合を含む）は予約中のフラグを残さない）。ウィンドウのハンドルは、明示の破棄に加えて Dispatcher の終了の開始（`ShutdownStarted`）でも無効にし、送信と無効化を同じロックで直列にして、無効化のあとにウィンドウを壊す。破棄済みの（再利用されて別のウィンドウのものになりうる）ハンドルへは送らない。プロセス（2 秒ごと）・温度・ボリュームのレーンの公開は予約せず、次の fast の公開で一緒に反映する（以前のタイマーと同じく、画面の更新は 1 秒に 1 回）。時計のタイマーは見張りとして残し（1.25 秒。反映のたびに `Interval` の設定で期限を延ばす。Stop/Start は 1 回 約 440 B を確保するが、動作中の `Interval` の設定は確保しない）、公開が途切れたとき（起動直後・fast レーンの停止）だけ 1 秒ごとに時計を進めて最新のスナップショット（ほかのレーンの公開を含む）を反映する。
- 計測（実機の CPU・メモリ・ディスクのプロバイダで動かした Hub、全セクション展開、60 秒）: 公開から反映までの遅れはタイマーで平均 332〜922 ms（位相で変わる）、公開に合わせると平均 0 ms（最大 1 ms）。反映の回数はどちらも 1 秒に 1 回。確保（レビュー指摘への対応、2026-12-06）: 最初の実装の `Dispatcher.BeginInvoke` は、公開側に 1 回 約 360 B を足し、タイマーより 1 回 約 190 B 多かった（レビューの計測で 762 → 954 B）。予約を `PostMessage` に替え、別スレッドから 1 秒ごとに公開して UI が 1 件ずつ反映する同じ条件で、公開側と UI 側の合計は タイマー 1,331 B/回 → 公開駆動 877 B/回（2 回とも同じ値。公開側は両方 120 B で、増分はゼロ）。値の変わらない反映では UI 側は 1 回 140 B（合図の受け取りと時計）で、テストで上限を確かめている。
- 種別: 性能・保守性 / 規模: M / 確信度: 低
- 根拠: `SidebarViewModel.cs:69-78` は 1 秒間隔のタイマーで `_hub.Latest` を取りに行く。Hub の `SnapshotAvailable` はログ用途にしか使われていない（`App.xaml.cs:98`）。
- 影響: Hub のサンプル周期と位相がずれ、表示が最大 1 秒遅れる。体感で問題がなければ現状維持でよい。

### ~~B-15 終了時に UI スレッドを同期ブロックする~~ ✅ 対応済み（2026-12-06）（Hub の終了待機期限・安全な遅延破棄は先に対応済み）
- 対応（UI の同期待機）: `App.OnExit` の `DisposeAsync().GetAwaiter().GetResult()` をやめた。アプリ自身が始める終了（メニューの「終了」・管理者で再起動・起動失敗・起動前の未処理例外）は `App.RequestShutdown` を通り、Hub の `DisposeAsync`（待機の上限は従来どおり `DisposeTimeout` の 2 秒）と debounce 中の設定保存の書き出し（バックグラウンド、上限 2 秒）を `await` してから `Shutdown` を呼ぶ。時間切れの保存は破棄の扱いにしてログに残し、遅れて進んでもファイルに書かない。そのためウィンドウのクローズ（AppBar の解除、B-20 の後始末）はそのあとに走り、解除は従来どおり確実に走る。2 回目以降の呼び出しは何もしない。最後のウィンドウが閉じた・セッション終了など `RequestShutdown` を通らない経路では、`OnExit` が Hub の破棄を始めるだけで待たない（プロセス終了後の後片付けは保証しない）。設定の保存は `OnExit` に最後の書き出し（上限 2 秒。時間切れで破棄済みなら待たない）を残す。B-30 の終了ログ（`LogExit` など）は `OnExit` の先頭のまま。レビュー指摘への追加対応: (1) `AppLog` を非同期化した（`Write` は上限 1024 件のキューに積むだけ、書き込みは専用スレッド 1 本、あふれたら古いものを捨てて件数を 1 行記録、`OnExit` と `ProcessExit` で最大 1 秒の書き出し）。B-30 の閉じるログと `OnExit` のログがファイル I/O で止まらない。(2) 終了時の設定の書き出しに上限 2 秒を付け（`ShutdownAsync` と `OnExit`）、超えたらログに残して進む。`TryBeginShutdown` で入力を止める。(3) 「管理者で再起動」は終了の開始を `Process.Start` の前に確保し（失敗時は `CancelShutdown`）、単一インスタンスのミューテックス待ちを 5 秒から 15 秒にした。
- 対応: `MetricsHubOptions.DisposeTimeout`（既定 2 秒）をループ停止と全プロバイダ破棄を待つ合計期限とする。期限内に完了しない初期化・Sample があれば、完了後に一度だけ全プロバイダと CTS を破棄する。破棄自体が停止しても呼び出し元は期限で戻る。実行中のプロバイダとの並行破棄は行わず、初期化の間にもキャンセルを確認する（E4）。OS のスケジューリング遅延を除き Hub の待機は期限内。UI スレッドは同期で待たない（上の「対応（UI の同期待機）」）。永久停止した処理のリソース回収やプロセス終了後の後片付けは保証しない。
- 種別: 信頼性 / 規模: S / 確信度: 低
- 根拠: `App.xaml.cs:164` `DisposeAsync().GetAwaiter().GetResult()`。`VolumeProvider.cs:65` `_refreshTask?.Wait(2s)`。ネットワークドライブが応答しないと終了が遅れる。

### ~~B-24 NVML（電力値）の一時的な初期化失敗から復旧しない~~ ✅ 対応済み（2026-12-06）
- 対応: NVML の初期化結果を「未対応」（`nvml.dll` / 入口なし、`LIBRARY_NOT_FOUND` / `NOT_SUPPORTED` / `FUNCTION_NOT_FOUND`、NVAPI とのデバイス数不一致）と「一時的な失敗」（`DRIVER_NOT_LOADED` はドライバー再ロードで回復しうるため一時的に扱う）に分けた。一時的な失敗では NVAPI のインスタンスを保ち、NVML だけを 30 秒→60 秒→最大 120 秒で `Read()` 経由のバックグラウンドタスクが再初期化する（サンプルは待たない・通常のサンプルでは確保しない）。成功した `nvmlInit` ごとに `nvmlShutdown` を 1 回呼び、Dispose は `_nvmlGate` で実行中の再初期化を待ってから解放する。再試行は実行中に予約せず、ゲート内で期限を再確認してバックオフを飛ばさない。`nvmlShutdown` に失敗した参照が残るあいだは次の `nvmlInit` をしない。終了開始の通知（`StopInitializationRetries`）で新しい再初期化を始めない。`INvmlApi` を注入して `NvidiaGpuSensorsNvmlTests` で間隔・恒久扱い・Init/Shutdown と NVAPI の参照の釣り合い・Read が待たされないこと・Dispose 待ちを検証。
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.Vendors.Nvidia/NvidiaGpuSensors.cs:292-328` の `TryCreateNvml` は `nvmlInit` / `nvmlDeviceGetCount` / `nvmlDeviceGetHandleByIndex` の失敗と例外をすべて `(null, false)` にし、NVAPI 側の初期化が成功すると追加センサー全体は「使える」になるため、B-22 の再試行対象にもならない（B-22 再レビュー対応後の行番号、2026-11-29）。
- 影響: 起動時だけ NVML が失敗すると、温度・ファン・クロックは出るが消費電力・電力上限はアプリ再起動まで null のまま。
- 対応案: NVML の結果も「未対応（DLL なし・`NVML_ERROR_LIBRARY_NOT_FOUND` / `NVML_ERROR_DRIVER_NOT_LOADED` 等）」と一時失敗に分け、NVAPI のインスタンスを保ったまま NVML だけを低頻度で再初期化する。デバイス数不一致は恒久扱いのままでよいかも確認する。

### ~~B-26 ボリューム更新が同期ログの完了まで結果の公開と次回の更新を遅らせる~~ ✅ 対応済み（2026-12-06）
- 対応: `RefreshCoreAsync` は補ったドライブの取得不能ログを更新の途中では書かず、更新ごとのリストに溜める。結果の公開（途中公開・最後の `PublishCache`）のあとに `FlushLogs` でまとめて書く。書き出しはロックの外で行い、書く直前に `_disposed` を確認して終了後は出さない。ログの発生がない通常の更新ではリストを作らない。公開済みの行がログの時点で `Sample()` から見えることを `Log_IsWrittenAfterTheResultIsPublished_NotDuringTheRefresh` で検証。 レビュー後の追加対応: `AppLog` を非同期化したため（B-15 の項を参照）、本番のログ出力は更新タスクを止めない。ログの書き込みを止めても別ドライブの公開と次の更新が進むことを `StalledLogWriter_DoesNotDelayOtherDrivesOrTheNextRefresh` で、一括出力中の Dispose 後は残りを出さないことを `Dispose_DuringBatchLogging_SkipsTheRemainingLogs` で検証する（終了状態は 1 件ごとに確かめる）。
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.Windows/Providers/VolumeProvider.cs` の `RefreshCoreAsync` は、補ったドライブの取得不能を取り込んだあと `WriteLog()` で `_log` を同期的に呼んでから、結果を公開し次の完了結果を処理する。本番の `AppLog.Write`（`src/Monitor.App/Diagnostics/AppLog.cs`）は共有ロックを取りファイルへ同期で書き込む。B-25 の再レビューで確認した。
- 影響: ログの書き込みが遅いと、その間は別ドライブの取得済み結果も補完の取得不能の行も公開されず、次の容量更新も現在の更新タスクが戻るまで始まらない。`Sample()` はロックの外でログを出すため止まらない。アプリ全体のハングには当たらない。
- 対応案: ログを更新の途中では書かずに溜め、結果の公開（`PublishCache`）のあとにまとめて書く。または専用のキューとバックグラウンドの書き込みに渡す。

### B-28 Busy 継続警告の解除待ちが HDD の一瞬のスパイクで延びやすい（データの採取を開始（2026-12-06）、判断は未）
- 対応（部分、2026-12-06）: 仕様は変えずに判断用のデータを取り始めた。`DiskBusyAlertTracker` が物理ディスクごとに Busy% の 0〜85 / 85〜95 / 95〜99 / 99 以上の秒数と、解除待ちが 85〜95% の帯で 0 に戻された回数（`hold-extensions`）を固定長の配列で数え、約 1 時間ごとと終了時（`MetricsHub.DisposeAsync`）に `busy-distribution:` の行として `app.log` に書く（書式は README「設定とログ」）。ギャップ（スリープ復帰）の間隔と無効なサンプルは算入しない。レビュー反映で、Busy を取得できなかった秒（`DiskDeviceSnapshot.IsBusyMeasured`）は分布・延長の回数・解除の判定のいずれにも使わず、失敗中の累積間隔も数えない。番号が別のディスクに再利用されたとき、または 1 サンプルでも一覧から消えたときは元のディスクとして書いてから数え直す。終了時は、他の計測を待たない先行の書き出しに加え、高速レーンが最後のサンプルを取り込んだあとにも書き出す。残りは、ログの分布を見て、解除条件を変えるかを決めること（変える場合は下の対応案と README の閾値表 ※4、`docs/storage-sustained-busy-alert-design.md` の更新が要る）。
- 種別: 仕様 / 規模: S
- 根拠: `src/Monitor.Core/Alerts/DiskBusyAlertTracker.cs:149-168` は、解除の時間（`RecoveryDuration`）を 85% 未満のサンプルのときだけ進め、85% 以上（85〜95% の帯を含む）のサンプルでは 0 に戻す。HDD は少しランダム I/O が入るだけで 1 秒単位の Busy が 85% 以上に跳ねるため、スパイクのたびに解除までの 15 秒（`AlertThresholds.DiskBusyRecoveryDuration`）を数え直す。B-27 の分析で、実機の WDC WD40EZAX 行が Busy 0% の表示が続くのに危険の解除待ちのまま残っている状態として確認した。
- 影響: 負荷が実質的に引いたあとも、警告（B-27 以降は Busy バッジの破線と警告色のマーカー）が長く残りやすい。表示の矛盾は B-27 で解消したが、解除の遅さ自体は残る。
- 対応案: 85〜95% の帯では解除の時間を 0 に戻さず止めるだけにする、または解除判定を一定時間窓での 85% 未満の割合にする。閾値の仕様変更なので、実機のログで HDD の Busy の分布を見てから決める。README の閾値表 ※4 と `docs/storage-sustained-busy-alert-design.md` も合わせて更新する。

### ~~B-29 温度が危険から注意へ下がると注意のパルスが出る~~ ✅ 対応済み（2026-12-06）
- 対応: 前のレベルとの比較を添付ビヘイビア `AlertPulse`（`Level` / `IsSuppressed` / `IsArmed`）に置き、パルスの開始条件に `IsArmed` を足した。`Level` が変わったときだけ、上がった（発報・昇格）なら `IsArmed=true`、下がった（降格・解除）なら false にする。降格では前のパルスを `ExitActions` で止め、注意のパルスは始めず静的な注意色だけを示す。対象はストレージ行のマーカー（`AlertLevel`）と温度バッジ・Busy バッジ（`Dark.xaml`）、`SectionExpander` の見出し（`AlertLevel` の変更コールバックから同じ判定を呼ぶ）。Busy バッジは `IsSuppressed` を `IsBusyAlertHolding` に結び、解除待ちに入ると `IsArmed` が false になって、出ただけでは立たないため、解除待ちの間に OS のアニメーション設定を有効に戻しても隠れたパルスは始まらない。値が変わったときだけ動くので毎秒の確保は増えない。レビュー反映: 原因が Busy の解除待ちだけのマーカーとストレージ見出しもパルスを止める（`StorageRowViewModel.IsMarkerPulseSuppressed` / `SidebarViewModel.*PulseSuppressed`、抑止はレベルより先に更新して、解除待ちを抜けて同時に昇格する更新でも Busy バッジがパルスする）。要素の初期化（`AlertPulse.IsLive`、読み込み前）、各行・各セクションの最初の更新（初回実測）、取得不能（`—`）や個別の温度の欠測からの復帰の最初の更新は発報として扱わない。ストレージ見出しは、最高レベルを出している計測（ディスク温度・Busy・ボリューム容量）ごとに取得不能と復帰を判定し、別の計測が取得不能でも正常な計測の発報ではパルスする。`StorageDiskRowAlertStyleTests` に降格と解除待ち中の設定再有効化のテスト、`SectionExpanderAlertPulseTests` に見出しの降格のテストを追加。
- 種別: UI / 規模: S
- 根拠: `src/Monitor.App/Themes/Dark.xaml` の `StorageRowMarkerStyle` と `StorageTemperatureBadgeStyle` の注意のパルス（`MultiDataTrigger` の `EnterActions`）は、直前のレベルを区別せず注意に入ると始まる。Busy 継続警告は危険から注意へ下がらない（`src/Monitor.Core/Alerts/AlertEvaluator.cs:72-75`）が、温度は現在値を 2 つの閾値で評価する（`AlertEvaluator.DiskTemperature`、同ファイル :134）ため、危険→注意の降格が起こる。行全体の枠の時代（B-08）から同じ条件で、B-27 のマーカーと温度バッジに引き継いだ。B-27 の独立レビュー（should-fix 4）で、危険のクロックが止まると同時に注意のクロックが始まることを確認した。
- 影響: 温度だけで危険になったディスクが冷えて注意域へ戻る回復の局面で、新しい警告のようにパルスする。静的な色は正しい。設計書の「開始は None→注意、None/注意→危険の遷移」と食い違う。
- 同じ種類の論点（B-27 の再レビューの should-fix）: Busy 継続警告の解除待ちの間に OS のアニメーション設定を無効から有効に戻すと、Busy バッジのパルスの開始条件は解除待ちを見ないため、透明になっている実線の枠でパルスのクロックが始まる（解除待ちに入ったときの停止は再び走らない）。そのまま Busy が 95% 以上に戻ると、実線の枠が途中の不透明度（約 0.62）から見える。設定を戻したときに警告中の行で 1 回パルスが出ること自体は許容範囲とし、解除待ちの裏で始まる点だけを残件にする。前の状態を覚える対応（下の対応案）と合わせて、開始条件に解除待ちでないことを足すかを検討する。
- 対応案: 降格を区別するため、前のレベルを覚えておく必要がある。VM に「直前より上がった」ことを示す bool（例: 昇格・発報したサンプルでだけ立つ）を持たせてパルスの条件に足すか、行ごとの添付ビヘイビアで前の値と比べて Storyboard を始める。降格時は前のパルスを止め、静的な注意色だけを表示する。

### ~~B-32 NVML の電力値を GPU の台数だけで対応付けている~~ ✅ 対応済み（2026-12-06）
- 対応: PCI のバス番号で対応付ける。NVAPI 側は `NvAPI_GPU_GetBusId`（`0x1BE0B8E5`）を起動時に 1 回だけ全 GPU で読み（取れない GPU がある、または重複するときは識別子なし）、NVML 側は `nvmlDeviceGetPciInfo_v3`（`INvmlApi.GetPciBus`）で各デバイスの bus を読む。`TryInitNvml` は NVAPI の添字ごとに、同じ bus の NVML デバイスがちょうど 1 つあればそのハンドルを、なければ 0（電力 `null`）を置く（`PairByPciBus`）。識別子が取れるときは台数が違っても一致した分だけ使い、1 つも一致しなければ恒久的に未使用（取った参照は返す）。識別子が取れないとき（NVAPI 側が取れない・重複、NVML 側の PCI 情報が 1 台でも失敗）は従来どおり、台数が一致するときだけ列挙順で対応付ける。NVAPI・NVML とも 1 台のときは識別子を見ない（解釈の違いで電力を失わないため）。B-24 の再初期化は保持した NVAPI の bus で、そのときの NVML の列挙に対して対応付け直し、`nvmlInit` / `nvmlShutdown` の釣り合いは変わらない。ドメインは NVAPI から取れないため、bus だけで照合する（同じ bus のデバイスが複数ならその GPU は対応付けない）。この PC（NVAPI・NVML とも 1 台、bus=10 で一致）で両方の API が同じ値を返すことを確認した。複数 GPU の実機は未確認で、`NvidiaGpuSensorsNvmlTests` の偽の実装（順の逆転・識別子なし・一部失敗・不一致・重複・再初期化後の入れ替わり・1 台ずつ）で検証した。
- 対応（レビュー反映、2026-12-06）: (1) PCI 情報の入口の欠落（`EntryPointNotFoundException`）・`NOT_SUPPORTED` / `FUNCTION_NOT_FOUND` は「識別子なし」として台数一致の列挙順へ戻し、必須の入口がそろう NVML を恒久的に未対応にしない。(2) NVAPI 側のバス番号の重複は識別子なしにせず、曖昧な GPU の電力を `null` にする。NVML 側の重複も同じ。1 台ずつでも読めたバス番号が違えば対応付けない（読めないときは従来どおり）。(3) PCI 取得の一時的な失敗（`GPU_IS_LOST`・`UNKNOWN` など）は一時的な失敗として B-24 の再初期化で照合し直し、台数が一致していても列挙順で確定しない。ドメインは NVAPI から取れないため、ドメイン違いで候補が 1 台に見える場合は区別できない（限界）。
- 種別: 正確性 / 規模: M
- 根拠: `src/Monitor.Vendors.Nvidia/NvidiaGpuSensors.cs` の `TryInitNvml` は NVAPI と NVML のデバイス数が一致すれば、列挙順どおりに 1:1 で対応付ける。B-24 の再初期化は起動時の NVAPI 列挙に、のちの時点の NVML 列挙を組み合わせる。NVIDIA は NVML のインデックスが他の API と対応しない場合を明記し、PCI ID または UUID を推奨している。
- 影響: 複数の NVIDIA GPU で列挙順が異なると、温度と電力が別 GPU の組になる。単一 GPU の構成では起きない。実機で順が不一致になる構成は未確認。
- 対応案: `nvmlDeviceGetPciInfo` / UUID と NVAPI 側の PCI バス情報などの共通の識別子で照合し、照合できないときは電力を出さない。

### ~~B-33 VolumeProvider の更新（5 秒ごと）が 1 回あたり約 10 KB を確保する~~ ✅ 対応済み（2026-12-06）
- 対応: ドライブごとの `Task.Run` と、完了のたびに全タスクを登録し直す `Task.WhenAny`（待機リストの再作成を含む）をやめ、読み取りをスレッドプールの作業項目（`IThreadPoolWorkItem`）にして、完了・tick・猶予・取り消しを 1 本の `Channel` に通知として届ける形にした。tick と猶予は `TimeProvider.CreateTimer` の単発タイマー（tick は `Change` で張り直し、更新の最後に Dispose）で、取り消しは `UnsafeRegister`。作業用の辞書・集合・リスト・チャネル・作業項目は `RefreshScratch` にまとめて更新をまたいで使い回す（同時に 1 つの更新だけが持つ。取り消しで読み取りが走ったまま抜けたときは捨てる。前の更新から遅れて届いた通知は、更新ごとの識別子で捨てる）。結果の並べ替えは `OrderBy` をやめて配列の整列、`Keys.ToArray()` / `ToArray()` による一時配列と `foreach` の列挙子は index・struct 列挙に、`HKCU\Network` の読み取り先は 2 本の辞書の入れ替えにした。本番の読み取りでは、`GetVolumeInformationW` の `StringBuilder` 2 本（ドライブ 1 本あたり約 1.2 KB）をスタックの `char` バッファ（`LibraryImport`）に、ドライブ列挙を `DriveInfo.GetDrives()` から `Environment.GetLogicalDrives()` にした。B-25 / B-26 の途中公開・猶予・競合・ログの規則とテストはそのまま通る。`VolumeProviderAllocationTests`（ドライブ 8 本・補完 1 本）で、1 回あたり 約 10,300 B → 約 1,300 B、約 11,900 B → 約 1,900 B（読み取りは注入）、上限は 3,000 B / 4,000 B。残り: 補った UNC の照会（`Task.Run` 1 本とクロージャ）とレジストリ読み取り（`ReadPersistentMappings` の `RegistryKey`・配列）は本番で確保が残る（昇格時のみ）。
- 対応（レビュー反映、2026-12-06）: B-33 の完了通知は照会（`UncRead`）1 本につき 1 回だけ登録し（`Watched`）、宛先の更新は `Target` で持ち替える。更新を終えるときに宛先を外し、進行中の照会が次の更新へ持ち越されても通知は増えない。次の更新で既に完了していれば自分で届ける。`StalledUncRead_RegistersOneCompletionNotification_AcrossRefreshes` で検証。
- 種別: 性能 / 規模: S〜M
- 根拠: B-07 の計測（`GC.GetTotalAllocatedBytes`、ドライブ 8 本、読み取りは注入）で、`VolumeProvider.RefreshAsync` 1 回あたり約 10,100 B、補ったネットワークドライブ 1 本を加えると約 12,100 B。ドライブごとの `Task.Run`、`Task.WhenAny` の待機リスト（ループのたびに作る `List<Task>`）、`Task.Delay` の再作成、作業用の Dictionary と List、結果の並べ替えが主な内訳（`src/Monitor.Windows/Providers/VolumeProvider.cs` の `RefreshCoreAsync`、着手時の :330-470 付近）。
- 影響: 1 秒あたりに直すと約 2 KB で、B-07 前の SidebarViewModel の更新（約 24 KB/秒）より小さい。ただし常駐中は止まらない。更新は B-25 / B-26 の途中公開・猶予・競合の規則に依存するため、確保を減らすだけで挙動が変わらないことのテストが要る。
- 対応案: 待機用の `List<Task>` をループの外で使い回す、読み取りの結果を `Task` ではなくバッファへ書く、ドライブの内容が前回と同じなら前回のスナップショットを使い回す。B-25 / B-26 のテストを通しながら進める。

### ~~B-34 settings.json の 1 項目の型違いで、全設定が既定値に戻る~~ ✅ 対応済み（2026-12-06）
- 対応: `SettingsStore.Load` は、型が合わないとき（`JsonException`）、項目ごとにその項目だけを持つ最小の JSON を読めるかを確かめ、読めない項目だけを捨てて読み直す（入れ子は中の項目まで）。捨てた項目は `app.log` に残す。構文の壊れた JSON は従来どおり `.bak` へ退避する（B-05）。非有限の数（`1e309`）は未指定に戻す。
- 種別: 信頼性 / 規模: S
- 根拠: `src/Monitor.App/Settings/SettingsStore.cs` の `Load` は、`JsonSerializer.Deserialize` が `JsonException` を投げると（B-05）ファイル全体を `.bak` へ退避して既定値で起動する。値の型が違うだけ（例: B-06 で足した `AlertThresholds.CpuTemperature.Caution` に `"abc"` を書く）でも、読み込めた他の項目（展開状態・`SensorAliases` など）ごと失う。B-06 / B-12 の閾値の上書きを手書きするため、起こりやすくなった。
- 影響: 閾値の書き間違いで、ほかの設定も黙って既定値に戻る（`.bak` には残り、`app.log` に退避した旨は出る）。
- 対応案: 型が合わない項目だけを捨てて読み込む（`JsonConverter` で数値でない値を `null` にする、または項目ごとの読み込み）。範囲外・逆転は B-06 で丸め済みなので、型違いだけが残る。

### B-35 VolumeProvider の昇格時の更新（5 秒ごと）に、レジストリ読み取りと補完 UNC の確保が残る
- 補足: B-19 の権限分離で UI が非昇格になれば、昇格時だけ走る補完（`HKCU\Network` の読み取りと補った UNC の照会）自体が不要になる見込みで、そのときは本項も不要になる。
- 補足（2026-12-06）: B-19 で UI は通常の権限で動くようになり、ふだんの使い方では補完は走らない。ただし、アプリ全体を管理者として起動したとき（B-19 の決定事項 5 の (i)）のために補完を残したので、本項はその場合に限って残る。優先度は下がった。
- 種別: 性能 / 規模: S
- 根拠: B-33 で更新の待ち合わせとドライブの読み取りは確保をほぼなくしたが、昇格時（管理者）だけ走る `ReadPersistentMappings`（`RegistryKey` の列挙・`List` と配列・値の文字列）と、補った UNC の照会（文字ごとの `Task.Run` とクロージャ、`GetDiskFreeSpaceExW` 用のパス文字列）は毎回確保する。`TryGetNetworkPath`（`Marshal.AllocHGlobal` と文字列）もネットワークドライブごとに毎回呼ぶ。測定は読み取りを注入したため含まれない。
- 影響: 実機の常用（管理者）では更新 1 回あたり数 KB の確保が残る（B-33 前の約 10 KB より小さい）。
- 対応案: レジストリの記憶先は `RegistryKey` の変更通知（`RegNotifyChangeKeyValue`）か、前回と同じなら読み直さない間隔の延長にする。UNC の照会は、補完先が変わらない間は同じ作業項目を使い回す。ドライブの接続先は、種別が変わらない間は前回の文字列を使う。

### B-36 プロセス一覧のために、昇格時に SeDebugPrivilege を有効にしている
- 種別: セキュリティ / 規模: S
- 根拠: `src/Monitor.Windows/Providers/ProcessProvider.cs` の `Initialize` は、昇格しているときに `DebugPrivilege.TryEnable` を呼ぶ。B-07 で、.NET の `ProcessManager` が暗黙にしていた有効化を残し、`OpenProcess` が通る範囲を変えないためだった。B-19 で CPU 時間を `SYSTEM_PROCESS_INFORMATION` から読むようにし、`OpenProcess` を使わなくなった（2026-12-06）。
- 影響: アプリ全体を昇格して起動したとき（B-19 の決定事項 5 の (i)）、計測に要らない強い特権がプロセスに有効なまま残る。非昇格の通常の使い方には影響しない。
- 対応案: `Initialize` の有効化と `DebugPrivilege`、関連するテスト（`HotPathAllocationTests.ProcessProvider_Initialize_EnablesDebugPrivilegeOnlyWhenElevated`）を外す。メモリの「圧縮済み」など、ほかに特権に頼る計測がないことを確かめてから外す。

## README「既知の制限」に載っているもの（参考・優先度は付けない）
- GPU の詳細（温度・ファン・電力）は NVIDIA のみ対応。`IGpuVendorSensors` を実装すれば AMD/Intel も差し込める
- プロセス別のネットワーク使用量は未対応（ETW が必要）
- マルチモニタは未検証
- ~~ライセンスが未定（LibreHardwareMonitorLib は MPL-2.0）~~ ✅ MIT License（サードパーティ表記は THIRD-PARTY-NOTICES.md）に決定（2026-11-15）
