using System.IO;

namespace MultiCopy.Services;

/// <summary>
/// 应用数据路径的唯一来源：%APPDATA%\MultiCopy 下的各文件与子目录。
/// 此前三个存储服务各自拼了一遍路径；集中到这里是为了让日志有同一处可以引用，
/// 也为了让测试能把数据目录指到临时目录（见 <see cref="OverrideDataDir"/>），不必碰用户真实数据。
/// </summary>
internal static class AppPaths
{
    private static string _dataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MultiCopy");

    /// <summary>数据目录：%APPDATA%\MultiCopy。</summary>
    public static string DataDir => _dataDir;

    /// <summary>全局置顶项索引。</summary>
    public static string PinnedFile => Path.Combine(DataDir, "pinned.json");

    /// <summary>分组（含组内项、组内置顶）索引。</summary>
    public static string GroupsFile => Path.Combine(DataDir, "groups.json");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    public static string SnippetsFile => Path.Combine(DataDir, "snippets.json");

    /// <summary>置顶与分组共用的图片目录。</summary>
    public static string ImagesDir => Path.Combine(DataDir, "images");

    /// <summary>日志目录（%APPDATA%\MultiCopy\logs）。</summary>
    public static string LogsDir => Path.Combine(DataDir, "logs");

    /// <summary>仅测试使用：把数据目录指到别处。生产代码不应调用。</summary>
    internal static void OverrideDataDir(string dir) => _dataDir = Path.GetFullPath(dir);
}
