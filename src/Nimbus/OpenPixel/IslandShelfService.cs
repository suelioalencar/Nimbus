using System.IO;
using Nimbus.Core;

namespace Nimbus.OpenPixel;

/// <summary>
/// Shares Nimbus's persistent Shelf file (<c>shelf.json</c>) with the OpenPixel Dynamic Island.
/// Wraps <see cref="ShelfStore"/> and preserves <see cref="SavedFile"/> safety rules.
/// </summary>
public sealed class IslandShelfService
{
    public static IslandShelfService Instance { get; } = new();

    private static readonly string FilePath = Path.Combine(SettingsStore.Folder, "shelf.json");

    private readonly object _sync = new();
    private ShelfStore _store;
    private SavedFileState _fileState;
    private bool _loaded;

    public event Action Changed;

    private IslandShelfService() { }

    public IReadOnlyList<string> Items
    {
        get
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                return _store.Items.ToList();
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                EnsureLoadedLocked();
                return _store.Count;
            }
        }
    }

    public int AddFiles(IEnumerable<string> paths)
    {
        if (paths == null) return 0;

        int added;
        lock (_sync)
        {
            EnsureLoadedLocked();
            added = _store.Add(paths);
            if (added > 0) SaveLocked();
        }

        if (added > 0) Changed?.Invoke();
        return added;
    }

    public bool RemoveFile(string path)
    {
        bool removed;
        lock (_sync)
        {
            EnsureLoadedLocked();
            removed = _store.Remove(path);
            if (removed) SaveLocked();
        }

        if (removed) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        lock (_sync)
        {
            EnsureLoadedLocked();
            _store.Clear();
            SaveLocked();
        }

        Changed?.Invoke();
    }

    public void Reload()
    {
        bool changed;
        lock (_sync)
        {
            var previous = _loaded ? _store.Items.ToList() : null;
            LoadLocked();
            changed = previous == null || !previous.SequenceEqual(_store.Items, StringComparer.OrdinalIgnoreCase);
        }

        if (changed) Changed?.Invoke();
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded) return;
        LoadLocked();
    }

    private void LoadLocked()
    {
        var next = new ShelfStore(p => File.Exists(p) || Directory.Exists(p));
        var state = SavedFile.Load(FilePath, File.Exists, p => next.FromJson(File.ReadAllText(p)));

        if (_loaded && state == SavedFileState.Unreadable)
            return;

        next.PruneMissing();
        _store = next;
        _fileState = state;
        _loaded = true;
    }

    private void SaveLocked()
    {
        if (!SavedFile.MayOverwrite(_fileState)) return;
        try
        {
            Directory.CreateDirectory(SettingsStore.Folder);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, _store.ToJson());
            File.Move(tmp, FilePath, true);
        }
        catch { }
    }
}
