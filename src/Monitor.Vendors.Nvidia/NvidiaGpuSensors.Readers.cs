using System.Globalization;
using System.Text;
using Monitor.Core.Abstractions;
using Monitor.Vendors.Nvidia.Native;

namespace Monitor.Vendors.Nvidia;

/// <summary>NvidiaGpuSensors の NVAPI / NVML からの個別センサー読み取りと、値の妥当性の範囲・単位換算。B-10 でファイルを分けた。</summary>
public sealed partial class NvidiaGpuSensors
{
    // ---- 値の妥当性の範囲と単位換算（ドライバーの異常値を表示に出さないための上限）----

    /// <summary>ファンの回転数として妥当な上限（RPM）。超える値は読み取り異常として捨てる。</summary>
    private const int MaxPlausibleFanRpm = 20000;

    /// <summary>ファンの回転率の上限（%）。</summary>
    private const int MaxFanPercent = 100;

    /// <summary>温度として妥当な範囲の開区間（℃）。範囲外（0 以下・150 以上）はセンサー無効値として捨てる。</summary>
    private const double MinPlausibleCelsius = 0.0;
    private const double MaxPlausibleCelsius = 150.0;

    /// <summary>NVAPI の温度は 8.8 固定小数点（生の値 / 256 = ℃）。</summary>
    private const double TemperatureFixedPointScale = 256.0;

    /// <summary>NVML の電力はミリワット、NVAPI のクロックは kHz。</summary>
    private const double MilliwattsPerWatt = 1000.0;
    private const double KilohertzPerMegahertz = 1000.0;

    /// <summary>NVAPI のドライバーバージョンは "581.29" を 58129 と符号化する（下 2 桁が小数部）。</summary>
    private const uint DriverVersionMinorDivisor = 100;


    private static string? TryGetName(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetFullName is null)
        {
            return null;
        }

