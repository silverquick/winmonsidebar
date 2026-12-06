using System.Globalization;
using Monitor.Core;
using Monitor.Core.Abstractions;
using Monitor.Core.Models;
using Monitor.Windows.Native;

namespace Monitor.Windows.Providers;

/// <summary>GpuProvider のベンダー固有センサー（NVAPI / NVML）の初期化・再試行・統合。B-10 でファイルを分けた。</summary>
public sealed partial class GpuProvider
{
    /// <summary>追加センサーを 1 回初期化する。<see cref="_vendorInitialization"/> の Gate 下で呼ばれる
    /// （初回は PDH の初期化から、再試行はバックグラウンドの InitializationRetry から）。
    /// DisposeCore も同じ Gate を取るため、ここで作ったインスタンスは公開されて DisposeCore に破棄されるか、
    /// 破棄済みならここで破棄されるかのどちらか一方になる。</summary>
    private InitializationResult InitializeVendorSensors()
    {
        if (_disposed || _vendorSensorsFactory is null)
        {
            return InitializationResult.Unsupported;
        }

        GpuVendorSensorsResult result;
        try
        {
            result = _vendorSensorsFactory();
        }
        catch
        {
            result = GpuVendorSensorsResult.TransientFailure("vendor sensor factory exception");
        }

        IGpuVendorSensors? sensors = result.Status == GpuVendorSensorsStatus.Available ? result.Sensors : null;
        if (sensors is not null)
        {
            if (_disposed || _vendorSensors is not null)
            {
                DisposeQuietly(sensors);
                return InitializationResult.Unsupported;
            }

            _vendorSensors = sensors;
            if (Volatile.Read(ref _retriesStopped) != 0)
            {
                // 作成中に停止通知が入った場合も、追加センサー内の再初期化を始めさせない。
                (sensors as IInitializationRetryProvider)?.StopInitializationRetries();
            }

            if (_vendorFailing)
            {
                _vendorFailing = false;
                // 組み立ては Gate 内、出力は Gate を手放してから（FlushVendorLog）。
                _pendingVendorRecoveryLog = ($"GpuProvider: GPU 追加センサー（温度・ファン・クロック等）の初期化が回復しました（一時的な失敗 {_vendorFailedAttempts} 回）");
            }

            return InitializationResult.Ready;
        }

        if (result.Status == GpuVendorSensorsStatus.TransientFailure)
        {
            _vendorFailedAttempts++;
            if (!_vendorFailing)
            {
                _vendorFailing = true;
                _pendingVendorFailureLog = ($"GpuProvider: GPU 追加センサー（温度・ファン・クロック等）の初期化に一時的に失敗しました [{result.FailureStage}: {result.FailureCode}]（GPU 使用率・VRAM は継続。30 秒→60 秒→最大 120 秒間隔で再試行し、回復するまで以降の失敗は記録しません）");
            }

            return InitializationResult.Retry;
        }

        // 未対応・非搭載（または Available なのにインスタンスがない契約違反）は再試行しない。
        return InitializationResult.Unsupported;
    }

    /// <summary>Gate 内で組み立てた追加センサーのログを、どの Gate も持たない状態で出力する
    /// （Initialize の末尾と、再試行ワーカーが Gate を手放した直後に呼ぶ）。ログの購読側が同期的に
    /// このプロバイダへ再入しても、ロック順の逆転は起きない。</summary>
    private void FlushVendorLog()
    {
        string? failure = Interlocked.Exchange(ref _pendingVendorFailureLog, null);
        string? recovery = Interlocked.Exchange(ref _pendingVendorRecoveryLog, null);
        if (failure is not null) Log(failure);
        if (recovery is not null) Log(recovery);
    }

    private void Log(string message)
    {
        try
        {
            _log?.Invoke(message);
        }
        catch
        {
            // ログ出力先の例外でプロバイダを止めない。
        }
    }

    private static void DisposeQuietly(IGpuVendorSensors sensors)
    {
        try
        {
            sensors.Dispose();
        }
        catch
        {
            // Dispose 中の例外は無視する。
        }
    }

    /// <summary>PDH 本体が使える状態で、追加センサーが一時的な失敗のときだけ再試行を予約する。
    /// 追加センサーの初期化が実行中（Gate が取れない）なら待たずに次のサンプルへ回す。予約時以外は確保しない。</summary>
    private void TickVendorRetry()
    {
        InitializationRetry? vendor = _vendorInitialization;
        if (vendor is null || !vendor.Pending || !System.Threading.Monitor.TryEnter(vendor.Gate))
        {
            return;
        }

        try
        {
            vendor.Tick();
        }
        finally
        {
            System.Threading.Monitor.Exit(vendor.Gate);
        }
    }

