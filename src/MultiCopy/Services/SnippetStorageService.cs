using System.Text.Json;
using MultiCopy.Models;

namespace MultiCopy.Services;

/// <summary>
/// 片段库持久化服务：List&lt;Snippet&gt; 存储到 %APPDATA%\MultiCopy\snippets.json。
/// 容错与原子写入交给 <see cref="JsonFileStore"/>：文件不存在→空列表；损坏→原文件隔离保留
/// （绝不删除）并返回空列表；保存用 .tmp + File.Replace 原子替换。
/// 注意：按用户决定，片段文件明文存储（与 pinned.json 一致），README 提示不要存敏感内容。
/// </summary>
public static class SnippetStorageService
{
    // 路径统一来自 AppPaths（测试可把数据目录指到临时目录，不碰用户真实数据）
    private static string FilePath => AppPaths.SnippetsFile;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>加载片段库。文件不存在或损坏返回空列表（损坏文件由 JsonFileStore 隔离保留）。</summary>
    public static List<Snippet> Load()
    {
        if (!JsonFileStore.TryLoad(FilePath, JsonOptions, out List<Snippet>? list, out _) || list == null)
            return new List<Snippet>();

        try
        {
            // 兜底归一化：字段缺失/非法的条目剔除，其余保留
            list.RemoveAll(s => s == null || string.IsNullOrEmpty(s.Content));
            return list;
        }
        catch (Exception ex)
        {
            AppLog.Error("片段库归一化失败，本次按空列表启动", ex);
            return new List<Snippet>();
        }
    }

    /// <summary>保存片段库到磁盘（原子写入）。失败不阻塞主流程（内存态仍生效）。</summary>
    public static void Save(IReadOnlyList<Snippet> snippets)
        => JsonFileStore.Save(FilePath, snippets, JsonOptions);
}
