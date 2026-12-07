using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

/// <summary>A saved list that can't be read must never be overwritten (it would be lost, and its images swept).</summary>
public class SavedFileTests
{
    [Fact]
    public void A_missing_file_may_be_written()
    {
        bool readCalled = false;
        var state = SavedFile.Load("x", _ => false, _ => { readCalled = true; return true; });
        Assert.Equal(SavedFileState.Missing, state);
        Assert.False(readCalled);
        Assert.True(SavedFile.MayOverwrite(state));
    }

    [Fact]
    public void A_file_that_was_read_may_be_written()
    {
        var state = SavedFile.Load("x", _ => true, _ => true);
        Assert.Equal(SavedFileState.Read, state);
        Assert.True(SavedFile.MayOverwrite(state));
    }

    [Fact]
    public void A_file_that_throws_while_read_is_kept()
    {
        var state = SavedFile.Load("x", _ => true, _ => throw new IOException("locked"));
        Assert.Equal(SavedFileState.Unreadable, state);
        Assert.False(SavedFile.MayOverwrite(state));
    }

    [Fact]
    public void A_file_whose_contents_are_rejected_is_kept()
    {
        var state = SavedFile.Load("x", _ => true, _ => false);
        Assert.Equal(SavedFileState.Unreadable, state);
        Assert.False(SavedFile.MayOverwrite(state));
    }

    [Fact]
    public void A_damaged_shelf_file_is_reported_as_unreadable()
    {
        var store = new ShelfStore(_ => true);
        var state = SavedFile.Load("shelf.json", _ => true, _ => store.FromJson("[\"C:\\\\a.txt\","));
        Assert.Equal(SavedFileState.Unreadable, state);
        Assert.False(SavedFile.MayOverwrite(state));
    }
}
