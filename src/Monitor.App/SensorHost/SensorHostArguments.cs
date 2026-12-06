using System.Globalization;

namespace Monitor.App.SensorHost;

/// <summary>
/// センサー ホストの引数（B-19、§4.1）。<c>--sensor-host --pipe &lt;名前&gt; --parent-pid &lt;PID&gt; --parent-start &lt;作成時刻&gt;</c> の
/// 7 個だけを、この順で受け付ける。パイプ名は固定の接頭辞と 32 桁の小文字の 16 進だけ、PID と時刻は数字だけ。
/// 昇格したプロセスが受け取る入力なので、余計なものは一切受け付けない。
/// </summary>
internal readonly record struct SensorHostArguments(string PipeName, int ParentProcessId, ulong ParentStartTime)
{
    public const string SensorHostSwitch = SingleInstanceGuard.SensorHostArgument;
    public const string PipeNamePrefix = "WinMonSidebar.SensorHost.";
    private const int PipeNameHexLength = 32;

    /// <summary>引数のどこかに <c>--sensor-host</c> があるか（あれば UI ではなくホストとして動く。<see cref="SingleInstanceGuard.IsExempt"/> と同じ判定）。</summary>
    public static bool IsSensorHost(string[]? args) => SingleInstanceGuard.IsExempt(args);

    /// <summary>新しいパイプ名（128 ビットの乱数）。起動のたびに作る。</summary>
    public static string NewPipeName() => PipeNamePrefix + Guid.NewGuid().ToString("N");

    public static bool IsValidPipeName(string? name)
    {
        if (name is null || name.Length != PipeNamePrefix.Length + PipeNameHexLength || !name.StartsWith(PipeNamePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = PipeNamePrefix.Length; i < name.Length; i++)
        {
            char c = name[i];
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    public string Format() => string.Create(CultureInfo.InvariantCulture,
        $"{SensorHostSwitch} --pipe {PipeName} --parent-pid {ParentProcessId} --parent-start {ParentStartTime}");

    public static bool TryParse(string[]? args, out SensorHostArguments result)
    {
        result = default;
        if (args is not { Length: 7 } ||
            !string.Equals(args[0], SensorHostSwitch, StringComparison.Ordinal) ||
            !string.Equals(args[1], "--pipe", StringComparison.Ordinal) ||
            !string.Equals(args[3], "--parent-pid", StringComparison.Ordinal) ||
            !string.Equals(args[5], "--parent-start", StringComparison.Ordinal) ||
            !IsValidPipeName(args[2]) ||
            !IsDigits(args[4], 10) || !int.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
            !IsDigits(args[6], 20) || !ulong.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out ulong start) || start == 0)
        {
            return false;
        }

        result = new SensorHostArguments(args[2], pid, start);
        return true;
    }

    private static bool IsDigits(string value, int maxLength)
    {
        if (value.Length == 0 || value.Length > maxLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
