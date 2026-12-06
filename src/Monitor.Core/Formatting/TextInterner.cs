using System.Runtime.CompilerServices;
using System.Text;

namespace Monitor.Core.Formatting;

/// <summary>
/// 毎秒の更新で作られる短い表示文字列（"50%"、"12.3 GB"、"↓ 842 Mbps" など）を、内容が同じなら同じ
/// インスタンスで返す小さなキャッシュ（B-07）。
/// 呼び出し側はスタック上の <see cref="Span{T}"/> に整形してから <see cref="Get"/> に渡す。表示が前回と同じなら
/// 文字列は確保されず、変わったときだけ新しい文字列を 1 本作る。整形そのものは従来と同じ BCL の
/// <c>TryFormat</c> / <c>TryWrite</c> を通すので、結果の文字列は <c>ToString</c> と一致する。
/// <para>
/// 4 本連想（4-way）の固定長のハッシュ表で、保持する文字列は最大 <see cref="SlotCount"/> 本・各
/// <see cref="MaxLength"/> 文字まで。組（4 スロット）が埋まったら、輪番で 1 本を置き換えるだけで、増え続けない。
/// 毎秒使う文字列（200 本前後）が同じ組に 5 本以上集まらない限り、使い続ける文字列は置き換わらず確保しない。
/// 書き込みは参照の代入だけなので複数スレッドから呼んでも壊れない（競合しても同じ内容の文字列が 2 本できるだけ）。
/// </para>
/// </summary>
public static class TextInterner
{
    /// <summary>保持するスロット数（<see cref="Ways"/> の倍数かつ 2 の累乗）。</summary>
    internal const int SlotCount = 4096;

    /// <summary>1 つの組のスロット数。</summary>
    internal const int Ways = 4;

    /// <summary>これより長い文字列は保持せず、そのつど作る。</summary>
    internal const int MaxLength = 64;

    private static readonly string?[] Slots = new string?[SlotCount];

    // 組が埋まっているときに置き換えるスロットを順番に選ぶ（競合しても害のない単純なカウンター）。
    private static int s_victim;

    /// <summary><paramref name="text"/> と同じ内容の文字列を返す。保持済みなら確保しない。</summary>
    public static string Get(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return string.Empty;
        }

        if (text.Length > MaxLength)
        {
            return new string(text);
        }

        int hash = string.GetHashCode(text);
        int set = (hash & ((SlotCount / Ways) - 1)) * Ways;

        int empty = -1;
        for (int i = 0; i < Ways; i++)
        {
            string? candidate = Volatile.Read(ref Slots[set + i]);
            if (candidate is null)
            {
                if (empty < 0)
                {
                    empty = set + i;
                }
            }
            else if (candidate.Length == text.Length && text.SequenceEqual(candidate))
            {
                return candidate;
            }
        }

        string created = new(text);
        int target = empty >= 0 ? empty : set + (s_victim++ & (Ways - 1));
        Volatile.Write(ref Slots[target], created);
        return created;
    }

    /// <summary>補間文字列を整形し、内容が同じ文字列を保持済みならそれを返す。<c>string.Create(provider, $"...")</c> の
    /// 確保しない版。整形は <see cref="InternHandler"/> のスタック上のバッファで行う（<c>ArrayPool</c> も、ジェネリックの
    /// <c>AppendFormatted&lt;T&gt;</c> によるボックス化も使わない）。結果が <see cref="MaxLength"/> 文字を超えるときは保持せず、文字列を作る。</summary>
    public static string Format(
        IFormatProvider? provider,
        [InterpolatedStringHandlerArgument("provider")] ref InternHandler handler) =>
        handler.ToInternedString();

    /// <summary>2 つの文字列を連結する（<c>string.Concat</c> と同じ内容）。保持済みなら確保しない。<c>null</c> は空として扱う。</summary>
    public static string Concat(string? a, string? b) => Concat5(a, b, null, null, null);

    /// <summary>3 つの文字列を連結する。<c>null</c> は空として扱う。</summary>
    public static string Concat(string? a, string? b, string? c) => Concat5(a, b, c, null, null);

    /// <summary>5 つの文字列を連結する（要約の "A · B · C" 用）。<c>null</c> は空として扱う。</summary>
    public static string Concat(string? a, string? b, string? c, string? d, string? e) => Concat5(a, b, c, d, e);

    private static string Concat5(string? a, string? b, string? c, string? d, string? e)
    {
        int length = (a?.Length ?? 0) + (b?.Length ?? 0) + (c?.Length ?? 0) + (d?.Length ?? 0) + (e?.Length ?? 0);
        if (length > MaxLength)
        {
            return string.Concat(a, b, c, d, e);
        }

        Span<char> buffer = stackalloc char[MaxLength];
        int written = 0;
        Append(buffer, ref written, a);
        Append(buffer, ref written, b);
        Append(buffer, ref written, c);
        Append(buffer, ref written, d);
        Append(buffer, ref written, e);
        return Get(buffer[..written]);
    }

    private static void Append(Span<char> buffer, ref int written, string? part)
    {
        if (part is null)
        {
            return;
        }

        part.CopyTo(buffer[written..]);
        written += part.Length;
    }
}

