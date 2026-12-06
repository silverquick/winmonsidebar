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

            // 識別子が読めるときは、台数にかかわらずバス番号で照合する（1 台ずつでもバス番号が違えば対応付けない）。
            if (nvApiBusIds is not null)
            {
                switch (PairByPciBus(api, nvApiBusIds, result, out nint[]? paired, out int matched))
                {
                    case PciPairing.Transient:
                        return NvmlOutcome.Transient; // PCI 情報の一時的な失敗: 列挙順で確定せず、B-24 の再初期化で照合し直す

                    case PciPairing.Paired:
                        if (matched == 0)
                        {
                            return NvmlOutcome.Unsupported; // どの GPU とも一致しない: 対応付けを信頼できない
                        }

                        handles = paired;
                        initialized = false; // ownership handed to the caller
                        return NvmlOutcome.Ready;
                }

                // Unavailable: この NVML には PCI 情報を読む入口がない。台数が一致するときだけ列挙順に戻る。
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

    internal enum PciPairing { Paired, Unavailable, Transient }

    /// <summary>NVAPI の各 GPU の PCI バス番号と同じバス番号を持つ NVML のデバイスを探して、NVAPI の添字の順に並べる（B-32）。
    /// NVML の列挙順は NVAPI と対応しない（NVIDIA が明記している）ため、列挙順では別の GPU の電力を拾いうる。
    /// 一致が 1 つに定まらない GPU（NVAPI 側または NVML 側で同じバス番号が複数。ドメイン違い）と、一致しない GPU は 0（電力なし）にする。
    /// NVAPI はドメインを返さないため、ドメイン違いで NVML 側の候補が 1 台に見える場合までは区別できない。
    /// <see cref="PciPairing.Unavailable"/>: PCI 情報を読む入口がない（<c>NOT_SUPPORTED</c> / <c>FUNCTION_NOT_FOUND</c> / 入口の欠落）。
    /// 呼び出し側が従来の台数一致の対応付けへ戻す。<see cref="PciPairing.Transient"/>: それ以外の失敗（<c>GPU_IS_LOST</c>・<c>UNKNOWN</c> など）。
    /// 列挙順では確定せず、B-24 の再初期化で照合し直す。</summary>
    internal static PciPairing PairByPciBus(INvmlApi api, uint[] nvApiBusIds, nint[] nvmlHandles, out nint[]? paired, out int matched)
    {
        paired = null;
        matched = 0;
        var buses = new uint[nvmlHandles.Length];
        for (int j = 0; j < nvmlHandles.Length; j++)
        {
            Nvml.NvmlReturn status;
            try
            {
                status = api.GetPciBus(nvmlHandles[j], out _, out buses[j]);
            }
            catch (EntryPointNotFoundException)
            {
                return PciPairing.Unavailable; // 必須の入口は揃っていても、PCI 情報の入口だけ無い nvml.dll
            }

            if (status == Nvml.NvmlReturn.NotSupported || status == Nvml.NvmlReturn.FunctionNotFound)
            {
                return PciPairing.Unavailable;
            }

            if (status != Nvml.NvmlReturn.Success)
            {
                return PciPairing.Transient;
            }
        }

        var result = new nint[nvApiBusIds.Length];
        for (int i = 0; i < nvApiBusIds.Length; i++)
        {
            bool uniqueOnNvApi = true;
            for (int k = 0; k < nvApiBusIds.Length; k++)
            {
                if (k != i && nvApiBusIds[k] == nvApiBusIds[i])
                {
                    uniqueOnNvApi = false;
                    break;
                }
            }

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

            if (uniqueOnNvApi && hits == 1)
            {
                result[i] = nvmlHandles[found];
                matched++;
            }
        }

        paired = result;
        return PciPairing.Paired;
    }

    /// <summary>NVAPI の各 GPU の PCI バス番号を読む。1 台でも取れないときは null（識別子なし。台数一致の対応付けへ戻る）。
    /// 重複は読めた情報として返し、照合側で曖昧な GPU の電力を出さない。</summary>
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
