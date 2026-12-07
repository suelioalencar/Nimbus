using PearUI.Launcher;
using Xunit;

namespace PearUI.Tests;

public class UniversalQueryTests
{
    private static int Score(
        UniversalQuery q,
        string name,
        string parentLower = @"c:\users\suelio\documents",
        bool isDir = false,
        bool isNoise = false,
        long sizeBytes = 1024,
        long? modifiedUnix = null,
        bool allowFuzzy = false)
    {
        string lower = name.ToLowerInvariant();
        uint mask = UniversalQuery.ComputeLetterMask(lower);
        long mod = modifiedUnix ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return q.ScoreMatch(name, lower, parentLower, isDir, isNoise, sizeBytes, mod, mask, allowFuzzy);
    }

    [Fact]
    public void Empty_or_whitespace_query_is_empty()
    {
        Assert.True(UniversalQuery.Parse(null).IsEmpty);
        Assert.True(UniversalQuery.Parse("").IsEmpty);
        Assert.True(UniversalQuery.Parse("   \t ").IsEmpty);
    }

    [Fact]
    public void Ranking_orders_exact_prefix_wordstart_substring_noise_recency_and_fuzzy()
    {
        var q = UniversalQuery.Parse("report");
        Assert.True(q.IsSinglePlainTerm);
        Assert.False(q.HasFilters);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long old = now - 200L * 86400L;

        int exact = Score(q, "report", modifiedUnix: now);
        int prefix = Score(q, "report.pdf", modifiedUnix: now);
        int wordStart = Score(q, "annual_report.pdf", modifiedUnix: now);
        int camelWordStart = Score(q, "annualReport.pdf", modifiedUnix: now);
        int substring = Score(q, "myreport.pdf", modifiedUnix: now);
        int noisyExact = Score(q, "report", isNoise: true, modifiedUnix: now);
        int oldExact = Score(q, "report", modifiedUnix: old);
        int fuzzy = Score(q, "r_e_port.pdf", allowFuzzy: true, modifiedUnix: now);
        int noFuzzy = Score(q, "r_e_port.pdf", allowFuzzy: false, modifiedUnix: now);

        Assert.Equal(0, exact >> 8);
        Assert.Equal(1, prefix >> 8);
        Assert.Equal(2, wordStart >> 8);
        Assert.Equal(2, camelWordStart >> 8);
        Assert.Equal(3, substring >> 8);
        Assert.Equal(5, fuzzy >> 8);
        Assert.Equal(-1, noFuzzy);

        Assert.True(exact < oldExact);
        Assert.True(oldExact < noisyExact);
        Assert.True(noisyExact < prefix);
        Assert.True(prefix < wordStart);
        Assert.True(wordStart < substring);
        Assert.True(substring < fuzzy);
    }

    [Fact]
    public void Bloom_mask_filters_fast_and_ignores_wildcards()
    {
        var q = UniversalQuery.Parse("rel*2026");
        uint maskMatch = UniversalQuery.ComputeLetterMask("relatorio_2026.pdf");
        uint maskMiss = UniversalQuery.ComputeLetterMask("invoice_2025.pdf");

        Assert.Equal(q.RequiredMask, maskMatch & q.RequiredMask);
        Assert.NotEqual(q.RequiredMask, maskMiss & q.RequiredMask);
        Assert.False(q.IsSinglePlainTerm);
    }

    [Fact]
    public void Wildcards_and_negation_work()
    {
        var q = UniversalQuery.Parse("rel*.pdf -rascunho -ext:tmp");
        Assert.True(Score(q, "relatorio.pdf") >= 0);
        Assert.Equal(-1, Score(q, "relatorio_rascunho.pdf"));
        Assert.Equal(-1, Score(q, "relatorio.txt"));

        Assert.True(UniversalQuery.MatchesWildcard("Hello_World.txt", "hello*?.txt"));
        Assert.False(UniversalQuery.MatchesWildcard("Hello.txt", "hello*?.txt"));
    }

