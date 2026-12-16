using System.IO;
using System.Text.Json;
using MultiCopy.Native;
using MultiCopy.State;

namespace MultiCopy.Services;

/// <summary>
/// 用户设置持久化服务。存储到 %APPDATA%\MultiCopy\settings.json。
/// 照搬 PinnedStorageService 的容错与原子写入策略：
/// 文件不存在→默认值；损坏→清空重建返回默认值；保存用 .tmp + File.Replace 原子替换。
/// </summary>
public static class SettingsStorageService
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MultiCopy");

    private static readonly string FilePath = Path.Combine(AppDataDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>默认设置：启用 + Alt+Z。工厂方法：每次返回新实例，调用方可自由修改。</summary>
    public static SettingsDto CreateDefault() => new SettingsDto
    {
        HotkeyEnabled = true,
        Modifiers = (uint)HotkeyModifierKeys.Alt, // 0x0001
        Key = 0x5A, // VK_Z
    };

    public static SettingsDto Load()
    {
        // 读不到（不存在 / 损坏且无可恢复备份）时返回默认值；损坏文件由 JsonFileStore 隔离保留
        if (!JsonFileStore.TryLoad(FilePath, JsonOptions, out SettingsDto? dto, out string? rawJson) || dto == null)
            return CreateDefault();

        try
        {
            // 合法性校验：主键不能为 0
            if (dto.Key <= 0) dto.Key = 0x5A;
            // 片段速取热键兜底：主键不能为 0
            if (dto.SnippetKey <= 0) dto.SnippetKey = 0x53;
            // 兜底归一化：新字段缺失时反序列化为 null
            dto.PastePrefix ??= string.Empty;
            dto.PasteSuffix ??= string.Empty;
            // 序号相关字段兜底（缺失时用默认值）
            if (dto.PrefixSequenceStart < 1) dto.PrefixSequenceStart = 1;
            if (dto.PrefixSequenceCurrent < 1) dto.PrefixSequenceCurrent = dto.PrefixSequenceStart;
            // 队列容量兜底：越界视为无效，回退默认值
            if (dto.MaxQueueItems < AppState.MinQueueItems || dto.MaxQueueItems > AppState.MaxQueueItemsLimit)
                dto.MaxQueueItems = AppState.DefaultMaxQueueItems;
            // 窗口几何合法性兜底：尺寸过小视为无效，回退到 XAML 默认值（主窗口 MinWidth 当前为 368）
            if (dto.WindowWidth is double w && w < 368) dto.WindowWidth = null;
            if (dto.WindowHeight is double h && h < 360) dto.WindowHeight = null;
            // 主题枚举越界兜底
            if ((int)dto.Theme < (int)AppTheme.Dark || (int)dto.Theme > (int)AppTheme.Light)
                dto.Theme = AppTheme.Dark;
            // 兼容旧版单选配置：检测到 pasteSuffixIsPostfix 字段时迁移
            if (rawJson != null) MigrateLegacySettings(rawJson, dto);
            return dto;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsStorage] 归一化失败，返回默认: {ex.Message}");
            return CreateDefault();
        }
    }

    /// <summary>
    /// 从原始 JSON 检测旧版单选字段（pasteSuffix + pasteSuffixIsPostfix），
    /// 若存在且内容非空，则迁移到新的前后缀独立模型。
    /// </summary>
    private static void MigrateLegacySettings(string json, SettingsDto dto)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("pasteSuffixIsPostfix", out var posElement) ||
                !root.TryGetProperty("pasteSuffix", out var suffixElement))
            {
                return;
            }
            string legacySuffix = suffixElement.GetString() ?? string.Empty;
            if (string.IsNullOrEmpty(legacySuffix)) return;
            bool isPostfix = posElement.GetBoolean();
            if (isPostfix)
            {
                dto.PasteSuffix = legacySuffix;
                dto.IsPasteSuffixEnabled = true;
            }
            else
            {
                dto.PastePrefix = legacySuffix;
                dto.IsPastePrefixEnabled = true;
            }
        }
        catch
        {
            // 迁移失败时保持已反序列化的新字段值，不阻断正常使用
        }
    }

    /// <summary>原子写入设置。返回是否成功（失败时调用方不应推进「已写盘」标记）。</summary>
    public static bool Save(SettingsDto settings)
        => JsonFileStore.Save(FilePath, settings, JsonOptions);

    /// <summary>增量更新设置：读取现有配置 → 仅修改指定字段 → 原子写回。返回是否写盘成功。</summary>
    public static bool Update(Action<SettingsDto> mutate)
    {
        var settings = Load();
        mutate(settings);
        return Save(settings);
    }

    /// <summary>持久化数据传输对象。</summary>
    public sealed class SettingsDto
    {
        public bool HotkeyEnabled { get; set; } = true;
        public uint Modifiers { get; set; } = (uint)HotkeyModifierKeys.Alt;
        public int Key { get; set; } = 0x5A;
        /// <summary>片段速取热键（默认 Alt+S）：呼出速取窗，搜索后 Enter 原样粘贴常用片段。</summary>
        public bool SnippetHotkeyEnabled { get; set; } = true;
        public uint SnippetModifiers { get; set; } = (uint)HotkeyModifierKeys.Alt;
        public int SnippetKey { get; set; } = 0x53; // VK_S
        /// <summary>粘贴前缀内容（空字符串=无前缀）。默认无前缀。</summary>
        public string PastePrefix { get; set; } = string.Empty;
        /// <summary>粘贴后缀内容（空字符串=无后缀）。默认无后缀。</summary>
        public string PasteSuffix { get; set; } = string.Empty;
        /// <summary>是否启用粘贴前缀。</summary>
        public bool IsPastePrefixEnabled { get; set; }
        /// <summary>是否启用粘贴后缀。</summary>
        public bool IsPasteSuffixEnabled { get; set; }
        /// <summary>前缀序号起始值（默认 1）。</summary>
        public int PrefixSequenceStart { get; set; } = 1;
        /// <summary>前缀序号当前值（每次粘贴后递增，持久化防重启丢失）。</summary>
        public int PrefixSequenceCurrent { get; set; } = 1;
        /// <summary>是否启用前缀序号自增。</summary>
        public bool IsPrefixSequenceEnabled { get; set; }
        /// <summary>序号格式。</summary>
        public PrefixSequenceFormat PrefixSequenceFormat { get; set; } = PrefixSequenceFormat.Plain;
        /// <summary>序号与前缀内容的位置关系。</summary>
        public PrefixSequencePosition PrefixSequencePosition { get; set; } = PrefixSequencePosition.AfterPrefix;
        /// <summary>普通队列容量上限（默认 30，允许范围 5–200）。</summary>
        public int MaxQueueItems { get; set; } = AppState.DefaultMaxQueueItems;
        /// <summary>
        /// 是否过滤程序注入的复制键（默认开启）。
        /// 关闭后，划词助手（豆包 / 夸克 / 千问等）借剪贴板取选中文本造成的内容会重新进入队列。
        /// 远程桌面（RDP / TeamViewer）的输入本身被系统标记为注入，那类环境可关闭此项。
        /// </summary>
        public bool IgnoreInjectedCopy { get; set; } = true;
        /// <summary>界面主题（默认暗色）。</summary>
        public AppTheme Theme { get; set; } = AppTheme.Dark;
        /// <summary>窗口左边界（null=使用默认位置）。</summary>
        public double? WindowLeft { get; set; }
        /// <summary>窗口上边界（null=使用默认位置）。</summary>
        public double? WindowTop { get; set; }
        /// <summary>窗口宽度（null=使用默认宽度）。</summary>
        public double? WindowWidth { get; set; }
        /// <summary>窗口高度（null=使用默认高度）。</summary>
        public double? WindowHeight { get; set; }
        /// <summary>片段速取窗左边界（null=跟随鼠标光标弹出）。</summary>
        public double? SnippetPaletteLeft { get; set; }
        /// <summary>片段速取窗上边界（null=跟随鼠标光标弹出）。</summary>
        public double? SnippetPaletteTop { get; set; }
        /// <summary>窗口是否置顶（默认开启）。</summary>
        public bool IsTopmost { get; set; } = true;
        /// <summary>是否已看过首次使用引导。</summary>
        public bool HasSeenOnboarding { get; set; }
    }
}
