using System.Runtime.InteropServices;

namespace Monitor.Windows.Native;

/// <summary>
/// <c>NtQuerySystemInformation(SystemProcessInformation)</c> が返す全プロセスの一覧を、使い回すネイティブの
/// バッファに読み込んで走査する（B-07）。<c>Process.GetProcesses()</c> は 2 秒ごとに全プロセスと全スレッドの
/// マネージドオブジェクトを作り（500 プロセスで約 900 KB）、ガベージを大量に出していた。このクラスは
/// マネージドの確保をしない。
/// <para>
/// 構造体の配置は x64 の <c>SYSTEM_PROCESS_INFORMATION</c>（.NET 自身の <c>NtProcessInfoHelper</c> と同じ）。
/// x64 以外では <see cref="Refresh"/> が <c>false</c> を返す。走査は <see cref="Refresh"/> の直後から次の
/// <see cref="Refresh"/> までの間だけ有効で、スレッドセーフではない（呼び出し側が 1 スレッドで使う）。
/// </para>
/// </summary>
internal sealed unsafe class SystemProcessTable : IProcessList, IDisposable
{
    private const int SystemProcessInformationClass = 5;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint StatusBufferTooSmall = 0xC0000023;
    private const int InitialCapacity = 1 << 20;
    private const int MaxCapacity = 256 << 20;
    private const int MinimumEntrySize = 0x100;

    private byte* _buffer;
    private int _capacity;
    private int _length;
    private bool _disposed;

    /// <summary>ネイティブバッファを確保した回数（初回と、容量が足りなかったときの拡張）。使い回しの確認用。</summary>
    internal int AllocationCount { get; private set; }

    /// <summary>現在のバッファの容量（バイト）。</summary>
    internal int Capacity => _capacity;

    /// <summary>直近の <see cref="Refresh"/> が読み込んだバイト数（走査の範囲）。</summary>
    internal int Length => _length;

    /// <summary>プロセス一覧を読み込み直す。失敗したら <c>false</c>（その時点の走査結果は無効）。例外は投げない。</summary>
    public bool Refresh()
    {
        _length = 0;
        if (_disposed || IntPtr.Size != 8)
        {
            return false;
        }

        try
        {
            if (_buffer == null)
            {
                Allocate(InitialCapacity);
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                int status = Ntdll.NtQuerySystemInformation(SystemProcessInformationClass, (IntPtr)_buffer, _capacity, out int needed);
                if (status >= 0)
                {
                    _length = Math.Min(_capacity, needed > 0 ? needed : _capacity);
                    return _length >= MinimumEntrySize;
                }

                uint code = unchecked((uint)status);
                if (code is not (StatusInfoLengthMismatch or StatusBufferTooSmall))
                {
                    return false;
                }

                // 取得の間にスレッドが増えることがあるので、必要量に余裕を足して取り直す。
                long wanted = Math.Max((long)needed + (128 << 10), (long)_capacity + (64 << 10));
                if (wanted > MaxCapacity)
                {
                    return false;
                }

                Allocate((int)wanted);
            }
        }
        catch
        {
            // 例外は外へ出さない。
        }

        return false;
    }

    /// <summary>最初のプロセスの位置（バッファの先頭からのオフセット）。<c>Refresh</c> が成功していなければ -1。</summary>
    public int First => _length >= MinimumEntrySize ? 0 : -1;

    /// <summary><paramref name="offset"/> の次のプロセスの位置。最後なら -1。</summary>
    public int Next(int offset)
    {
        uint next = *(uint*)(_buffer + offset);
        if (next == 0)
        {
            return -1;
        }

        long target = (long)offset + next;
        return target + MinimumEntrySize <= _length ? (int)target : -1;
    }

    public int Pid(int offset) => (int)*(nint*)(_buffer + offset + 80);

    /// <summary>プロセスの作成時刻（FILETIME の 100ns 単位）。</summary>
    public ulong CreateTime(int offset) => *(ulong*)(_buffer + offset + 32);

    /// <summary>CPU 時間（ユーザー + カーネル、100ns 単位）。プロセスのハンドルを開かずに読めるので、非昇格でも
    /// SYSTEM のサービスや昇格したプロセスの値が取れる（B-19 の段階 0 で、非昇格の <c>OpenProcess</c> は 520 件中 183 件が拒否された）。</summary>
    public ulong CpuTime(int offset) => *(ulong*)(_buffer + offset + 40) + *(ulong*)(_buffer + offset + 48);

    /// <summary>ワーキング セットのバイト数。</summary>
    public ulong WorkingSetBytes(int offset) => *(nuint*)(_buffer + offset + 144);

    /// <summary>イメージ名（<c>.exe</c> を含むそのままの名前）。名前を持たない（System Idle Process など）ときは空。
    /// 次の <see cref="Refresh"/> までの間だけ有効。</summary>
    public ReadOnlySpan<char> ImageName(int offset)
    {
        byte* entry = _buffer + offset;
        int lengthBytes = *(ushort*)(entry + 56);
        byte* name = *(byte**)(entry + 64);
        if (lengthBytes == 0 || name == null || name < _buffer || name + lengthBytes > _buffer + _length)
        {
            return default;
        }

        return new ReadOnlySpan<char>(name, lengthBytes / 2);
    }

    /// <summary>.NET の <c>Process.ProcessName</c> と同じ短い名前。PID 0 は "Idle"、末尾の ".exe"（大文字小文字を区別しない）と
    /// パスの区切りより前を除く。名前を持たなければ空。</summary>
    public ReadOnlySpan<char> ShortName(int offset) => Pid(offset) == 0 ? "Idle".AsSpan() : ShortName(ImageName(offset));

    internal static ReadOnlySpan<char> ShortName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            return default;
        }

        int slash = -1;
        int period = -1;
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '\\')
            {
                slash = i;
            }
            else if (name[i] == '.')
            {
                period = i;
            }
        }

        if (period == -1)
        {
            period = name.Length - 1;
        }
        else if (name[period..].Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            period--;
        }
        else
        {
            period = name.Length - 1;
        }

        slash = slash == -1 ? 0 : slash + 1;
        return period < slash ? default : name.Slice(slash, period - slash + 1);
    }

    private void Allocate(int capacity)
    {
        byte* previous = _buffer;
        AllocationCount++;
        _buffer = (byte*)NativeMemory.Alloc((nuint)capacity);
        _capacity = capacity;
        _length = 0;
        if (previous != null)
        {
            NativeMemory.Free(previous);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (_buffer != null)
        {
            NativeMemory.Free(_buffer);
            _buffer = null;
        }

        _capacity = 0;
        _length = 0;
    }
}

/// <summary>プロセスの一覧を位置（オフセット）で走査する入口。本番は <see cref="SystemProcessTable"/>。テストは固定の一覧に差し替える。</summary>
internal interface IProcessList
{
    bool Refresh();

    int First { get; }

    int Next(int offset);

    int Pid(int offset);

    ulong CreateTime(int offset);

    /// <summary>CPU 時間（ユーザー + カーネル、100ns 単位）。既定は 0（CPU 時間を持たない一覧。テスト用）。</summary>
    ulong CpuTime(int offset) => 0;

    ulong WorkingSetBytes(int offset);

    ReadOnlySpan<char> ShortName(int offset);
}