/// <summary>
/// <see cref="TextInterner.Format"/> の補間文字列ハンドラー。出力を自分の中の固定長のバッファ（スタック上）へ書く。
/// <c>int</c> / <c>long</c> / <c>ulong</c> / <c>double</c> / <c>string</c> には専用のオーバーロードがあり、ボックス化しない
/// （BCL の <c>DefaultInterpolatedStringHandler.AppendFormatted&lt;T&gt;</c> は、まだ JIT の最適化が済んでいない間
/// 値型を 1 回ごとにボックス化する）。バッファに収まらないときだけ <see cref="StringBuilder"/> に切り替える。
/// </summary>
[InterpolatedStringHandler]
public ref struct InternHandler
{
    private const int Capacity = 96;

    [InlineArray(Capacity)]
    private struct Buffer
    {
        private char _element0;
    }

    private Buffer _buffer;
    private int _length;
    private readonly IFormatProvider? _provider;
    private StringBuilder? _overflow;

    public InternHandler(int literalLength, int formattedCount, IFormatProvider? provider)
    {
        _provider = provider;
    }

    public void AppendLiteral(string value) => AppendString(value);

    public void AppendFormatted(string? value) => AppendString(value);

    public void AppendFormatted(int value, string? format = null)
    {
        if (_overflow is null)
        {
            Span<char> free = ((Span<char>)_buffer)[_length..];
            if (value.TryFormat(free, out int written, format, _provider))
            {
                _length += written;
                return;
            }
        }

        AppendString(value.ToString(format, _provider));
    }

    public void AppendFormatted(long value, string? format = null)
    {
        if (_overflow is null)
        {
            Span<char> free = ((Span<char>)_buffer)[_length..];
            if (value.TryFormat(free, out int written, format, _provider))
            {
                _length += written;
                return;
            }
        }

        AppendString(value.ToString(format, _provider));
    }

    public void AppendFormatted(ulong value, string? format = null)
    {
        if (_overflow is null)
        {
            Span<char> free = ((Span<char>)_buffer)[_length..];
            if (value.TryFormat(free, out int written, format, _provider))
            {
                _length += written;
                return;
            }
        }

        AppendString(value.ToString(format, _provider));
    }

    public void AppendFormatted(double value, string? format = null)
    {
        if (_overflow is null)
        {
            Span<char> free = ((Span<char>)_buffer)[_length..];
            if (value.TryFormat(free, out int written, format, _provider))
            {
                _length += written;
                return;
            }
        }

        AppendString(value.ToString(format, _provider));
    }

    /// <summary>上のオーバーロードに当てはまらない型（列挙体など）。ボックス化するので、毎秒の経路では使わない。</summary>
    public void AppendFormatted<T>(T value, string? format = null) =>
        AppendString(value is IFormattable formattable ? formattable.ToString(format, _provider) : value?.ToString());

    private void AppendString(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        if (_overflow is null)
        {
            Span<char> free = ((Span<char>)_buffer)[_length..];
            if (value.AsSpan().TryCopyTo(free))
            {
                _length += value.Length;
                return;
            }

            _overflow = new StringBuilder(((ReadOnlySpan<char>)_buffer)[.._length].ToString(), Capacity * 2);
        }

        _overflow.Append(value);
    }

    internal string ToInternedString() =>
        _overflow is null
            ? TextInterner.Get(((ReadOnlySpan<char>)_buffer)[.._length])
            : TextInterner.Get(_overflow.ToString());
}
