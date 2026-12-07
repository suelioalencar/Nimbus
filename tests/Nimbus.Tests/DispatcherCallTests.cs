using System.Text.RegularExpressions;
using Xunit;

namespace Nimbus.Tests;

// Dispatcher.BeginInvoke(Delegate, params object[]) accepts any method group, so a method that takes a parameter
// (even an optional one, like ShowSettings(string page = null)) compiles fine and then throws
// TargetParameterCountException on the UI thread, where it is only logged. Wrap such calls in a lambda instead:
// BeginInvoke(() => ShowSettings()).
public class DispatcherCallTests
{
    private static readonly Regex Call = new(@"BeginInvoke\(\s*(?:DispatcherPriority\.\w+\s*,\s*)?([A-Za-z_]\w*)\s*[,)]");

    private static string SrcDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var src = Path.Combine(dir.FullName, "src", "Nimbus");
            if (Directory.Exists(src)) return src;
        }
        throw new DirectoryNotFoundException("src/Nimbus not found above " + AppContext.BaseDirectory);
    }

    // Method groups passed to BeginInvoke whose declaration in the same file has parameters.
    public static List<string> BadCalls(string file, string text)
    {
        var bad = new List<string>();
        foreach (Match m in Call.Matches(text))
        {
            var name = m.Groups[1].Value;
            var withParams = new Regex(@"\b(?:void|Task)\s+" + Regex.Escape(name) + @"\s*\(\s*[^)\s]");
            var noParams = new Regex(@"\b(?:void|Task)\s+" + Regex.Escape(name) + @"\s*\(\s*\)");
            if (withParams.IsMatch(text) && !noParams.IsMatch(text))
                bad.Add($"{Path.GetFileName(file)}: BeginInvoke({name})");
        }
        return bad;
    }

    [Fact]
    public void No_method_with_parameters_is_passed_to_BeginInvoke_by_name()
    {
        var bad = Directory.EnumerateFiles(SrcDir(), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => BadCalls(f, File.ReadAllText(f)))
            .ToList();
        Assert.True(bad.Count == 0, "Wrap these in a lambda: " + string.Join("; ", bad));
    }

    [Fact]
    public void Flags_an_optional_parameter()
    {
        const string code = "void ShowSettings(string page = null) { }\nvoid Hook() => Dispatcher.BeginInvoke(ShowSettings);";
        Assert.Single(BadCalls("x.cs", code));
    }

    [Fact]
    public void Allows_a_lambda_and_a_parameterless_method()
    {
        const string code = "void ShowSettings(string page = null) { }\nvoid Quit() { }\n" +
                            "void Hook() { Dispatcher.BeginInvoke(() => ShowSettings()); Dispatcher.BeginInvoke(Quit); " +
                            "Dispatcher.BeginInvoke(DispatcherPriority.Background, Quit); }";
        Assert.Empty(BadCalls("x.cs", code));
    }
}
