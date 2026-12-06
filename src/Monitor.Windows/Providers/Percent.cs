namespace Monitor.Windows.Providers;

/// <summary>プロバイダが出す使用率（0〜100 の %）の共通の扱い。以前は各プロバイダが
/// <c>Math.Clamp(x, 0.0, 100.0)</c> と同じ私的ヘルパーを個別に持っていた（B-10）。</summary>
internal static class Percent
{
    public const double Max = 100.0;

    /// <summary>0〜100 に丸める。NaN はそのまま返す（<see cref="Math.Clamp(double, double, double)"/> と同じ）。</summary>
    public static double Clamp(double value) => Math.Clamp(value, 0.0, Max);
}
