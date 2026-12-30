using MultiCopy.Models;

namespace MultiCopy.ViewModels;

/// <summary>
/// 片段列表条目包装：把 Snippet 映射为单行显示文本。
/// Title = 名称或内容预览（隐藏内容的锁图标由视图按 <see cref="IsSecret"/> 绘制）；
/// Subtitle = 有名称时的内容预览（隐藏内容打码）。
/// </summary>
public sealed class SnippetEntry
{
    private const string SecretMask = "●●●●●●";

    public Snippet Model { get; }

    public string Title { get; }

    public string Subtitle { get; }

    /// <summary>是否隐藏内容（列表不显示原文、不给全文 tooltip）。</summary>
    public bool IsSecret { get; }

    public SnippetEntry(Snippet model)
    {
        Model = model;
        IsSecret = model.IsSecret;
        string preview = model.IsSecret ? SecretMask : Preview(model.Content);
        Title = string.IsNullOrWhiteSpace(model.Name) ? preview : model.Name.Trim();
        Subtitle = string.IsNullOrWhiteSpace(model.Name) ? string.Empty : preview;
    }

    /// <summary>内容预览：首行、截断 60 字符、多行折叠为 ↵ 结尾。</summary>
    private static string Preview(string content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        // 只扫描首行索引，不能像 content.Split('\n')[0] 那样为整条内容切出全部子字符串
        // （几千行的片段在每次搜索按键时会产生上百 MB 的临时字符串分配）。
        int nl = content.IndexOf('\n');
        int firstLineLen = nl >= 0 ? nl : content.Length;
        while (firstLineLen > 0 && content[firstLineLen - 1] == '\r') firstLineLen--;

        string line = firstLineLen <= 60
            ? content.Substring(0, firstLineLen)
            : content.Substring(0, 60) + "…";
        if (nl >= 0) line += " ↵";
        return line;
    }
}
