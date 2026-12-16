using System.Globalization;

namespace BackblazeMonitor.Core;

/// <summary>
/// The latest files named by the logs: path to time (paths are compared case-insensitively, like Windows).
/// <see cref="Merge"/> and <see cref="Set"/> do not limit the size: the caller calls <see cref="Trim"/>, which keeps the
/// <see cref="BzConstants.RecentMax"/> most recent entries.
/// </summary>
public sealed class RecentFileSet
{
    private readonly Dictionary<string, DateTime> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Number of files kept.</summary>
    public int Count => _items.Count;

    /// <summary>Time recorded for a path, or <c>null</c>.</summary>
    public DateTime? this[string path] => _items.TryGetValue(path, out var t) ? t : null;

    /// <summary>
    /// Records the files of a log chunk: the newest time of each file wins, and so does its spelling (the
    /// comparison ignores case, but a dictionary keeps the key it first saw: a file renamed in capitals only
    /// would otherwise keep showing its old name).
    /// </summary>
    public void Merge(IEnumerable<RecentFile> files)
    {
        foreach (var x in files)
        {
            if (_items.TryGetValue(x.Path, out var old) && x.Time <= old) continue;
            _items.Remove(x.Path);
            _items[x.Path] = x.Time;
        }
    }

    /// <summary>Beyond <paramref name="max"/> entries, the oldest drop out.</summary>
    public void Trim(int max = BzConstants.RecentMax)
    {
        if (_items.Count <= max) return;
        foreach (var kv in _items.OrderByDescending(kv => kv.Value).Skip(max).ToList()) _items.Remove(kv.Key);
    }

    /// <summary>
    /// Sets or overwrites the time of one path, without comparing with the time it already has (unlike
    /// <see cref="Merge"/>, where the newest wins). It does not empty the set.
    /// </summary>
    public void Set(string path, DateTime time)
    {
        _items.Remove(path); // otherwise the case-insensitive key keeps its old spelling
        _items[path] = time;
    }

    /// <summary>Removes a path.</summary>
    public bool Remove(string path) => _items.Remove(path);

    /// <summary>Rows from the most recent to the oldest.</summary>
    public IReadOnlyList<RecentFile> Rows() =>
        _items.OrderByDescending(kv => kv.Value).Select(kv => new RecentFile(kv.Value, kv.Key)).ToList();

    /// <summary>
    /// Content of the displayed list as a single string, to rebuild the list only when it changes.
    /// </summary>
    public string Key() => string.Join(
        "\n",
        Rows().Select(r => r.Path + "|" + r.Time.ToString("o", CultureInfo.InvariantCulture)));

    /// <summary>File name of a path: what follows the last backslash or slash (Windows accepts both).</summary>
    public static string FileName(string path) => path.Substring(path.AsSpan().LastIndexOfAny(Separators) + 1);

    private static readonly System.Buffers.SearchValues<char> Separators = System.Buffers.SearchValues.Create("\\/");
}
