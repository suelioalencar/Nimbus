using System.Globalization;
using Nimbus.Launcher;
using Xunit;

namespace Nimbus.Tests;

public class CalculatorTests
{
    private static (string Result, string Read) Calc(string q, bool english = false) =>
        Calculator.TryEvaluate(q, english, CultureInfo.GetCultureInfo(english ? "en-US" : "pt-BR"), out var result, out var read)
            ? (result, read) : (null, null);

    [Theory]
    [InlineData("2,5*2", "5")]
    [InlineData("380*1,73*0,92", "604,808")]
    [InlineData("1.500,50+1", "1.501,5")]
    [InlineData("1,500.50+1", "1.501,5")]
    [InlineData("100000*100000", "10.000.000.000")]
    [InlineData("15% * 200", "30")]
    [InlineData("2.5*2", "5")]
    [InlineData("1.000.000+1", "1.000.001")]
    [InlineData("1,500+1", "2,5")]
    [InlineData("2+2", "4")]
    [InlineData("12*(3+4)", "84")]
    [InlineData("10/4", "2,5")]
    [InlineData("6x7", "42")]
    [InlineData("6×7", "42")]
    [InlineData("8÷2", "4")]
    [InlineData("2^10", "1.024")]
    [InlineData("2^3^2", "512")]
    [InlineData("-2^2", "-4")]
    [InlineData("(-2)^2", "4")]
    [InlineData("2^-1", "0,5")]
    [InlineData("-(3+4)*-2", "14")]
    [InlineData("200+10%", "200,1")]
    [InlineData("0,1+0,2", "0,3")]
    public void Portuguese(string query, string expected) => Assert.Equal(expected, Calc(query).Result);

    [Theory]
    [InlineData("1,500+1", "1,501")]
    [InlineData("1,000,000*2", "2,000,000")]
    [InlineData("1,500.50+1", "1,501.5")]
    [InlineData("1.500,50+1", "1,501.5")]
    [InlineData("2,5*2", "5")]
    [InlineData("0,500+0", "0.5")]
    [InlineData("1.5*2", "3")]
    public void English(string query, string expected) => Assert.Equal(expected, Calc(query, english: true).Result);

    [Theory]
    [InlineData("")]
    [InlineData("42")]
    [InlineData("1,5")]
    [InlineData("abc+1")]
    [InlineData("1/0")]
    [InlineData("2+")]
    [InlineData("-")]
    [InlineData("10 % 3")]
    [InlineData("(1+2")]
    [InlineData("1+2)")]
    [InlineData("192.168.0.1+1")]
    [InlineData("1,2,3+1")]
    [InlineData("9^9^9")]
    public void Ignores_what_is_not_a_calculation(string query) => Assert.Null(Calc(query).Result);

    [Theory]
    [InlineData("1.500,50+1", "1500,5 + 1")]
    [InlineData("380*1,73*0,92", "380 × 1,73 × 0,92")]
    [InlineData("15% * 200", "15% × 200")]
    [InlineData("-(3+4)/-2", "-(3 + 4) ÷ -2")]
    public void Shows_how_the_expression_was_read(string query, string read) => Assert.Equal(read, Calc(query).Read);
}
