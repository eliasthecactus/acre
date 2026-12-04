using Acre.Pages.Admin;
using Xunit;

namespace Acre.Tests;

public class CsvTests
{
    [Theory]
    [InlineData("plain", ";", "plain")]
    [InlineData("a;b", ";", "\"a;b\"")]
    [InlineData("a,b", ";", "a,b")]
    [InlineData("say \"hi\"", ",", "\"say \"\"hi\"\"\"")]
    [InlineData("two\nlines", ",", "\"two\nlines\"")]
    [InlineData("=HYPERLINK(\"x\")", ",", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("+1", ",", "'+1")]
    [InlineData("@SUM(A1)", ",", "'@SUM(A1)")]
    [InlineData(null, ",", "")]
    public void Cells_are_quoted_and_formulas_stay_text(string? value, string separator, string expected) =>
        Assert.Equal(expected, Csv.Cell(value, separator));

    [Fact]
    public void Rows_end_with_crlf()
    {
        var csv = Csv.Write(["A", "B"], [["1", null], ["x;y", "z"]], ";");
        Assert.Equal("A;B\r\n1;\r\n\"x;y\";z\r\n", csv);
    }
}
