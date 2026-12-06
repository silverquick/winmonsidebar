using System.Globalization;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>GpuProvider の PDH インスタンス名の解析と、サンプル 1 回ぶんの集計用アキュムレーター。B-10 でファイルを分けた。</summary>
public sealed partial class GpuProvider
{
    private static ulong ClampToBytes(double value)
        => value <= 0.0 ? 0UL : (ulong)value;

    /// <summary>
    /// Parses a "\GPU Engine(*)" instance name of the form
    /// "pid_1234_luid_0x00000000_0x0000ABCD_phys_0_eng_0_engtype_3D", extracting the adapter LUID
    /// and the engtype suffix (e.g. "3D", "Copy", "VideoDecode", ...). Span-based: no substrings are
    /// allocated for the (very hot, up to hundreds-per-second) common engine-type comparisons.
    /// </summary>
    internal static bool TryParseEngineInstance(ReadOnlySpan<char> instanceName, out long luid, out ReadOnlySpan<char> engineType)
    {
        engineType = default;

        if (!TryParseLuid(instanceName, out luid, out int afterLuid))
        {
            return false;
        }

        const string marker = "engtype_";
        int relativeIdx = instanceName[afterLuid..].LastIndexOf(marker);
        if (relativeIdx < 0)
        {
            return false;
        }

        int start = afterLuid + relativeIdx + marker.Length;
        engineType = instanceName[start..];
        return !engineType.IsEmpty;
    }

    /// <summary>
    /// Parses a "\GPU Adapter Memory(*)" instance name of the form
    /// "luid_0x00000000_0x0000ABCD_phys_0", extracting only the adapter LUID.
    /// </summary>
    internal static bool TryParseMemoryInstance(ReadOnlySpan<char> instanceName, out long luid)
        => TryParseLuid(instanceName, out luid, out _);

    /// <summary>
    /// Parses the "luid_0xHHHHHHHH_0xLLLLLLLL" segment common to both counter families. The first hex
    /// group is HighPart, the second is LowPart (matches Windows' own LUID field order). Combines them
    /// exactly the way Dxgi.EnumerateAdapters() does, so the two can be matched by equality.
    /// </summary>
    internal static bool TryParseLuid(ReadOnlySpan<char> instanceName, out long luid, out int afterIndex)
    {
        luid = 0;
        afterIndex = -1;

        const string marker = "luid_0x";
        int idx = instanceName.IndexOf(marker);
        if (idx < 0)
        {
            return false;
        }

        int pos = idx + marker.Length;

        if (!TryReadHex(instanceName, ref pos, out uint high))
        {
            return false;
        }

        if (pos + 3 > instanceName.Length || instanceName[pos] != '_' || instanceName[pos + 1] != '0' || instanceName[pos + 2] != 'x')
        {
            return false;
        }

        pos += 3;

        if (!TryReadHex(instanceName, ref pos, out uint low))
        {
            return false;
        }

        // Matches Dxgi.EnumerateAdapters(): ((long)HighPart << 32) | (uint)LowPart, where HighPart is
        // a signed 32-bit field reinterpreted from the same hex bit pattern PDH prints.
        luid = ((long)unchecked((int)high) << 32) | low;
        afterIndex = pos;
        return true;
    }

    private static bool TryReadHex(ReadOnlySpan<char> s, ref int pos, out uint value)
    {
        int start = pos;
        while (pos < s.Length && Uri.IsHexDigit(s[pos]))
        {
            pos++;
        }

        if (pos == start)
        {
            value = 0;
            return false;
        }

        return uint.TryParse(s[start..pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Per-adapter accumulator for one Sample() pass. Named engine-type totals (3D/Copy/VideoDecode/
    /// VideoEncode/VideoProcessing/Compute) are summed in fixed fields to avoid any dictionary/string
    /// allocation on the hot path; any other engtype (Security, Sc, Crypto, ...) falls back to a
    /// lazily-created dictionary since it is only needed to compute the overall max-category total.
    /// </summary>
    internal sealed class AdapterAccumulator
    {
        public bool HasValidEngine;
        public bool HasValidMemory;
        public bool HadMemory;
        public double Engine3D;
        public double EngineCopy;
        public double VideoDecode;
        public double VideoEncode;
        public double VideoProcessing;
        public double EngineCompute;
        public ulong DedicatedUsedBytes;
        private Dictionary<string, double>? _otherEngines;

        public void AddEngine(ReadOnlySpan<char> engineType, double value)
        {
            if (value < 0.0)
            {
                value = 0.0;
            }

            if (engineType.SequenceEqual("3D"))
            {
                Engine3D += value;
            }
            else if (engineType.SequenceEqual("Copy"))
            {
                EngineCopy += value;
            }
            else if (engineType.SequenceEqual("VideoDecode"))
            {
                VideoDecode += value;
            }
            else if (engineType.SequenceEqual("VideoEncode"))
            {
                VideoEncode += value;
            }
            else if (engineType.SequenceEqual("VideoProcessing"))
            {
                VideoProcessing += value;
            }
            else if (engineType.SequenceEqual("Compute"))
            {
                EngineCompute += value;
            }
            else
            {
                _otherEngines ??= new Dictionary<string, double>();
                string? key = null;
                foreach (string cachedKey in _otherEngines.Keys)
                {
                    if (engineType.SequenceEqual(cachedKey))
                    {
                        key = cachedKey;
                        break;
                    }
                }

                key ??= engineType.ToString();
                _otherEngines[key] = _otherEngines.TryGetValue(key, out double existing) ? existing + value : value;
            }
        }

        /// <summary>次のサンプルで使い回す前に集計値を全てゼロへ戻す。<c>_otherEngines</c> は
        /// 辞書と文字列キーを再利用するため、エントリは残したまま値だけをゼロへ戻す。</summary>
        public void Reset()
        {
            HasValidEngine = false;
            HasValidMemory = false;
            Engine3D = 0.0;
            EngineCopy = 0.0;
            VideoDecode = 0.0;
            VideoEncode = 0.0;
            VideoProcessing = 0.0;
            EngineCompute = 0.0;
            DedicatedUsedBytes = 0;
            if (_otherEngines is not null)
            {
                foreach (string key in _otherEngines.Keys)
                {
                    _otherEngines[key] = 0.0;
                }
            }
        }

        public double MaxVideoTotal() => Math.Max(VideoDecode, Math.Max(VideoEncode, VideoProcessing));

        /// <summary>Max across every distinct engtype category summed for this adapter (Task Manager's
        /// definition of overall GPU usage), not just the four broken out on GpuAdapterSnapshot.</summary>
        public double MaxCategoryTotal()
        {
            double max = Math.Max(Engine3D, Math.Max(EngineCopy, Math.Max(VideoDecode, Math.Max(VideoEncode, Math.Max(VideoProcessing, EngineCompute)))));

            if (_otherEngines is not null)
            {
                foreach (double v in _otherEngines.Values)
                {
                    if (v > max)
                    {
                        max = v;
                    }
                }
            }

            return max;
        }
    }
}
