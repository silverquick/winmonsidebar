using System.Runtime.CompilerServices;
using Monitor.App.SensorHost;

namespace Monitor.App;

/// <summary>
/// exe の入口（B-19、§4.6）。引数に <c>--sensor-host</c> があればセンサー ホスト（昇格したプロセス）として動き、WPF の型には触れない。
/// それ以外は今までどおり <see cref="App"/> を作って UI として動く。<c>--sensor-host</c> を含むのにホストの引数として正しくなければ、
/// UI としては起動せず終了コード 2 で終わる（単一インスタンスの判定の対象外になる引数で UI を起動しない）。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (SensorHostArguments.IsSensorHost(args))
        {
            return RunSensorHost(args);
        }

        return RunUi();
    }

    // 別のメソッドに分け、ホストのときに WPF のアセンブリを読み込ませない。
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunSensorHost(string[] args) => SensorHostMain.Run(args);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunUi()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
