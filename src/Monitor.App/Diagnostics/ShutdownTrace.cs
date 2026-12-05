using System.Globalization;

namespace Monitor.App.Diagnostics;

/// <summary>アプリが終了した経路。<see cref="ShutdownTrace.ToId"/> の識別子で app.log に残す。</summary>
public enum ShutdownReason
{
    /// <summary>どの経路も記録されないまま終了した。</summary>
    Unknown,

    /// <summary>右クリックメニューの「終了」。</summary>
    ExitMenu,

    /// <summary>「管理者で再起動」で新しいプロセスを起動し、自分は終了した。</summary>
    RestartAsAdmin,

    /// <summary>単一インスタンスのミューテックスを取れずに終了した（多重起動）。</summary>
    MutexNotAcquired,

    /// <summary>ウィンドウの作成や、起動完了前の例外で終了した。</summary>
    StartupFailure,

    /// <summary>Shutdown を呼ぶ経路を通らずに、最後のウィンドウが閉じた（ShutdownMode.OnLastWindowClose）。</summary>
    LastWindowClosed,

    /// <summary>ログオフやシャットダウンによるセッションの終了。</summary>
    SessionEnding,
}

/// <summary>
/// 終了経路を app.log に残すための記録。終了時に 1 回だけ通る処理からだけ呼び、サンプリング経路では使わない。
///
/// 終了の理由は「最初に記録されたもの」を正とする。たとえばメニューの「終了」は Shutdown の中でウィンドウを閉じるため、
/// あとから「最後のウィンドウが閉じた」が届いても上書きしない。
/// </summary>
public sealed class ShutdownTrace
{
    private readonly object _gate = new();
    private readonly Action<string> _log;
    private readonly int _processId;
    private ShutdownReason? _reason;
    private bool _exitLogged;
    private bool _processExitLogged;

    /// <param name="log">ログの出力先。null なら <see cref="AppLog.Write(string)"/>。</param>
    /// <param name="processId">ログに添えるプロセス ID。null なら現在のプロセス。</param>
    public ShutdownTrace(Action<string>? log = null, int? processId = null)
    {
        _log = log ?? AppLog.Write;
        _processId = processId ?? Environment.ProcessId;
    }

    /// <summary>アプリ全体で 1 つの記録。</summary>
    public static ShutdownTrace Current { get; } = new();

    /// <summary>記録済みの終了経路。まだ無ければ <see cref="ShutdownReason.Unknown"/>。</summary>
    public ShutdownReason Reason
    {
        get
        {
            lock (_gate)
            {
                return _reason ?? ShutdownReason.Unknown;
            }
        }
    }

    /// <summary>終了経路がすでに記録されているか（終了処理が始まっているか）。</summary>
    public bool HasReason
    {
        get
        {
            lock (_gate)
            {
                return _reason is not null;
            }
        }
    }

    /// <summary>終了経路を記録する。すでに記録済みなら何もしない（最初の経路を残す）。記録したら true。</summary>
    public bool TrySetReason(ShutdownReason reason)
    {
        lock (_gate)
        {
            if (_reason is not null)
            {
                return false;
            }

            _reason = reason;
            return true;
        }
    }

    /// <summary>app.log に残す終了経路の識別子。</summary>
    public static string ToId(ShutdownReason reason) => reason switch
    {
        ShutdownReason.ExitMenu => "exit-menu",
        ShutdownReason.RestartAsAdmin => "restart-as-admin",
        ShutdownReason.MutexNotAcquired => "mutex-not-acquired",
        ShutdownReason.StartupFailure => "startup-failure",
        ShutdownReason.LastWindowClosed => "last-window-closed",
        ShutdownReason.SessionEnding => "session-ending",
        _ => "unknown",
    };

    /// <summary><c>Application.OnExit</c> から 1 回だけ呼ぶ。終了コードと終了経路を記録する。</summary>
    public void LogExit(int exitCode)
    {
        ShutdownReason reason;
        lock (_gate)
        {
            if (_exitLogged)
            {
                return;
            }

            _exitLogged = true;
            reason = _reason ?? ShutdownReason.Unknown;
        }

        Write(string.Create(CultureInfo.InvariantCulture,
            $"exit: OnExit pid={_processId} code={exitCode} reason={ToId(reason)}"));
    }

    /// <summary><c>AppDomain.ProcessExit</c> から呼ぶ。OnExit を通らずに終わる経路（Environment.Exit など）を見分けるため、
    /// OnExit を通ったかどうかも残す。TerminateProcess による強制終了やネイティブのクラッシュでは呼ばれない。</summary>
    public void LogProcessExit()
    {
        ShutdownReason reason;
        bool exitLogged;
        lock (_gate)
        {
            if (_processExitLogged)
            {
                return;
            }

            _processExitLogged = true;
            reason = _reason ?? ShutdownReason.Unknown;
            exitLogged = _exitLogged;
        }

        Write(string.Create(CultureInfo.InvariantCulture,
            $"exit: ProcessExit pid={_processId} onExit={(exitLogged ? "passed" : "not-passed")} reason={ToId(reason)}"));
    }

    /// <summary>終了経路に関わる出来事を 1 行残す。末尾にプロセス ID を付ける（再起動では新旧のプロセスのログが混ざるため）。</summary>
    public void Log(string message) =>
        Write(string.Create(CultureInfo.InvariantCulture, $"{message} pid={_processId}"));

    private void Write(string message)
    {
        try
        {
            _log(message);
        }
        catch
        {
            // ログの失敗で終了処理を止めない。
        }
    }
}
