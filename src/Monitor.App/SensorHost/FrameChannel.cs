using System.IO;
using System.Runtime.CompilerServices;
using Monitor.Core.SensorHost;

namespace Monitor.App.SensorHost;

/// <summary>1 つのフレームの読み取りの結果。</summary>
internal enum FrameReadStatus
{
    /// <summary>1 つのフレームを読んだ。</summary>
    Frame,

    /// <summary>相手が閉じた（または読み取りに失敗した）。</summary>
    Closed,

    /// <summary>ヘッダーが壊れている（長さの上限超え・予約が 0 でない・未知の種別）。即座に切断する。</summary>
    Invalid,

    /// <summary>受け手（<see cref="IFrameHandler"/>）がフレームを拒んだ（想定外の種別・壊れたペイロード）。</summary>
    Rejected,
}

/// <summary><see cref="FrameChannel.RunReceiveLoopAsync"/> が、届いたフレームごとに同期で呼ぶ受け手。</summary>
internal interface IFrameHandler
{
    /// <summary>フレームを 1 つ処理する。続けるなら true、切断するなら false。<paramref name="payload"/> は呼び出しの間だけ有効。</summary>
    bool OnFrame(WireMessageType type, ReadOnlySpan<byte> payload);
}

/// <summary>
/// パイプの上でフレームを読み書きする（B-19、§4.3）。受信と送信のバッファ（各 <see cref="ThermalWire.BufferSize"/>）を 1 つずつ持ち、
/// 使い回す。読み手は 1 つだけ。定常の受信は <see cref="RunReceiveLoopAsync"/>（接続ごとに 1 つの非同期メソッドの中で読み続け、
/// フレームごとに受け手を同期で呼ぶ）で行い、確保しない。パイプの非同期の読み取りは .NET が値の待機元を使い回すので、
/// 1 回あたりの確保はほぼ 0。フレームごとに非同期メソッドを呼ぶと、その状態の箱を毎回確保するため、握手のような
/// まれな読み取りだけ <see cref="ReadFrameAsync"/> を使う。
/// 送信は、ホストは 1 つのループだけが <see cref="WriteFrameAsync"/> を呼び、UI はまれな送信を <see cref="WriteFrame"/> で行う。
/// </summary>
internal sealed class FrameChannel : IDisposable
{
    private readonly Stream _stream;
    private readonly byte[] _receive = new byte[ThermalWire.BufferSize];
    private readonly byte[] _send = new byte[ThermalWire.BufferSize];
    private readonly object _syncSendGate = new();
    private int _disposed;

    public FrameChannel(Stream stream)
    {
        _stream = stream;
    }

    public Stream Stream => _stream;

    /// <summary>送信のバッファ。<see cref="ThermalWire"/> の符号化に渡し、書いたバイト数を <see cref="WriteFrameAsync"/> に渡す。</summary>
    public byte[] SendBuffer => _send;

    public WireMessageType LastType { get; private set; }

    public int LastPayloadLength { get; private set; }

    /// <summary>直近に読んだフレームのペイロード。次の <see cref="ReadFrameAsync"/> まで有効。</summary>
    public ReadOnlySpan<byte> LastPayload => _receive.AsSpan(ThermalWire.HeaderSize, LastPayloadLength);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// 閉じる・壊れる・受け手が拒むまで、フレームを読み続ける。フレームごとの確保はない（入れ子の非同期メソッドを使わない）。
    /// 例外は投げず、終わった理由を返す。
    /// </summary>
    public async Task<FrameReadStatus> RunReceiveLoopAsync(IFrameHandler handler)
    {
        try
        {
            while (true)
            {
                int received = 0;
                while (received < ThermalWire.HeaderSize)
                {
                    int read = await _stream.ReadAsync(_receive.AsMemory(received, ThermalWire.HeaderSize - received)).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return FrameReadStatus.Closed;
                    }

                    received += read;
                }

                if (!ThermalWire.TryReadHeader(_receive, out int length, out WireMessageType type))
                {
                    return FrameReadStatus.Invalid;
                }

                int end = ThermalWire.HeaderSize + length;
                while (received < end)
                {
                    int read = await _stream.ReadAsync(_receive.AsMemory(received, end - received)).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return FrameReadStatus.Closed;
                    }

                    received += read;
                }

                LastType = type;
                LastPayloadLength = length;
                if (!handler.OnFrame(type, _receive.AsSpan(ThermalWire.HeaderSize, length)))
                {
                    return FrameReadStatus.Rejected;
                }
            }
        }
        catch
        {
            return FrameReadStatus.Closed;
        }
    }

    /// <summary>次のフレームを 1 つ読む（握手などのまれな読み取り用）。例外は投げず、閉じた・失敗は <see cref="FrameReadStatus.Closed"/>。</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<FrameReadStatus> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await ReadExactlyAsync(0, ThermalWire.HeaderSize, cancellationToken).ConfigureAwait(false))
            {
                return FrameReadStatus.Closed;
            }

            if (!ThermalWire.TryReadHeader(_receive, out int length, out WireMessageType type))
            {
                return FrameReadStatus.Invalid;
            }

            if (length > 0 && !await ReadExactlyAsync(ThermalWire.HeaderSize, length, cancellationToken).ConfigureAwait(false))
            {
                return FrameReadStatus.Closed;
            }

            LastType = type;
            LastPayloadLength = length;
            return FrameReadStatus.Frame;
        }
        catch
        {
            return FrameReadStatus.Closed;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> ReadExactlyAsync(int offset, int count, CancellationToken cancellationToken)
    {
        int end = offset + count;
        while (offset < end)
        {
            int read = await _stream.ReadAsync(_receive.AsMemory(offset, end - offset), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    /// <summary>送信のバッファの先頭 <paramref name="frameLength"/> バイトを送る。失敗したら false（例外は投げない）。</summary>
    public async ValueTask<bool> WriteFrameAsync(int frameLength, CancellationToken cancellationToken = default)
    {
        if (frameLength <= 0)
        {
            return false;
        }

        try
        {
            await _stream.WriteAsync(_send.AsMemory(0, frameLength), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>まれな送信（UI の Hello・Configure・Shutdown）を同期で送る。複数のスレッドから呼べる。失敗したら false。</summary>
    public bool WriteFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty || IsDisposed)
        {
            return false;
        }

        try
        {
            lock (_syncSendGate)
            {
                _stream.Write(frame);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _stream.Dispose();
        }
        catch
        {
            // 閉じる失敗は無視する。
        }
    }
}
