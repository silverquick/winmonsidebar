using Monitor.App.SensorHost;

namespace Monitor.App.Tests;

/// <summary>B-19: センサー ホストから届いたログの制御文字は app.log に書く前に置き換える。</summary>
[TestClass]
public sealed class B19HostLogSanitizeTests
{
    [TestMethod]
    public void SanitizeHostLog_ReplacesControlCharacters()
    {
        Assert.AreEqual("a  b  c d", RemoteThermalProvider.SanitizeHostLog("a\r\nb\u001b\tc d"));
    }

    [TestMethod]
    public void SanitizeHostLog_WithoutControlCharacters_ReturnsSameInstance()
    {
        string text = "plain 日本語";
        Assert.AreSame(text, RemoteThermalProvider.SanitizeHostLog(text));
    }
}
