using System.Text.Json;
using System.Windows.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Monitor.App.Settings;
using Monitor.App.ViewModels;
using Monitor.Core;
using Monitor.Core.Alerts;
using Monitor.Core.Models;

namespace Monitor.App.Tests;

/// <summary>B-06: settings.json の警告閾値の上書き。設定ファイルには書かず、JSON の文字列とメモリ上の設定だけを使う。</summary>
[TestClass]
public sealed class AlertThresholdSettingsTests
{
    private static AppSettings Read(string json)
    {
        AppSettings? settings = JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings);
        Assert.IsNotNull(settings);
        settings.Normalize();
        return settings;
    }

    [TestMethod]
    public void NoAlertThresholdsKey_GivesTheDefaults_AndIsNotWrittenBack()
    {
        AppSettings settings = Read("{ \"TopProcessCount\": 4 }");
        Assert.IsNull(settings.AlertThresholds);
        Assert.AreSame(AlertThresholdSet.Default, settings.ResolveAlertThresholds());

        string written = JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
        Assert.IsFalse(written.Contains("AlertThresholds", StringComparison.Ordinal), "指定が無ければ設定ファイルに書き出さない");
    }

    [TestMethod]
    public void Json_OverridesAreReadAndResolved()
    {
        AppSettings settings = Read("""
            {
              "AlertThresholds": {
                "CpuTemperature": { "Caution": 75, "Critical": 90 },
                "Drive": { "FreeGbCaution": 64 },
                "MotherboardTemperatureCaution": 70,
                "Hdd": { "TemperatureCaution": 50, "BusyCautionPercent": 90, "BusyCautionSeconds": 20 },
                "Nvme": { "TemperatureCritical": 85 }
              }
            }
            """);
        AlertThresholdSet t = settings.ResolveAlertThresholds();

        Assert.AreEqual(75.0, t.CpuTempCautionC);
        Assert.AreEqual(90.0, t.CpuTempCriticalC);
        Assert.AreEqual(64.0, t.DriveFreeGbCaution);
        Assert.AreEqual(90.0, t.DriveUsedPercentCaution);
        Assert.AreEqual(70.0, t.MotherboardTempCautionC);
        Assert.AreEqual(50.0, t.ForMedia(DiskMedia.Hdd).TemperatureCautionC);
        Assert.AreEqual(65.0, t.ForMedia(DiskMedia.Hdd).TemperatureCriticalC);
        Assert.AreEqual(90.0, t.ForMedia(DiskMedia.Hdd).BusyCautionPercent);
        Assert.AreEqual(TimeSpan.FromSeconds(20), t.ForMedia(DiskMedia.Hdd).BusyCautionDuration);
        Assert.AreEqual(85.0, t.ForMedia(DiskMedia.Nvme).TemperatureCriticalC);
        Assert.AreEqual(70.0, t.ForMedia(DiskMedia.Nvme).TemperatureCautionC);
        Assert.AreEqual(80.0, t.ForMedia(DiskMedia.Ssd).TemperatureCriticalC);
    }

    [TestMethod]
    public void Json_InvalidValuesAreRoundedOrReverted_NotRejected()
    {
        AppSettings settings = Read("""
            {
              "TopProcessCount": 4,
              "AlertThresholds": {
                "CpuTemperature": { "Caution": 99, "Critical": 90 },
                "MemoryCommitPercent": { "Caution": 120, "Critical": 500 },
                "Hdd": { "BusyCautionSeconds": -3 }
              }
            }
            """);
        AlertThresholdSet t = settings.ResolveAlertThresholds();

        Assert.AreEqual(4, settings.TopProcessCount, "不正な閾値でほかの設定を捨てない");
        Assert.AreEqual(85.0, t.CpuTempCautionC, "逆転は既定値");
        Assert.AreEqual(95.0, t.CpuTempCriticalC);
        Assert.AreEqual(100.0, t.CommitPercentCaution, "範囲外は丸める");
        Assert.AreEqual(100.0, t.CommitPercentCritical);
        Assert.AreEqual(TimeSpan.FromSeconds(1), t.ForMedia(DiskMedia.Hdd).BusyCautionDuration);
    }

    [TestMethod]
    public void RoundTrip_KeepsOnlyTheSpecifiedKeys()
    {
        var settings = new AppSettings
        {
            AlertThresholds = new AlertThresholdOverrides { CpuTemperature = new LevelOverride { Caution = 80 } },
        };
        string json = JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
        StringAssert.Contains(json, "\"Caution\": 80");
        Assert.IsFalse(json.Contains("null", StringComparison.Ordinal), "未指定の項目は null を書かない");
        Assert.AreEqual(80.0, Read(json).ResolveAlertThresholds().CpuTempCautionC);
    }

    [STATestMethod]
    public void Hub_ExposesTheResolvedThresholds_AndTheViewModelUsesThem()
    {
        var settings = new AppSettings
        {
            AlertThresholds = new AlertThresholdOverrides
            {
                CpuTemperature = new LevelOverride { Caution = 50, Critical = 58 },
                MemoryCommitPercent = new LevelOverride { Caution = 40 },
            },
        };
        var hub = MetricsHub.CreateForTest(new MetricsHubOptions { Thresholds = settings.ResolveAlertThresholds() });
        MetricsSnapshot snapshot = MetricsSnapshot.Empty with
        {
            Cpu = CpuSnapshot.Empty with { PackageTemperatureC = 55 },
            Memory = MemorySnapshot.Empty with { CommittedBytes = 50, CommitLimitBytes = 100 },
        };
        hub.PublishSnapshotForTest(snapshot);

        using var vm = new SidebarViewModel(hub, Dispatcher.CurrentDispatcher, settings, _ => { });
        Assert.AreEqual(AlertLevel.Caution, vm.Cpu.AlertLevel, "上書きした注意温度 50°C を超えている（既定値なら 55°C は警告にならない）");
        Assert.AreEqual(AlertLevel.Caution, vm.Memory.AlertLevel);

        hub.PublishSnapshotForTest(snapshot with
        {
            Timestamp = snapshot.Timestamp.AddSeconds(1),
            Cpu = CpuSnapshot.Empty with { PackageTemperatureC = 58 },
        });
        vm.ApplyLatestSnapshot();
        Assert.AreEqual(AlertLevel.Critical, vm.Cpu.AlertLevel);

        var defaultHub = MetricsHub.CreateForTest();
        defaultHub.PublishSnapshotForTest(snapshot);
        using var defaultVm = new SidebarViewModel(defaultHub, Dispatcher.CurrentDispatcher, new AppSettings(), _ => { });
        Assert.AreEqual(AlertLevel.None, defaultVm.Cpu.AlertLevel);
        Assert.AreEqual(AlertLevel.None, defaultVm.Memory.AlertLevel);
    }

    // ----- B-34: 型違いの値は、その項目だけを既定値に戻す -----

    [TestMethod]
    public void Lenient_OneWrongTypedThreshold_KeepsEveryOtherSetting()
    {
        // 回帰: 閾値 1 つの型違いで、TopProcessCount などの設定全体が既定値に戻っていた。
        string json = """
            {
              "TopProcessCount": 4,
              "ExpandedSections": { "cpu": false, "gpu": "yes", "memory": true },
              "AlertThresholds": {
                "CpuTemperature": { "Caution": "80", "Critical": 92 },
                "Hdd": { "TemperatureCaution": 50, "BusyCautionPercent": [1] },
                "Drive": 5,
                "Nvme": { "TemperatureCritical": 85 }
              }
            }
            """;
        Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize(json, AppSettingsJsonContext.Default.AppSettings));

        AppSettings? settings = SettingsStore.ParseLeniently(json);
        Assert.IsNotNull(settings);
        settings.Normalize();
        Assert.AreEqual(4, settings.TopProcessCount);
        Assert.IsFalse(settings.ExpandedSections["cpu"]);
        Assert.IsTrue(settings.ExpandedSections["memory"]);
        Assert.IsFalse(settings.ExpandedSections.ContainsKey("gpu"), "型違いの項目だけを捨てる");
        AlertThresholdSet t = settings.ResolveAlertThresholds();
        Assert.AreEqual(85.0, t.CpuTempCautionC, "型違いの項目は既定値");
        Assert.AreEqual(92.0, t.CpuTempCriticalC, "同じ組の正しい項目は生かす");
        Assert.AreEqual(50.0, t.ForMedia(DiskMedia.Hdd).TemperatureCautionC, "媒体ごとの正常値は生かす");
        Assert.AreEqual(95.0, t.ForMedia(DiskMedia.Hdd).BusyCautionPercent);
        Assert.AreEqual(32.0, t.DriveFreeGbCaution);
        Assert.AreEqual(85.0, t.ForMedia(DiskMedia.Nvme).TemperatureCriticalC);
    }

    [TestMethod]
    public void Lenient_SyntaxErrorsAndNonObjectRoots_StillThrow_SoTheyAreBackedUp()
    {
        Assert.Throws<JsonException>(() => SettingsStore.ParseLeniently("{ \"TopProcessCount\": 4,"));
        Assert.Throws<JsonException>(() => SettingsStore.ParseLeniently("[1, 2]"));
    }

    [TestMethod]
    public void OverflowedNumber_IsDroppedSoTheSettingsCanStillBeSaved()
    {
        // 回帰: 1e309（Infinity）が元の設定に残り、保存のシリアライズが失敗し続けていた。
        AppSettings settings = Read("{ \"TopProcessCount\": 4, \"AlertThresholds\": { \"CpuTemperature\": { \"Caution\": 1e309, \"Critical\": 90 } } }");
        Assert.AreEqual(4, settings.TopProcessCount);
        Assert.IsNull(settings.AlertThresholds!.CpuTemperature!.Caution);
        Assert.AreEqual(90.0, settings.AlertThresholds.CpuTemperature.Critical);
        settings.TopProcessCount = 3;
        string json = JsonSerializer.Serialize(settings, AppSettingsJsonContext.Default.AppSettings);
        Assert.AreEqual(3, Read(json).TopProcessCount);

        var inMemory = new AppSettings { AlertThresholds = new AlertThresholdOverrides { MotherboardTemperatureCaution = double.PositiveInfinity } };
        inMemory.Normalize();
        Assert.IsNull(inMemory.AlertThresholds!.MotherboardTemperatureCaution);
        Assert.IsFalse(AppSettingsCanBeSerialized(inMemory) is null);
    }

    private static string? AppSettingsCanBeSerialized(AppSettings s) => JsonSerializer.Serialize(s, AppSettingsJsonContext.Default.AppSettings);

    [TestMethod]
    public void Lenient_DuplicateKeys_AreResolvedLikeTheNormalReader_NotDroppedAsAWhole()
    {
        // 回帰: 重複キーと型違いが同居すると、救済中の ArgumentException で全設定が既定値に戻っていた。
        string json = """
            {
              "TopProcessCount": 3,
              "TopProcessCount": 4,
              "AlertThresholds": { "CpuTemperature": { "Caution": "80", "Critical": 90, "Critical": 91 } }
            }
            """;
        AppSettings plain = JsonSerializer.Deserialize("""{ "TopProcessCount": 3, "TopProcessCount": 4 }""", AppSettingsJsonContext.Default.AppSettings)!;
        AppSettings? settings = SettingsStore.ParseLeniently(json);
        Assert.IsNotNull(settings);
        settings.Normalize();
        Assert.AreEqual(plain.TopProcessCount, settings.TopProcessCount, "通常の読み込みと同じく最後のキーを採用する");
        Assert.AreEqual(4, settings.TopProcessCount);
        AlertThresholdSet t = settings.ResolveAlertThresholds();
        Assert.AreEqual(85.0, t.CpuTempCautionC, "型違いの項目だけが既定値");
        Assert.AreEqual(91.0, t.CpuTempCriticalC);
    }

    [TestMethod]
    public void Lenient_NullsCommentsAndNestedArrays_AreReadAsTheNormalReaderDoes()
    {
        AppSettings? settings = SettingsStore.ParseLeniently("""
            { // コメント
              "HiddenSensors": ["a", "b"], "SensorAliases": { "x": "y" }, "Edge": null,
              "AlertThresholds": { "Hdd": { "TemperatureCaution": "bad" } },
            }
            """);
        Assert.IsNotNull(settings);
        Assert.HasCount(2, settings.HiddenSensors);
        Assert.AreEqual("y", settings.SensorAliases["x"]);
    }
}
