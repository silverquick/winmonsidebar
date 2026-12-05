using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Monitor.App.Tests;

/// <summary>
/// 警告パルスのテスト用の補助。OS のアニメーション表示設定（<see cref="SystemParameters.ClientAreaAnimation"/>）は
/// テストから OS 設定を変えずに切り替えられないため、WPF が設定変更（WM_SETTINGCHANGE）を受けたときと同じく、
/// キャッシュ済みの値を差し替えて <see cref="SystemParameters.StaticPropertyChanged"/> を発火させて模擬する。
/// 終了時（Dispose）は元の値に戻して再度通知する。テストは並列実行しない（アセンブリに Parallelize の指定なし）。
/// </summary>
internal sealed class ClientAreaAnimationOverride : IDisposable
{
    private static readonly FieldInfo CachedValueField =
        typeof(SystemParameters).GetField("_clientAreaAnimation", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("SystemParameters._clientAreaAnimation が見つからない（WPF の内部実装が変わった）");

    private static readonly FieldInfo StaticPropertyChangedField =
        typeof(SystemParameters).GetField(nameof(SystemParameters.StaticPropertyChanged), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("SystemParameters.StaticPropertyChanged の実体が見つからない（WPF の内部実装が変わった）");

    private readonly bool _original;

    public ClientAreaAnimationOverride(bool value)
    {
        // 先に getter を一度読み、キャッシュを有効にしてから値を差し替える（無効だと getter が OS から読み直す）。
        _original = SystemParameters.ClientAreaAnimation;
        Set(value);
    }

    public void Set(bool value)
    {
        CachedValueField.SetValue(null, value);
        var handler = (PropertyChangedEventHandler?)StaticPropertyChangedField.GetValue(null);
        handler?.Invoke(null, new PropertyChangedEventArgs(nameof(SystemParameters.ClientAreaAnimation)));
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
    }

    public void Dispose() => Set(_original);
}

internal static class AlertPulseTestSupport
{
    /// <summary>バインドとトリガーを反映する。</summary>
    public static void PumpBindings() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);

    /// <summary>Storyboard の開始・停止は、アニメーションのクロックの次のティックで状態（ClockState）に反映される。
    /// 描画を要求し、CompositionTarget.Rendering（ティックの後に発火する）が実際に 1 回発火するまで待つ（最大 1 秒）。</summary>
    public static void PumpFrame()
    {
        var frame = new DispatcherFrame();
        int renders = 0;
        EventHandler onRendering = (_, _) =>
        {
            if (++renders >= 1)
            {
                frame.Continue = false;
            }
        };
        var timeout = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Send, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        CompositionTarget.Rendering += onRendering;
        try
        {
            timeout.Start();
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
            CompositionTarget.Rendering -= onRendering;
        }
    }
}
