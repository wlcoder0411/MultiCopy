using MultiCopy.Infrastructure;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>「编辑内容」对话框的快捷整理。重点：修正常见问题的同时，行尾风格与不该动的行保持原样。</summary>
public sealed class TextCleanupTests
{
    [Theory]
    [InlineData("  hello \r\n", "hello")]        // 末尾换行 + 首尾空白
    [InlineData("改动都在工作区\n", "改动都在工作区")]
    [InlineData("\u3000全角空格\u3000", "全角空格")] // 全角空格也算空白
    [InlineData("", "")]
    public void TrimEnds_RemovesOuterWhitespace(string input, string expected)
        => Assert.Equal(expected, TextCleanup.TrimEnds(input));

    [Fact]
    public void RemoveBlankLines_DropsWhitespaceOnlyLines_KeepsLineEndings()
    {
        Assert.Equal("a\r\nb", TextCleanup.RemoveBlankLines("a\r\n\r\n \r\nb")); // CRLF 保留
        Assert.Equal("a\nb", TextCleanup.RemoveBlankLines("a\n\n\t\nb"));        // LF 保留
        Assert.Equal("a\r\nb\nc", TextCleanup.RemoveBlankLines("a\r\n\nb\nc"));  // 混用也原样
    }

    [Fact]
    public void TrimEachLine_RemovesIndentation_KeepsBlankLinesAndLineEndings()
    {
        Assert.Equal("a\r\n\r\nb", TextCleanup.TrimEachLine("  a \r\n\t\r\n   b"));
        Assert.Equal("x\ny", TextCleanup.TrimEachLine("\tx\n  y  "));
    }

    [Theory]
    [InlineData("改动都\n在工作区", "改动都在工作区")]       // 中文之间不加空格
    [InlineData("Hello\nworld", "Hello world")]           // 英文之间加空格
    [InlineData("版本 1.0\n更新说明", "版本 1.0 更新说明")] // 数字与中文之间加空格
    [InlineData("第一行，\n第二行。", "第一行，第二行。")]   // 中文标点算作中文
    [InlineData("a\n\n\nb", "a b")]                       // 空行跳过
    [InlineData("  a  \n  b  ", "a b")]                   // 行首尾空白去掉
    [InlineData("single", "single")]
    public void JoinLines_InsertsSpaceOnlyWhereNeeded(string input, string expected)
        => Assert.Equal(expected, TextCleanup.JoinLines(input));
}