    /// <summary>
    /// PDH/DXGI から組み立てた各アダプタへ、ベンダーセンサー（温度/ファン/電力/クロック等）を
    /// 突き合わせて上書きする。突き合わせは LUID 一致を最優先、駄目なら名前の部分一致、
    /// それも駄目なら列挙順で対応付ける。1件も突き合わせられなくても例外は投げない
    /// （このメソッド自体が失敗しても Sample() 全体を失敗させてはならない）。
    /// </summary>
    private void MergeVendorSensors(List<GpuAdapterSnapshot> adapters)
    {
        IGpuVendorSensors? vendorSensors = _vendorSensors;
        if (vendorSensors is null || adapters.Count == 0)
        {
            return;
        }

        IReadOnlyList<GpuVendorReading> vendorReadings;
        try
        {
            vendorReadings = vendorSensors.Read();
        }
        catch
        {
            return;
        }

        if (vendorReadings.Count == 0)
        {
            return;
        }

        // サイズはアダプタ数/ベンダーセンサー数に依存し通常は起動後不変なので、既存バッファを
        // Clear() して使い回す。サイズが変わった場合のみ安全側に倒して作り直す。
        if (_usedVendorBuffer.Length != vendorReadings.Count)
        {
            _usedVendorBuffer = new bool[vendorReadings.Count];
        }
        else
        {
            Array.Clear(_usedVendorBuffer);
        }

        if (_matchedVendorBuffer.Length != adapters.Count)
        {
            _matchedVendorBuffer = new GpuVendorReading?[adapters.Count];
        }
        else
        {
            Array.Clear(_matchedVendorBuffer);
        }

        bool[] usedVendor = _usedVendorBuffer;
        GpuVendorReading?[] matched = _matchedVendorBuffer;

        // Pass 1: LUID 一致（最も信頼できる）。
        for (int i = 0; i < adapters.Count; i++)
        {
            for (int j = 0; j < vendorReadings.Count; j++)
            {
                if (usedVendor[j] || vendorReadings[j].Luid is not long vLuid || vLuid != adapters[i].Luid)
                {
                    continue;
                }

                matched[i] = vendorReadings[j];
                usedVendor[j] = true;
                break;
            }
        }

        // Pass 2: アダプタ名の部分一致（LUID を提供できないベンダー実装 [NVAPI 等] 向け）。
        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }

            for (int j = 0; j < vendorReadings.Count; j++)
            {
                if (usedVendor[j])
                {
                    continue;
                }

                string vName = vendorReadings[j].Name;
                string aName = adapters[i].Name;
                if (string.IsNullOrEmpty(vName) || string.IsNullOrEmpty(aName))
                {
                    continue;
                }

                if (aName.Contains(vName, StringComparison.OrdinalIgnoreCase)
                    || vName.Contains(aName, StringComparison.OrdinalIgnoreCase))
                {
                    matched[i] = vendorReadings[j];
                    usedVendor[j] = true;
                    break;
                }
            }
        }

        // Pass 3: 残りは列挙順で対応付ける（GPU が1台だけの構成が大半のため、これで十分実用的）。
        int vendorIndex = 0;
        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not null)
            {
                continue;
            }

            while (vendorIndex < vendorReadings.Count && usedVendor[vendorIndex])
            {
                vendorIndex++;
            }

            if (vendorIndex >= vendorReadings.Count)
            {
                break;
            }

            matched[i] = vendorReadings[vendorIndex];
            usedVendor[vendorIndex] = true;
            vendorIndex++;
        }

        for (int i = 0; i < adapters.Count; i++)
        {
            if (matched[i] is not GpuVendorReading v)
            {
                continue;
            }

            // VRAM 総容量は NVAPI のほうが正確なので、値が取れていれば DXGI 由来の値より優先する。
            ulong dedicatedTotal = v.DedicatedTotalBytes is ulong vendorTotal && vendorTotal > 0
                ? vendorTotal
                : adapters[i].DedicatedTotalBytes;

            adapters[i] = adapters[i] with
            {
                TemperatureC = v.TemperatureC,
                HotspotTemperatureC = v.HotspotTemperatureC,
                MemoryTemperatureC = v.MemoryTemperatureC,
                FanPercent = v.FanPercent,
                FanRpm = v.FanRpm,
                PowerWatts = v.PowerWatts,
                PowerLimitWatts = v.PowerLimitWatts,
                CoreClockMhz = v.CoreClockMhz,
                MemoryClockMhz = v.MemoryClockMhz,
                DriverVersion = v.DriverVersion,
                DedicatedTotalBytes = dedicatedTotal,
            };
        }
    }
}
