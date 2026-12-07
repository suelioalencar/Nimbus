using System.Text.Json;

namespace Nimbus.Core;

/// <summary>
/// What the Shelf holds: an ordered list of file and folder paths, each at most once (Windows paths ignore case).
/// It only remembers where things are; it never copies, moves or deletes a file.
/// Pure logic: this file must not use WPF, WinForms, P/Invoke or SettingsStore (the test project compiles it on its own).
/// Saving to disk is the window's job (see Shell/ShelfWindow.cs).
/// </summary>
public sealed class ShelfStore
{
    private readonly List<string> _items = new();
    private readonly Func<string, bool> _exists;

    /// <param name="exists">Says whether a path is still there (File.Exists || Directory.Exists in the app, a fake in tests).</param>
    public ShelfStore(Func<string, bool> exists)
    {
        _exists = exists ?? throw new ArgumentNullException(nameof(exists));
    }

    /// <summary>The paths in the order they were added.</summary>
    public IReadOnlyList<string> Items => _items;

    public int Count => _items.Count;

    public bool Contains(string path) => !string.IsNullOrWhiteSpace(path) && IndexOf(path) >= 0;

    /// <summary>Is the file still where the Shelf thinks it is? A check that throws (an unplugged drive, a lost share) counts as no.</summary>
    public bool Exists(string path)
    {
        try { return _exists(path); }
        catch { return false; }
    }

    /// <summary>Adds paths to the end, skipping blanks and ones already held. Returns how many were added.</summary>
    public int Add(IEnumerable<string> paths)
    {
        if (paths == null) return 0;
        int added = 0;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p) || IndexOf(p) >= 0) continue;
            _items.Add(p);
            added++;
        }
        return added;
    }

    /// <summary>Takes a path off the Shelf (the file itself is untouched).</summary>
    public bool Remove(string path)
    {
        int i = string.IsNullOrWhiteSpace(path) ? -1 : IndexOf(path);
        if (i < 0) return false;
        _items.RemoveAt(i);
        return true;
    }

    public void Clear() => _items.Clear();

    /// <summary>Drops paths that are no longer there (moved by a drag out, deleted elsewhere). Returns how many went.</summary>
    public int PruneMissing() => _items.RemoveAll(p => !Exists(p));

    public string ToJson() => JsonSerializer.Serialize(_items);

    /// <summary>
    /// Replaces the contents with a saved list. Anything that isn't a JSON array of strings leaves the Shelf empty and
    /// returns false, so the caller knows not to overwrite the file it came from. An empty file is an empty Shelf.
    /// </summary>
    public bool FromJson(string json)
    {
        _items.Clear();
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            Add(doc.RootElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString())
                .ToList());
            return true;
        }
        catch (JsonException) { _items.Clear(); return false; }
    }

    private int IndexOf(string path) => _items.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
}
