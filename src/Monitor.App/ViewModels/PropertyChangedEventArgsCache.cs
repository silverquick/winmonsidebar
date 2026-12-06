using System.Collections.Concurrent;
using System.ComponentModel;

namespace Monitor.App.ViewModels;

/// <summary>
/// プロパティ名ごとの <see cref="PropertyChangedEventArgs"/> を使い回す（B-07）。毎秒の更新で値が変わるたびに
/// <c>new PropertyChangedEventArgs(...)</c> を作らない。ビューモデルと各行のビューモデルで共有する。
/// </summary>
internal static class PropertyChangedEventArgsCache
{
    private static readonly ConcurrentDictionary<string, PropertyChangedEventArgs> Cache = new(StringComparer.Ordinal);

    public static PropertyChangedEventArgs Get(string? propertyName) =>
        Cache.GetOrAdd(propertyName ?? string.Empty, static name => new PropertyChangedEventArgs(name));
}
