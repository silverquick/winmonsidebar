using Monitor.Core.Collections;
using Monitor.Core.Models;

namespace Monitor.Core;

/// <summary>
/// スパークライン描画用の時系列履歴。
/// </summary>
public enum MetricSeries
{
    CpuTotal,
    GpuTotal,
    MemoryUsedPercent,
    NetReceiveBytesPerSec,
    NetSendBytesPerSec,
    DiskReadBytesPerSec,
    DiskWriteBytesPerSec,
    GpuTemperature,
    CpuTemperature,
}

/// <summary>
/// メトリクスの時系列履歴を保持する。UI スレッドから読み、バックグラウンドスレッドから書き込まれるため、
/// すべての読み書きは内部ロックで保護される。
/// </summary>
public sealed class MetricsHistory
{
    public const int DefaultCapacity = 180;

    private readonly object _lock = new object();

    private readonly RingBuffer<float> _cpuTotal;
    private readonly RingBuffer<float> _gpuTotal;
    private readonly RingBuffer<float> _memoryUsedPercent;
    private readonly RingBuffer<float> _netReceiveBytesPerSec;
    private readonly RingBuffer<float> _netSendBytesPerSec;
    private readonly RingBuffer<float> _diskReadBytesPerSec;
    private readonly RingBuffer<float> _diskWriteBytesPerSec;
    private readonly RingBuffer<float> _gpuTemperature;
    private readonly RingBuffer<float> _cpuTemperature;

    private float _lastGpuTemperature;
    private float _lastCpuTemperature;

    public MetricsHistory(int capacity = DefaultCapacity)
    {
        Capacity = capacity;
        _cpuTotal = new RingBuffer<float>(capacity);
        _gpuTotal = new RingBuffer<float>(capacity);
        _memoryUsedPercent = new RingBuffer<float>(capacity);
        _netReceiveBytesPerSec = new RingBuffer<float>(capacity);
        _netSendBytesPerSec = new RingBuffer<float>(capacity);
        _diskReadBytesPerSec = new RingBuffer<float>(capacity);
        _diskWriteBytesPerSec = new RingBuffer<float>(capacity);
        _gpuTemperature = new RingBuffer<float>(capacity);
        _cpuTemperature = new RingBuffer<float>(capacity);
    }

    public int Capacity { get; }

    private long _appendCount;

    /// <summary><see cref="Append"/> を呼んだ回数（B-14）。スナップショットの公開のうち、履歴を進めたもの（fast レーン）を
    /// 見分けるのに使う。どのスレッドから読んでもよい。</summary>
    public long AppendCount => Interlocked.Read(ref _appendCount);

    /// <summary>
    /// 与えられたスナップショットの値で全系列を1サンプル分進める。
    /// </summary>
    public void Append(MetricsSnapshot s)
    {
        lock (_lock)
        {
            if ((s.UnavailableSources & MetricSources.Cpu) == 0) _cpuTotal.Add((float)s.Cpu.TotalUsagePercent);
            if ((s.UnavailableSources & MetricSources.Gpu) == 0) _gpuTotal.Add((float)s.Gpu.TotalUsagePercent);
            if ((s.UnavailableSources & MetricSources.Memory) == 0) _memoryUsedPercent.Add((float)s.Memory.UsedPercent);
            if ((s.UnavailableSources & MetricSources.Network) == 0) _netReceiveBytesPerSec.Add((float)s.Network.TotalReceiveBytesPerSec);
            if ((s.UnavailableSources & MetricSources.Network) == 0) _netSendBytesPerSec.Add((float)s.Network.TotalSendBytesPerSec);
            if ((s.UnavailableSources & MetricSources.Disk) == 0) _diskReadBytesPerSec.Add((float)s.Disk.TotalReadBytesPerSec);
            if ((s.UnavailableSources & MetricSources.Disk) == 0) _diskWriteBytesPerSec.Add((float)s.Disk.TotalWriteBytesPerSec);

            double? gpuTemperature = s.Gpu.Adapters.Count > 0 ? s.Gpu.Adapters[0].TemperatureC : null;
            float gpuTemperatureValue = gpuTemperature.HasValue ? (float)gpuTemperature.Value : _lastGpuTemperature;
            if ((s.UnavailableSources & MetricSources.Gpu) == 0)
            {
                _gpuTemperature.Add(gpuTemperatureValue);
                _lastGpuTemperature = gpuTemperatureValue;
            }

            double? cpuTemperature = s.Cpu.PackageTemperatureC;
            float cpuTemperatureValue = cpuTemperature.HasValue ? (float)cpuTemperature.Value : _lastCpuTemperature;
            if ((s.UnavailableSources & MetricSources.Cpu) == 0)
            {
                _cpuTemperature.Add(cpuTemperatureValue);
                _lastCpuTemperature = cpuTemperatureValue;
            }

            Interlocked.Increment(ref _appendCount);
        }
    }

    /// <summary>
    /// 指定系列の現在の履歴をロック内でコピーして返す（最古が先頭）。
    /// </summary>
    public float[] Snapshot(MetricSeries series)
    {
        lock (_lock)
        {
            RingBuffer<float> buffer = GetBuffer(series);
            var result = new float[buffer.Count];
            buffer.CopyTo(result);
            return result;
        }
    }

    /// <summary>
    /// <see cref="Snapshot(MetricSeries)"/> と同じ内容を返すが、<paramref name="reuse"/> の長さが履歴の点数と
    /// 一致するときは新しい配列を作らずそこへ書き込んで返す（B-07。履歴が満杯になった後の毎秒の確保を避ける）。
    /// 呼び出し側は、すでに公開中（表示が読んでいる）の配列を <paramref name="reuse"/> に渡してはならない。
    /// </summary>
    public float[] Snapshot(MetricSeries series, float[]? reuse)
    {
        lock (_lock)
        {
            RingBuffer<float> buffer = GetBuffer(series);
            int count = buffer.Count;
            float[] result = reuse is not null && reuse.Length == count ? reuse : new float[count];
            buffer.CopyTo(result);
            return result;
        }
    }

    /// <summary>
    /// ロックで保護しつつ、指定系列の現在の履歴をコールバックへ渡す。
    /// コールバックの引数は呼び出し中のみ有効な読み取り専用ビュー。
    /// </summary>
    public void Read(MetricSeries series, Action<IReadOnlyList<float>> reader)
    {
        lock (_lock)
        {
            RingBuffer<float> buffer = GetBuffer(series);
            var snapshot = new float[buffer.Count];
            buffer.CopyTo(snapshot);
            reader(snapshot);
        }
    }

    private RingBuffer<float> GetBuffer(MetricSeries series) => series switch
    {
        MetricSeries.CpuTotal => _cpuTotal,
        MetricSeries.GpuTotal => _gpuTotal,
        MetricSeries.MemoryUsedPercent => _memoryUsedPercent,
        MetricSeries.NetReceiveBytesPerSec => _netReceiveBytesPerSec,
        MetricSeries.NetSendBytesPerSec => _netSendBytesPerSec,
        MetricSeries.DiskReadBytesPerSec => _diskReadBytesPerSec,
        MetricSeries.DiskWriteBytesPerSec => _diskWriteBytesPerSec,
        MetricSeries.GpuTemperature => _gpuTemperature,
        MetricSeries.CpuTemperature => _cpuTemperature,
        _ => throw new ArgumentOutOfRangeException(nameof(series), series, null),
    };
}
