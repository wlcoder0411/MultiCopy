using System.IO;
using System.Text.Json;
using MultiCopy.Models;

namespace MultiCopy.Services;

/// <summary>
/// 片段库持久化服务：List&lt;Snippet&gt; 存储到 %APPDATA%\MultiCopy\snippets.json。
/// 照搬 SettingsStorageService 的容错与原子写入策略：
/// 文件不存在→空列表；损坏→删除重建返回空列表；保存用 .tmp + File.Replace 原子替换。
/// 注意：按用户决定，片段文件明文存储（与 pinned.json 一致），README 提示不要存敏感内容。
/// </summary>
public static class SnippetStorageService
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MultiCopy");

    private static readonly string FilePath = Path.Combine(AppDataDir, "snippets.json");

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
            System.Diagnostics.Debug.WriteLine($"[SnippetStorage] 归一化失败，返回空列表: {ex.Message}");
            return new List<Snippet>();
        }
    }

    /// <summary>保存片段库到磁盘（原子写入）。失败不阻塞主流程（内存态仍生效）。</summary>
    public static void Save(IReadOnlyList<Snippet> snippets)
        => JsonFileStore.Save(FilePath, snippets, JsonOptions);
}
