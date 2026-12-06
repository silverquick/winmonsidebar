namespace Monitor.Core.Alerts;

/// <summary>
/// 警告閾値の既定値（定数）。実際の判定は、これを既定として settings.json の上書き（<see cref="AlertThresholdOverrides"/>）を
/// 重ねた <see cref="AlertThresholdSet"/> を使う（B-06）。上書きが無い項目は、ここの値になる。
/// 各値の根拠はグループごとのコメントを参照。
/// </summary>
public static class AlertThresholds
{
    // ===== 枯渇: ドライブ空き容量 =====
    // 使用率(%)と絶対空き容量(GB)の AND 条件。片方だけでは実機で誤検知する:
    //   率だけだと 16TB HDD が 1.6TB 残した状態でも警告になってしまう（率は高いが実際は余裕がある）。
    //   絶対値だけだと 120GB SSD が 26% 空き（≒31GB）でも警告にならない（絶対値はまだ多いが実際は逼迫）。
    // 「率が高い」かつ「残りが実際に少ない」の両方が揃って初めて警告する。
    public const double DriveUsedPercentCaution = 90.0;
    public const double DriveFreeGbCaution = 32.0;
    public const double DriveUsedPercentCritical = 95.0;
    public const double DriveFreeGbCritical = 10.0;

    // ===== 枯渇: メモリコミット（使用/上限） =====
    public const double CommitPercentCaution = 85.0;
    public const double CommitPercentCritical = 95.0;

    // ===== 温度: CPU (Tctl/Tdie) =====
    public const double CpuTempCautionC = 85.0;
    public const double CpuTempCriticalC = 95.0;

    // ===== 温度: GPU コア =====
    public const double GpuCoreTempCautionC = 80.0;
    public const double GpuCoreTempCriticalC = 87.0;

    // ===== 温度: GPU ホットスポット =====
    public const double GpuHotspotTempCautionC = 95.0;
    public const double GpuHotspotTempCriticalC = 105.0;

    // ===== 温度: ディスク（ドライブ申告値が無い場合の既定値） =====
    // 実機確認では、臨界温度(CriticalTemperatureC)を申告するドライブは 7台中1台(NVMe)のみ、
    // 警告温度(WarningTemperatureC)は取得できた4台すべてで申告されていた。機種ごとに 55/60/70/84°C と
    // ばらつくため一律定数は使わず、AlertEvaluator.DiskTemperature で次の優先順位でフォールバックする:
    //   1. 申告された WarningTemperatureC / CriticalTemperatureC があればそれを使う。
    //   2. CriticalTemperatureC が無く WarningTemperatureC がある場合、危険側は
    //      「警告温度 + DiskTempCriticalFallbackMarginC」とする。
    //   3. どちらも申告が無い場合、IsSsd を見てこの既定値を使う。
    public const double DiskTempDefaultSsdCautionC = 70.0;
    public const double DiskTempDefaultSsdCriticalC = 80.0;
    public const double DiskTempDefaultHddCautionC = 55.0;
    public const double DiskTempDefaultHddCriticalC = 65.0;
    public const double DiskTempCriticalFallbackMarginC = 10.0;

    // ===== 障害: 冷却異常 =====
    // 表には「CPU またはマザーボード温度が注意域を超えている」とだけ指定があり、マザーボード側の
    // 「注意域」は表に無かったため、ここでの判断として CPU の注意閾値と同じ値を暫定採用する
    // （マザーボード温度専用の閾値表が無い以上、既存の CPU 閾値を流用するのが最も保守的）。
    public const double MotherboardTempCautionC = CpuTempCautionC;

    // ===== 観測警告: ディスク高 Busy 継続 =====
    // 瞬間的な高 Busy (100%) は大きなコピーや正常な高負荷でも発生するため障害を断定するものではないが、
    // 高負荷が継続している観測事実にすぐ気づけるようにする。
    // 初期値: Caution=95%以上が5秒継続、Critical=99%以上が15秒継続、解除=85%未満が15秒継続。
    // 1秒スパイク単発は除外しつつ、実質的な高負荷は数秒で検知できるようユーザー要望に合わせて短縮した
    // （当初は2分/10分の大幅な継続を要求していたが、実機確認で「反応が遅すぎる」と判断し短縮）。
    // 85〜95% は発報前なら継続を中断し、発報後ならレベルを維持するヒステリシス帯としてちらつきを防ぐ。
    public const double DiskBusyCautionPercent = 95.0;
    public static readonly TimeSpan DiskBusyCautionDuration = TimeSpan.FromSeconds(5);

    public const double DiskBusyCriticalPercent = 99.0;
    public static readonly TimeSpan DiskBusyCriticalDuration = TimeSpan.FromSeconds(15);

    public const double DiskBusyRecoveryPercent = 85.0;
    public static readonly TimeSpan DiskBusyRecoveryDuration = TimeSpan.FromSeconds(15);

    // ===== 観測警告: プロセスの CPU 張り付き（B-12） =====
    // 1 つのプロセスが 1 コア分（100%）近くを使い続けたら、プロセスのセクションを注意にする。
    // 基準を「CPU 全体の 90%」ではなく「1 コア分」にした理由: 暴走（無限ループ）したプロセスは通常 1 スレッドだけが
    // 1 コアを使い切り、全体では論理プロセッサ数の分の 1（16 スレッドで約 6%）にしかならない。全体の 90% を基準にすると
    // この典型的な張り付きを見逃す。逆に、1 コア分を超えて並列に使う負荷（ビルド・エンコード）も 1 コア分の基準を超えるので、
    // 全体 90% 以上は 1 コア分以上に含まれる（論理プロセッサ 2 つ以上のとき）。危険は設けない（高い CPU 使用は異常と断定できない）。
    // 値は「1 コア分を 100 とした %」で、既定は 95。カーネルの CPU 時間は約 15.6ms 刻みで、2 秒間隔の計測では張り付いた
    // スレッドでも 99% 前後に揺れるため、100 ちょうどにすると継続が途切れる。その誤差の余裕として 5% を見込む。
    // 継続は 30 秒（1 つのスパイクや短いビルドで鳴らさない）。発報後は、閾値の 80% を下回るまで維持する（境界でのちらつき防止）。
    public const double ProcessCpuCorePercent = 95.0;
    public static readonly TimeSpan ProcessCpuDuration = TimeSpan.FromSeconds(30);
    public const double ProcessCpuReleaseRatio = 0.8;

    // ===== 障害: ネットワークのリンク切断（B-12） =====
    // 使っていた物理アダプターがすべて落ちたら注意にする。レベルは注意だけ（危険は設けない）: 抜線・機内モード・
    // スリープ復帰などの意図した切断と区別できず、ネットワークドライブの切断（障害・注意）と同じ扱いにそろえるため。
    // 一瞬の切れ（ローミング）では鳴らさないよう、切断を最初に観測した時点からこの時間だけ落ちていたら発報する
    // （サンプル数ではなく経過時間で数える。サンプルの間隔が揺れても 3 秒未満では発報しない）。
    public static readonly TimeSpan NetworkLinkDownDuration = TimeSpan.FromSeconds(3);
}
