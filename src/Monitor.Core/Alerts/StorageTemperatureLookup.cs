using Monitor.Core.Models;

namespace Monitor.Core.Alerts;

/// <summary>LibreHardwareMonitor のストレージ温度（センサー名）から、ディスクの型番に一致するものを探す。
/// 確保しない（添字で走査する）。</summary>
public static class StorageTemperatureLookup
{
    public static double? Find(IReadOnlyList<SensorReading> storageTemperatures, string model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        for (int i = 0; i < storageTemperatures.Count; i++)
        {
            SensorReading reading = storageTemperatures[i];
            if (ModelNamesMatch(reading.Name, model))
            {
                return reading.Value;
            }
        }

        return null;
    }

    private static bool ModelNamesMatch(string sensorName, string model)
    {
        if (string.IsNullOrWhiteSpace(sensorName))
        {
            return false;
        }

        return model.Contains(sensorName, StringComparison.OrdinalIgnoreCase)
            || sensorName.Contains(model, StringComparison.OrdinalIgnoreCase);
    }
}