        try
        {
            var builder = new StringBuilder(NvApi.ShortStringMax);
            return NvApi.GpuGetFullName(handle, builder) == NvApi.NvStatus.Ok ? builder.ToString().Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetDriverVersion()
    {
        if (NvApi.SysGetDriverAndBranchVersion is null)
        {
            return null;
        }

        try
        {
            var branch = new StringBuilder(NvApi.ShortStringMax);
            if (NvApi.SysGetDriverAndBranchVersion(out uint rawVersion, branch) != NvApi.NvStatus.Ok)
            {
                return null;
            }

            // NVAPI encodes e.g. "581.29" as 58129.
            uint major = rawVersion / DriverVersionMinorDivisor;
            uint minor = rawVersion % DriverVersionMinorDivisor;
            return string.Create(CultureInfo.InvariantCulture, $"{major}.{minor:00}");
        }
        catch
        {
            return null;
        }
    }

    private static double? TryGetCoreTemperature(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetThermalSettings is null)
        {
            return null;
        }

        try
        {
            var settings = new NvApi.NvThermalSettings
            {
                Version = NvApi.MakeVersion<NvApi.NvThermalSettings>(2),
                Count = NvApi.MaxThermalSensorsPerGpu,
            };

            if (NvApi.GpuGetThermalSettings(handle, (int)NvApi.NvThermalTarget.All, ref settings) != NvApi.NvStatus.Ok
                || settings.Sensor is null || settings.Count == 0)
            {
                return null;
            }

            int count = Math.Min((int)settings.Count, settings.Sensor.Length);

            // Prefer the sensor explicitly targeting the GPU core; fall back to the first sensor.
            for (int i = 0; i < count; i++)
            {
                if (settings.Sensor[i].Target == (int)NvApi.NvThermalTarget.Gpu)
                {
                    return SanitizeTemperature(settings.Sensor[i].CurrentTemp);
                }
            }

            return count > 0 ? SanitizeTemperature(settings.Sensor[0].CurrentTemp) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Hotspot / memory-junction temperature via the undocumented GetThermalSensors call.
    /// See the class remarks: best-effort, range-checked, null on anything implausible.</summary>
    private static (double? Hotspot, double? Memory) TryGetExtraTemperatures(NvApi.NvPhysicalGpuHandle handle, string name)
    {
        if (NvApi.GpuGetThermalSensors is null)
        {
            return (null, null);
        }

        try
        {
            // Index-to-sensor mapping differs by GPU generation (reverse-engineered; see remarks).
            int hotspotIndex;
            int memoryIndex;
            if (name.StartsWith("NVIDIA GeForce RTX 50", StringComparison.OrdinalIgnoreCase))
            {
                hotspotIndex = 1;
                memoryIndex = 2;
            }
            else if (name.StartsWith("NVIDIA GeForce RTX 40", StringComparison.OrdinalIgnoreCase))
            {
                hotspotIndex = 1;
                memoryIndex = 7;
            }
            else
            {
                hotspotIndex = 1;
                memoryIndex = 9;
            }

            // Empirically, Mask must be exactly the bits for the slots being requested - 0xFFFFFFFF
            // (or any bit beyond the sensor's populated range) makes the whole call fail with
            // NVAPI_DATA_NOT_FOUND, while requesting only valid individual bits (verified against
            // this project's reference RTX 3070 Ti for indices 0-9) succeeds and returns exactly
            // those slots.
            uint mask = (1u << hotspotIndex) | (1u << memoryIndex);

            var sensors = new NvApi.NvThermalSensorsEx
            {
                Version = NvApi.MakeVersion<NvApi.NvThermalSensorsEx>(2),
                Mask = mask,
            };

            if (NvApi.GpuGetThermalSensors(handle, ref sensors) != NvApi.NvStatus.Ok || sensors.Temperatures is null)
            {
                return (null, null);
            }

            double? hotspot = ReadFixedPointTemperature(sensors.Temperatures, hotspotIndex);
            double? memory = ReadFixedPointTemperature(sensors.Temperatures, memoryIndex);
            return (hotspot, memory);
        }
        catch
        {
            return (null, null);
        }
    }

    private static double? ReadFixedPointTemperature(int[] temperatures, int index)
    {
        if (index < 0 || index >= temperatures.Length)
        {
            return null;
        }

        return SanitizeTemperature(temperatures[index] / TemperatureFixedPointScale);
    }

    private static double? SanitizeTemperature(double celsius)
        => celsius is > MinPlausibleCelsius and < MaxPlausibleCelsius ? celsius : null;

    private static (double? Percent, int? Rpm) TryGetFan(NvApi.NvPhysicalGpuHandle handle)
    {
        double? percent = null;
        int? rpm = null;

        if (NvApi.GpuClientFanCoolersGetStatus is not null)
        {
            try
            {
                var status = new NvApi.NvFanCoolersStatus
                {
                    Version = NvApi.MakeVersion<NvApi.NvFanCoolersStatus>(1),
                    Items = new NvApi.NvFanCoolersStatusItem[NvApi.MaxFanCoolersStatusItems],
                };

                if (NvApi.GpuClientFanCoolersGetStatus(handle, ref status) == NvApi.NvStatus.Ok
                    && status.Count > 0 && status.Items is { Length: > 0 })
                {
                    NvApi.NvFanCoolersStatusItem first = status.Items[0];
                    rpm = first.CurrentRpm <= MaxPlausibleFanRpm ? (int)first.CurrentRpm : null;
                    percent = first.CurrentLevel <= MaxFanPercent ? first.CurrentLevel : null;
                }
            }
            catch
            {
                // Fall through to the legacy calls below.
            }
        }

        if (rpm is null && NvApi.GpuGetTachReading is not null)
        {
            try
            {
                if (NvApi.GpuGetTachReading(handle, out int valueRpm) == NvApi.NvStatus.Ok && valueRpm is >= 0 and <= MaxPlausibleFanRpm)
                {
                    rpm = valueRpm;
                }
            }
            catch
            {
                // Leave rpm null.
            }
        }

        if (percent is null && NvApi.GpuGetCoolerSettings is not null)
        {
            try
            {
                var settings = new NvApi.NvCoolerSettings
                {
                    Version = NvApi.MakeVersion<NvApi.NvCoolerSettings>(2),
                    Cooler = new NvApi.NvCooler[NvApi.MaxCoolersPerGpu],
                };

                if (NvApi.GpuGetCoolerSettings(handle, NvApi.NvCoolerTarget.All, ref settings) == NvApi.NvStatus.Ok
                    && settings.Count > 0 && settings.Cooler is { Length: > 0 })
                {
                    int level = settings.Cooler[0].CurrentLevel;
                    percent = level is >= 0 and <= MaxFanPercent ? level : null;
                }
            }
            catch
            {
                // Leave percent null.
            }
        }

        return (percent, rpm);
    }

    /// <summary>
    /// Absolute GPU power draw / power limit in watts, sourced from NVML (nvml.dll) rather than
    /// NVAPI - see <see cref="Native.Nvml"/>'s remarks for why. NVAPI_GPU_ClientPowerTopologyGetStatus
    /// was implemented and cross-checked against nvidia-smi (see the detailed derivation on
    /// <see cref="NvApi.NvPowerTopologyEntry"/>): its result is per-cent-mille of the GPU's
    /// *currently configured* power limit, not absolute milliwatts, and NVAPI exposes no verified
    /// call for the absolute-watt baseline that percentage is relative to. NVML's
    /// nvmlDeviceGetPowerUsage / nvmlDeviceGetPowerManagementLimit are documented, stable calls that
    /// return milliwatts directly - the same quantities nvidia-smi's power.draw/power.limit report -
    /// so this project uses NVML for this one metric instead of guessing at NVAPI's baseline. Null
    /// (both values) if NVML failed to initialize, the device-count pairing with NVAPI didn't line
    /// up (PCI バス番号 or デバイス数による対応付け。see <see cref="TryInitNvml"/>), or the call itself fails.
    /// </summary>
    private (double? Watts, double? LimitWatts) TryGetPowerWatts(int index)
    {
        NvmlState? state = _nvml;
        if (state is null || _nvmlApi is null || index < 0 || index >= state.Handles.Length)
        {
            return (null, null);
        }

        try
        {
            nint device = state.Handles[index];
            if (device == 0)
            {
                return (null, null); // この GPU に対応する NVML のデバイスがない（B-32）
            }

            double? watts = null;
            if (_nvmlApi.GetPowerUsage(device, out uint usageMw) == Native.Nvml.NvmlReturn.Success)
            {
                watts = usageMw / MilliwattsPerWatt;
            }

            double? limitWatts = null;
            if (_nvmlApi.GetPowerManagementLimit(device, out uint limitMw) == Native.Nvml.NvmlReturn.Success)
            {
                limitWatts = limitMw / MilliwattsPerWatt;
            }

            return (watts, limitWatts);
        }
        catch
        {
            return (null, null);
        }
    }

    private (double? CoreMhz, double? MemoryMhz) TryGetClocksMhz(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetAllClockFrequencies is null)
        {
            return (null, null);
        }

        // Try the version this driver already told us it accepts; otherwise probe 3 -> 1 once and
        // remember whichever succeeds first (mirrors LibreHardwareMonitor's approach).
        int[] versionsToTry = _clockVersion > 0 ? [_clockVersion] : [3, 2, 1];

        foreach (int version in versionsToTry)
        {
            try
            {
                var clocks = new NvApi.NvGpuClockFrequencies
                {
                    Version = NvApi.MakeVersion<NvApi.NvGpuClockFrequencies>(version),
                };

                NvApi.NvStatus status = NvApi.GpuGetAllClockFrequencies(handle, ref clocks);
                if (status != NvApi.NvStatus.Ok || clocks.Clocks is null)
                {
                    continue;
                }

                _clockVersion = version;

                double? core = ReadClockMhz(clocks.Clocks, (int)NvApi.NvGpuPublicClockId.Graphics);
                double? memory = ReadClockMhz(clocks.Clocks, (int)NvApi.NvGpuPublicClockId.Memory);
                return (core, memory);
            }
            catch
            {
                // Try the next version.
            }
        }

        return (null, null);
    }

    private static double? ReadClockMhz(NvApi.NvClockDomainInfo[] clocks, int index)
    {
        if (index < 0 || index >= clocks.Length || !clocks[index].IsPresent)
        {
            return null;
        }

        double mhz = clocks[index].Frequency / KilohertzPerMegahertz;
        return mhz > 0.0 ? mhz : null;
    }

    private static ulong? TryGetDedicatedTotalBytes(NvApi.NvPhysicalGpuHandle handle)
    {
        if (NvApi.GpuGetMemoryInfoEx is null)
        {
            return null;
        }

        try
        {
            var info = new NvApi.NvMemoryInfoEx
            {
                Version = NvApi.MakeVersion<NvApi.NvMemoryInfoEx>(1),
            };

            if (NvApi.GpuGetMemoryInfoEx(handle, ref info) != NvApi.NvStatus.Ok || info.DedicatedVideoMemoryBytes == 0)
            {
                return null;
            }

            return info.DedicatedVideoMemoryBytes;
        }
        catch
        {
            return null;
        }
    }
}
