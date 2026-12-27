using System.Text;

namespace MultiCopy.Infrastructure;

/// <summary>
/// 「编辑内容」对话框的快捷整理：把最常见的几类"复制下来不太对"一键修好。
/// 全部是纯函数（不碰 TextBox），便于测试。拆行统一按 '\n' 进行、'\r' 留在行末，
/// 因此原有的行尾风格（CRLF / LF / 混用）在整理后原样保留。
/// </summary>
internal static class TextCleanup
{
    /// <summary>去掉整段开头与末尾的空白。最常见的是复制时顺带上的末尾换行。</summary>
    public static string TrimEnds(string text) => text.Trim();

    /// <summary>删除所有空白行（只有空白、没有内容的行）；其余行及其行尾原样保留。</summary>
    public static string RemoveBlankLines(string text)
        => string.Join("\n", text.Split('\n').Where(line => !IsBlank(line)));

    /// <summary>去掉每一行首尾的空白（顺带抹掉缩进）；空行保留为空行，行尾原样保留。</summary>
    public static string TrimEachLine(string text)
        => string.Join("\n", text.Split('\n').Select(TrimLine));

    /// <summary>
    /// 合并为一行：各行去首尾空白后依次拼接，空行跳过。
    /// 相邻两个字符都是中日韩文字 / 全角标点时不加空格（"改动都⏎在工作区" → "改动都在工作区"），
    /// 其余情况以单个空格分隔（英文单词之间需要空格）。
    /// </summary>
    public static string JoinLines(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0 && !(IsCjk(sb[sb.Length - 1]) && IsCjk(line[0])))
                sb.Append(' ');
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static bool IsBlank(string line) => line.Trim().Length == 0;

    /// <summary>去掉单行首尾空白，但把行尾的 '\r' 留着（它属于行尾风格，不是这一行的内容）。</summary>
    private static string TrimLine(string line)
    {
        bool cr = line.EndsWith('\r');
        var trimmed = line.Trim();
        return cr ? trimmed + "\r" : trimmed;
    }

    /// <summary>是否为中日韩文字或其标点、全角符号（这类字符相连时中间不需要空格）。</summary>
    private static bool IsCjk(char c) =>
        c is >= '\u3000' and <= '\u303F'    // CJK 标点（，。「」）
           or >= '\u3040' and <= '\u30FF'   // 日文假名
           or >= '\u3400' and <= '\u4DBF'   // CJK 扩展 A
           or >= '\u4E00' and <= '\u9FFF'   // CJK 统一表意文字（常用汉字）
           or >= '\uAC00' and <= '\uD7AF'   // 谚文
           or >= '\uFF00' and <= '\uFFEF';  // 全角形式（，！？）
}
