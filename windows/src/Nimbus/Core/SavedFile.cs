namespace Nimbus.Core;

/// <summary>How reading a saved file at start-up went.</summary>
public enum SavedFileState
{
    /// <summary>There was no file (first run, or it was deleted): saving starts a new one.</summary>
    Missing,
    /// <summary>The file was read: saving replaces it with the current contents.</summary>
    Read,
    /// <summary>
    /// The file is there but couldn't be read (locked, damaged, or encrypted for a profile that can no longer decrypt
    /// it). Saving would replace it with an empty list, so nothing is saved, and nothing derived from it is cleaned up,
    /// for the rest of this session. The next start tries again.
    /// </summary>
    Unreadable,
}

/// <summary>
/// The rule that keeps a saved list (clipboard history, the Shelf) from being overwritten when it couldn't be read.
/// Skipping saves was chosen over moving the file aside: nothing is renamed or deleted, a file that was only locked is
/// read normally on the next start, and the clipboard's image files stay with the list that points to them (a moved
/// list would leave them looking orphaned to the next start's sweep). Plain C# so the tests can link it.
/// </summary>
public static class SavedFile
{
    /// <summary>
    /// Reads <paramref name="path"/> through <paramref name="read"/> when <paramref name="exists"/> says it is there.
    /// <paramref name="read"/> returns false, or throws, when the contents can't be used.
    /// </summary>
    public static SavedFileState Load(string path, Func<string, bool> exists, Func<string, bool> read)
    {
        if (!exists(path)) return SavedFileState.Missing;
        try { return read(path) ? SavedFileState.Read : SavedFileState.Unreadable; }
        catch { return SavedFileState.Unreadable; }
    }

    /// <summary>Whether the file may be written (and things it lists swept) after loading ended in <paramref name="state"/>.</summary>
    public static bool MayOverwrite(SavedFileState state) => state != SavedFileState.Unreadable;
}
