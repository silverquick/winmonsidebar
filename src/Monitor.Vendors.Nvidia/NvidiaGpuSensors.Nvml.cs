using System.Globalization;
using System.Text;
using Monitor.Core.Abstractions;
using Monitor.Vendors.Nvidia.Native;

namespace Monitor.Vendors.Nvidia;

/// <summary>NvidiaGpuSensors の NVML（電力値）の対応付け・再初期化（B-24 / B-32）。B-10 でファイルを分けた。</summary>
public sealed partial class NvidiaGpuSensors
{
    /// <summary>nvml.dll / 機能が無いことを示すステータス（恒久）。NVML_ERROR_DRIVER_NOT_LOADED (9) は
    /// 含めない: NVIDIA の定義（NVML Initialization and Cleanup / nvmlReturn_t）は「NVIDIA ドライバーが
    /// 動作していない」状態であり、ドライバーの再ロード後に回復しうるため、一時的な失敗として再試行する。
    /// LIBRARY_NOT_FOUND / NOT_SUPPORTED / FUNCTION_NOT_FOUND は構成が変わらない限り回復しない。
    /// それ以外の失敗も一時的として扱う。</summary>
    internal static bool IsNvmlUnsupported(Nvml.NvmlReturn status) =>
        status is Nvml.NvmlReturn.LibraryNotFound
            or Nvml.NvmlReturn.NotSupported or Nvml.NvmlReturn.FunctionNotFound;

    private static NvmlOutcome FromNvmlStatus(Nvml.NvmlReturn status) =>
        IsNvmlUnsupported(status) ? NvmlOutcome.Unsupported : NvmlOutcome.Transient;

    /// <summary>One NVML attempt. Never throws. Ready: handles filled and one nvmlInit reference is owned
    /// (released by Dispose). Every other exit has released the reference it took (exactly one
    /// nvmlShutdown per successful nvmlInit). Missing nvml.dll / entry point is unsupported; a device-count
    /// mismatch with NVAPI is permanent (pairing cannot be trusted); other failures are transient.</summary>
    private static NvmlOutcome TryInitNvml(INvmlApi api, int nvApiGpuCount, uint[]? nvApiBusIds, ref bool shutdownFailed, out nint[]? handles)
    {
        handles = null;
        bool initialized = false;
        try
        {
            if (shutdownFailed)
            {
                // A previous attempt could not release its reference: release it first and do not
                // take another one until that succeeds, so the reference count cannot drift upward.
                if (!TryShutdown(api))
                {
                    return NvmlOutcome.Transient;
                }

                shutdownFailed = false;
            }

            Nvml.NvmlReturn status = api.Init();
            if (status != Nvml.NvmlReturn.Success)
            {
                return FromNvmlStatus(status);
            }

            initialized = true;
            status = api.GetCount(out uint nvmlCount);
            if (status != Nvml.NvmlReturn.Success)
            {
                return FromNvmlStatus(status);
            }

            // 識別子（PCI のバス番号）がなければ、従来どおりデバイス数が一致するときだけ列挙順で対応付ける。
            if (nvmlCount != (uint)nvApiGpuCount && nvApiBusIds is null)
            {
                return NvmlOutcome.Unsupported;
            }

            var result = new nint[nvmlCount];
            for (uint i = 0; i < nvmlCount; i++)
            {
                status = api.GetHandleByIndex(i, out result[i]);
                if (status != Nvml.NvmlReturn.Success)
                {
                    return FromNvmlStatus(status);
                }
            }

            // 両方が 1 台のときは対応付けに迷いがないので、識別子を見ない。
            if (nvApiBusIds is not null && !(nvApiGpuCount == 1 && nvmlCount == 1)
                && PairByPciBus(api, nvApiBusIds, result, out nint[]? paired, out int matched))
            {
                if (matched == 0)
                {
                    return NvmlOutcome.Unsupported; // どの GPU とも一致しない: 対応付けを信頼できない
                }

                handles = paired;
                initialized = false; // ownership handed to the caller
                return NvmlOutcome.Ready;
            }

            if (nvmlCount != (uint)nvApiGpuCount)
            {
                return NvmlOutcome.Unsupported;
            }

            handles = result;
            initialized = false; // ownership handed to the caller
            return NvmlOutcome.Ready;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return NvmlOutcome.Unsupported;
        }
        catch
        {
            return NvmlOutcome.Transient;
        }
        finally
        {
            if (initialized && !TryShutdown(api))
            {
                shutdownFailed = true;
            }
        }
    }