    [Fact]
    public void Portuguese_and_English_filters_work()
    {
        var extQ = UniversalQuery.Parse("extensao:pdf,docx");
        Assert.True(Score(extQ, "contrato.pdf") >= 0);
        Assert.True(Score(extQ, "contrato.docx") >= 0);
        Assert.Equal(-1, Score(extQ, "contrato.xlsx"));

        var tipoImg = UniversalQuery.Parse("tipo:imagem");
        Assert.True(Score(tipoImg, "foto.png") >= 0);
        Assert.Equal(-1, Score(tipoImg, "video.mp4"));

        var pastaQ = UniversalQuery.Parse("pasta:projetos");
        Assert.True(Score(pastaQ, "Projetos", isDir: true) >= 0);
        Assert.Equal(-1, Score(pastaQ, "Projetos.zip", isDir: false));

        var arquivoQ = UniversalQuery.Parse("arquivo:");
        Assert.True(Score(arquivoQ, "readme.md", isDir: false) >= 0);
        Assert.Equal(-1, Score(arquivoQ, "readme", isDir: true));
    }

    [Fact]
    public void Size_and_date_filters_parse_correctly()
    {
        var emptyQ = UniversalQuery.Parse("tamanho:vazio");
        Assert.True(Score(emptyQ, "empty.txt", sizeBytes: 0) >= 0);
        Assert.Equal(-1, Score(emptyQ, "nonempty.txt", sizeBytes: 1));
        Assert.Equal(-1, Score(emptyQ, "empty_dir", isDir: true, sizeBytes: 0));

        var rangeQ = UniversalQuery.Parse("tam:1,5mb..10mb");
        Assert.True(Score(rangeQ, "a.bin", sizeBytes: 2 * 1024 * 1024) >= 0);
        Assert.Equal(-1, Score(rangeQ, "small.bin", sizeBytes: 512 * 1024));
        Assert.Equal(-1, Score(rangeQ, "big.bin", sizeBytes: 20 * 1024 * 1024));

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var recentQ = UniversalQuery.Parse("data:hoje");
        Assert.True(Score(recentQ, "today.txt", modifiedUnix: now) >= 0);
        Assert.Equal(-1, Score(recentQ, "old.txt", modifiedUnix: now - 5 * 86400L));

        var ageQ = UniversalQuery.Parse("dm:<7d");
        Assert.True(Score(ageQ, "recent.txt", modifiedUnix: now - 2 * 86400L) >= 0);
        Assert.Equal(-1, Score(ageQ, "older.txt", modifiedUnix: now - 10 * 86400L));
    }

    [Fact]
    public void Path_terms_and_LooksLikeAbsolutePath_work()
    {
        var inQ = UniversalQuery.Parse("em:\"program files\"");
        Assert.True(Score(inQ, "app.exe", parentLower: @"c:\program files\my app") >= 0);
        Assert.Equal(-1, Score(inQ, "app.exe", parentLower: @"c:\users\suelio\downloads"));

        var directPath = UniversalQuery.Parse(@"launcher\universal");
        Assert.True(Score(directPath, "UniversalQuery.cs", parentLower: @"c:\dev\pearui\src\pearui\launcher") >= 0);
        Assert.Equal(-1, Score(directPath, "UniversalQuery.cs", parentLower: @"c:\dev\pearui\src\pearui\core"));

        var q = UniversalQuery.Parse("test");
        Assert.True(q.LooksLikeAbsolutePath(@"C:\Users\Suelio"));
        Assert.True(q.LooksLikeAbsolutePath(@"\\server\share"));
        Assert.False(q.LooksLikeAbsolutePath("Users/Suelio"));
    }

    [Fact]
    public void Subsequence_within_span_respects_bound()
    {
        Assert.True(UniversalQuery.IsSubsequenceWithinSpan("pear", "p_e_a_r.txt"));
        Assert.True(UniversalQuery.IsSubsequenceWithinSpan("pear", "p_something_pear.txt"));
        Assert.False(UniversalQuery.IsSubsequenceWithinSpan("pear", "p_xxxxxxxxxxxx_e_a_r.txt"));
    }
}
