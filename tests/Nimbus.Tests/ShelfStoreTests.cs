using Nimbus.Core;
using Xunit;

namespace Nimbus.Tests;

public class ShelfStoreTests
{
    private static ShelfStore Store(params string[] existing)
    {
        var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        return new ShelfStore(p => set.Contains(p));
    }

    [Fact]
    public void Add_keeps_the_order_files_arrived_in()
    {
        var s = Store();
        s.Add(new[] { @"C:\a.txt", @"C:\b.txt" });
        s.Add(new[] { @"C:\c.txt" });
        Assert.Equal(new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" }, s.Items);
    }

    [Fact]
    public void Add_ignores_a_path_already_held_whatever_its_case()
    {
        var s = Store();
        s.Add(new[] { @"C:\Docs\Report.pdf" });
        int added = s.Add(new[] { @"c:\docs\REPORT.PDF", @"C:\Docs\Other.pdf", @"C:\Docs\other.PDF" });
        Assert.Equal(1, added);
        Assert.Equal(new[] { @"C:\Docs\Report.pdf", @"C:\Docs\Other.pdf" }, s.Items);
    }

    [Fact]
    public void Add_skips_null_and_blank_paths()
    {
        var s = Store();
        Assert.Equal(0, s.Add(new[] { null, "", "   " }));
        Assert.Equal(0, s.Add(null));
        Assert.Empty(s.Items);
    }

    [Fact]
    public void Remove_takes_out_only_that_path_case_insensitively()
    {
        var s = Store();
        s.Add(new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt" });
        Assert.True(s.Remove(@"c:\B.TXT"));
        Assert.False(s.Remove(@"C:\missing.txt"));
        Assert.Equal(new[] { @"C:\a.txt", @"C:\c.txt" }, s.Items);
    }

    [Fact]
    public void Clear_empties_the_shelf()
    {
        var s = Store();
        s.Add(new[] { @"C:\a.txt", @"C:\b.txt" });
        s.Clear();
        Assert.Empty(s.Items);
    }

    [Fact]
    public void PruneMissing_drops_only_paths_that_no_longer_exist_and_keeps_order()
    {
        var s = Store(@"C:\a.txt", @"C:\c.txt");
        s.Add(new[] { @"C:\a.txt", @"C:\b.txt", @"C:\c.txt", @"C:\d.txt" });
        int removed = s.PruneMissing();
        Assert.Equal(2, removed);
        Assert.Equal(new[] { @"C:\a.txt", @"C:\c.txt" }, s.Items);
    }

    [Fact]
    public void PruneMissing_treats_a_throwing_check_as_missing()
    {
        var s = new ShelfStore(p => p.EndsWith("ok") ? true : throw new IOException("offline share"));
        s.Add(new[] { @"C:\ok", @"\\server\gone" });
        s.PruneMissing();
        Assert.Equal(new[] { @"C:\ok" }, s.Items);
    }

    [Fact]
    public void Exists_uses_the_supplied_check()
    {
        var s = Store(@"C:\here.txt");
        Assert.True(s.Exists(@"C:\here.txt"));
        Assert.False(s.Exists(@"C:\gone.txt"));
    }

    [Fact]
    public void Json_round_trip_keeps_items_and_order()
    {
        var s = Store();
        string accented = @"C:\" + new string(new[] { (char)0xFC, (char)0xEF, (char)0xE9 }) + ".txt";   // non-ASCII name
        s.Add(new[] { @"C:\z.txt", @"D:\Folder With Spaces\a.png", accented });
        var copy = Store();
        copy.FromJson(s.ToJson());
        Assert.Equal(s.Items, copy.Items);
    }

    [Fact]
    public void FromJson_replaces_what_was_there_and_dedupes()
    {
        var s = Store();
        s.Add(new[] { @"C:\old.txt" });
        s.FromJson("[\"C:\\\\a.txt\",\"c:\\\\A.TXT\",\"C:\\\\b.txt\"]");
        Assert.Equal(new[] { @"C:\a.txt", @"C:\b.txt" }, s.Items);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("[1,2,")]
    [InlineData("null")]
    public void FromJson_with_bad_input_leaves_an_empty_shelf(string json)
    {
        var s = Store();
        s.Add(new[] { @"C:\old.txt" });
        s.FromJson(json);
        Assert.Empty(s.Items);
    }

    [Fact]
    public void FromJson_skips_non_string_entries()
    {
        var s = Store();
        s.FromJson("[\"C:\\\\a.txt\", 5, null, \"\", \"C:\\\\b.txt\"]");
        Assert.Equal(new[] { @"C:\a.txt", @"C:\b.txt" }, s.Items);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("[1,2,")]
    [InlineData("null")]
    public void FromJson_reports_a_file_it_could_not_use(string json)
    {
        Assert.False(Store().FromJson(json)); // the caller then keeps the file instead of overwriting it
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("[\"C:\\\\a.txt\"]")]
    public void FromJson_reports_a_list_it_read(string json)
    {
        Assert.True(Store().FromJson(json));
    }
}