    /// <summary>NVAPI の各 GPU の PCI バス番号と同じバス番号を持つ NVML のデバイスを探して、NVAPI の添字の順に並べる（B-32）。
    /// NVML の列挙順は NVAPI と対応しない（NVIDIA が明記している）ため、列挙順では別の GPU の電力を拾いうる。
    /// 一致が 1 つに定まらない GPU（同じバス番号のデバイスが複数。ドメイン違い）と、一致しない GPU は 0（電力なし）にする。
    /// NVML の全デバイスで PCI 情報が取れなかったとき（識別子なし）は false を返し、呼び出し側が従来の対応付けへ戻す。</summary>
    internal static bool PairByPciBus(INvmlApi api, uint[] nvApiBusIds, nint[] nvmlHandles, out nint[]? paired, out int matched)
    {
        paired = null;
        matched = 0;
        var buses = new uint[nvmlHandles.Length];
        for (int j = 0; j < nvmlHandles.Length; j++)
        {
            if (api.GetPciBus(nvmlHandles[j], out _, out buses[j]) != Nvml.NvmlReturn.Success)
            {
                return false;
            }
        }

        var result = new nint[nvApiBusIds.Length];
        for (int i = 0; i < nvApiBusIds.Length; i++)
        {
            int found = -1;
            int hits = 0;
            for (int j = 0; j < buses.Length; j++)
            {
                if (buses[j] == nvApiBusIds[i])
                {
                    found = j;
                    hits++;
                }
            }

            if (hits == 1)
            {
                result[i] = nvmlHandles[found];
                matched++;
            }
        }

        paired = result;
        return true;
    }

    /// <summary>NVAPI の各 GPU の PCI バス番号を読む。1 台でも取れない、または重複があるときは null（NVML との照合には使えない）。</summary>
    private static uint[]? ReadBusIds(INvApiSession session, NvApi.NvPhysicalGpuHandle[] handles)
    {
        try
        {
            var ids = new uint[handles.Length];
            for (int i = 0; i < handles.Length; i++)
            {
                if (!session.TryGetBusId(i, handles[i], out ids[i]))
                {
                    return null;
                }

                for (int k = 0; k < i; k++)
                {
                    if (ids[k] == ids[i]) return null;
                }
            }

            return ids;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>One nvmlShutdown. False if it threw or did not return Success (the reference may remain).</summary>
    private static bool TryShutdown(INvmlApi api)
    {
        try
        {
            return api.Shutdown() == Nvml.NvmlReturn.Success;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Called from Read(): starts the background NVML re-initialization when it is due. No
    /// allocation unless a retry actually starts, and never waits for one.</summary>
    private void TickNvmlRetry()
    {
        if (!_nvmlPending || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _nvmlStopped) != 0
            || _time.GetElapsedTime(Volatile.Read(ref _nvmlFailedAt)) < TimeSpan.FromSeconds(Volatile.Read(ref _nvmlDelaySeconds))
            || Interlocked.CompareExchange(ref _nvmlQueued, 1, 0) != 0)
        {
            return;
        }

        NvmlRetryWorker = Task.Run(RetryNvml);
    }

    /// <summary>終了開始時に呼ぶ。以後は新しい NVML の再初期化を始めない（実行中のものは Dispose まで所有する）。</summary>
    public void StopRetries() => Interlocked.Exchange(ref _nvmlStopped, 1);

    private void RetryNvml()
    {
        try
        {
            lock (_nvmlGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _nvmlStopped) != 0 || _nvmlApi is null || !_nvmlPending)
                {
                    return;
                }

                // A Read may have passed the due check with the previous deadline just before the
                // previous attempt recorded its failure; re-check the current deadline so the backoff
                // is never skipped.
                if (_time.GetElapsedTime(Volatile.Read(ref _nvmlFailedAt)) < TimeSpan.FromSeconds(Volatile.Read(ref _nvmlDelaySeconds)))
                {
                    return;
                }

                NvmlOutcome outcome = TryInitNvml(_nvmlApi, _handles.Length, _busIds, ref _nvmlShutdownFailed, out nint[]? handles);
                if (outcome == NvmlOutcome.Ready)
                {
                    _nvml = new NvmlState(handles!);
                    _nvmlPending = false;
                }
                else if (outcome == NvmlOutcome.Unsupported)
                {
                    _nvmlPending = false;
                }
                else
                {
                    _nvmlDelaySeconds = Math.Min(_nvmlDelaySeconds * 2, NvmlRetryMaxSeconds);
                    Volatile.Write(ref _nvmlFailedAt, _time.GetTimestamp());
                }
            }
        }
        catch
        {
            // TryInitNvml does not throw; nothing may escape the worker.
        }
        finally
        {
            Volatile.Write(ref _nvmlQueued, 0);
        }
    }
}
