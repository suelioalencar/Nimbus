using Nimbus.Launcher;
using Xunit;

namespace Nimbus.Tests;

public class AccentTests
{
    private static int Score(string query, string name, string parent = @"c:\docs", long size = 10)
    {
        var q = UniversalQuery.Parse(query);
        string lower = name.ToLowerInvariant();
        return q.ScoreMatch(name, lower, parent.ToLowerInvariant(), false, false, size, DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            UniversalQuery.ComputeLetterMask(lower), false);
    }

    [Theory]
    [InlineData("relatorio", "Relatório.pdf")]
    [InlineData("memoria calculo", "Memória de Cálculo.xlsx")]
    [InlineData("relatório", "Relatorio.pdf")]
    [InlineData("MEMÓRIA CÁLCULO", "memoria de calculo.xlsx")]
    [InlineData("orcamento", "Orçamento São João.docx")]
    [InlineData("relat*.pdf", "Relatório.pdf")]
    [InlineData("relatorio", "Relato\u0301rio.pdf")]                 // decomposed (NFD) name
    public void Accents_do_not_matter_either_way(string query, string name) => Assert.True(Score(query, name) >= 0, $"{query} / {name}");

    [Fact]
    public void Ranks_as_if_there_were_no_accents()
    {
        Assert.Equal(Score("relatorio", "Relatorio.pdf"), Score("relatorio", "Relatório.pdf"));
        Assert.Equal(1, Score("relatorio", "Relatório.pdf") >> 8);
        Assert.Equal(2, Score("calculo", "Memória de Cálculo.xlsx") >> 8);
    }

    [Fact]
    public void Path_filters_exclusions_and_size_filters_ignore_accents_too()
    {
        Assert.True(Score("em:suelio plano", "Plano.docx", @"C:\Users\Suélio") >= 0);
        Assert.True(Score(@"suelio\plano", "Plano.docx", @"C:\Users\Suélio") >= 0);
        Assert.Equal(-1, Score("plano -calculo", "Plano de Cálculo.docx"));
        Assert.True(Score("relatorio tam:<1kb", "Relatório.pdf") >= 0);
    }

    [Fact]
    public void Other_scripts_keep_their_letters() => Assert.Equal(-1, Score("май", "маи.txt"));

    [Fact]
    public void Plain_text_is_not_copied()
    {
        string s = @"c:\users\docs\report 1.pdf";
        Assert.Same(s, TextFold.Fold(s));
        Assert.Equal("acao", TextFold.Fold("AÇÃO"));
    }

    [Theory]
    [InlineData("relatorio")]
    [InlineData("relatório")]
    [InlineData("memoria calculo")]
    [InlineData("em:suelio calculo")]
    public void The_own_index_finds_accented_names(string query)
    {
        var b = new IndexBuilder(@"C:\");
        int root = b.AddBatch(-1, @"C:\", false, new List<RawFsItem> { new("Suélio", true, false, 0, 1) });
        b.AddBatch(root, "Suélio", false, new List<RawFsItem> { new("Relatório de Memória de Cálculo.pdf", false, false, 5, 1) });
        var seg = b.Snapshot(final: true);

        var scanner = new SegmentScanner();
        scanner.Scan(seg, 0, 0, seg.EntryCount, UniversalQuery.Parse(query), false, 10, CancellationToken.None);
        Assert.Equal(1, scanner.Queue.Count);
    }
}
