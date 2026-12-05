using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;

namespace Monitor.App.Tests;

/// <summary>B-15: 終了時の待機が時間切れになった保存は破棄の扱いになり、後から進んでもファイルに書かない。</summary>
[TestClass]
public sealed class SettingsAbandonTests
{
    [TestMethod]
    public void AbandonedSave_DoesNotWriteTheFile_AndFlushDoesNotWait()
    {
        string dir = Path.Combine(Path.GetTempPath(), "WinMonSidebarAbandon_" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "settings.json");
        try
        {
            SettingsStore.AbandonPendingSaves();
            SettingsStore.WriteJson(path, "{\"old\":true}");
            Assert.IsFalse(File.Exists(path), "破棄したあとの書き込みはファイルに書かない。");
            Assert.IsFalse(File.Exists(path + ".tmp"));
            Assert.IsTrue(SettingsStore.FlushPendingSaves(TimeSpan.Zero), "破棄済みなら OnExit で再び待たない。");
        }
        finally
        {
            SettingsStore.ResetAbandonedForTest();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [TestMethod]
    public void NotAbandoned_WritesAtomically()
    {
        string dir = Path.Combine(Path.GetTempPath(), "WinMonSidebarAbandon_" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "settings.json");
        try
        {
            SettingsStore.WriteJson(path, "{\"new\":true}");
            Assert.AreEqual("{\"new\":true}", File.ReadAllText(path));
            Assert.IsFalse(File.Exists(path + ".tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
