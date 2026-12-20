using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using MultiCopy.Models;

namespace MultiCopy.Services;

/// <summary>
/// 置顶项与分组列表的持久化服务（两者共享同一套条目 DTO 与同一个 images 目录）。
///
/// 此前 PinnedStorageService 与 GroupStorageService 是两份约 90% 相同的实现
/// （Load/Save/图片读写/DTO/JsonOptions/images 目录各写一遍），这里合并为一份：
/// 条目级逻辑（文本/图片 DTO 互转、PNG 原子写、Id 还原）只有一处，根节点不同而已
/// （置顶是 <c>List&lt;ItemDto&gt;</c>，分组是 <c>List&lt;GroupDto&gt;</c>）。
///
/// 磁盘格式与合并前完全一致，<c>type</c> 判别符仍是 <c>text</c> / <c>image</c>，无需迁移。
/// 唯一差异：图片项的 <c>hash</c> 字段现在可能是空串——哈希改为惰性计算后，
/// 保存索引时用非强制访问器取值以避免为填一个字段去算全图 SHA256。该字段本项目从不读取。
///
/// 组内置顶（条目留在原分组、排在组首）的状态随分组条目落盘：条目的 <c>isPinned</c> 为 true 时写出，
/// 为 false 时不写出（没有组内置顶的 groups.json 与旧版格式完全一致）；旧版文件没有该字段，按未置顶加载。
/// <c>pinned.json</c> 里的条目按定义全部置顶，不写这个字段。
///
/// 设计原理：
/// - 置顶项与分组是"用户偏好数据"（高频复用内容），应跨会话存活；普通队列项是临时数据，不持久化。
/// - 多态 ItemDto：文本项存 Text，图片项存 ImageFile/Width/Height/Hash。
/// - **Id 必须落盘并在加载时还原**：它是 PNG 文件名的外键，每次会话重新生成会让文件名漂移，
///   启动时的孤儿清理就会把上次会话的图片全部删除（进程被强杀即永久丢图）。
/// - Load 时图片文件缺失则跳过该项（索引在下次 Save 时被自然清理）。
/// - 不在 Save 内清理孤儿图片：images 目录被置顶与分组共享，
///   只能由 App.CleanupOrphanImagesUnified 统一清理，否则会误删对方引用的图片。
/// - 读取容错（损坏隔离、原子写、中断残留恢复）统一交给 <see cref="JsonFileStore"/>。
/// </summary>
public static class ClipboardStorageService
{
    // 路径统一来自 AppPaths（测试可把数据目录指到临时目录，不碰用户真实数据）
    private static string PinnedFilePath => AppPaths.PinnedFile;

    private static string GroupsFilePath => AppPaths.GroupsFile;

    /// <summary>图片文件目录：%APPDATA%\MultiCopy\images\（置顶与分组共享）。</summary>
    private static string ImagesDir => AppPaths.ImagesDir;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // ---------- 置顶项 ----------

    /// <summary>加载持久化的置顶项。文件不存在或损坏返回空列表（损坏文件被隔离保留，不删除）。</summary>
    public static List<ClipboardItem> LoadPinned()
    {
        if (!JsonFileStore.TryLoad(PinnedFilePath, JsonOptions, out List<ItemDto>? dtos, out _) || dtos == null)
            return new List<ClipboardItem>();

        var items = new List<ClipboardItem>(dtos.Count);
        try
        {
            foreach (var dto in dtos)
            {
                var item = ReadItem(dto);
                if (item == null) continue;
                item.IsPinned = true;
                items.Add(item);
            }
            return items;
        }
        catch (Exception ex)
        {
            // 条目映射中途失败：保留已成功解析的部分，绝不因个别坏数据丢弃整份索引
            AppLog.Warn("置顶条目解析中断，已返回解析成功的部分: " + ex.Message);
            return items;
        }
    }

    /// <summary>保存置顶项到磁盘。原子写入索引 + 同步管理图片文件（不清理孤儿，由 App 统一处理）。</summary>
    public static void SavePinned(IEnumerable<ClipboardItem> pinnedItems)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            Directory.CreateDirectory(ImagesDir);

            var dtos = new List<ItemDto>();
            foreach (var item in pinnedItems)
            {
                var dto = ToDto(item);
                if (dto != null) dtos.Add(dto);
            }

            JsonFileStore.Save(PinnedFilePath, dtos, JsonOptions);
        }
        catch (Exception ex)
        {
            // 保存失败不阻塞主流程（置顶操作仍生效，只是本次没持久化）
            AppLog.Error("置顶保存失败（本次改动未落盘）", ex);
        }
    }

    // ---------- 分组列表 ----------

    /// <summary>加载持久化的分组列表。文件不存在或损坏返回空列表（损坏文件被隔离保留，不删除）。</summary>
    public static List<ClipboardGroup> LoadGroups()
    {
        if (!JsonFileStore.TryLoad(GroupsFilePath, JsonOptions, out List<GroupDto>? dtos, out _) || dtos == null)
            return new List<ClipboardGroup>();

        var groups = new List<ClipboardGroup>(dtos.Count);
        try
        {
            foreach (var gDto in dtos)
            {
                if (string.IsNullOrEmpty(gDto.Name)) continue;

                // 用 DTO 的 Id / CreatedAt 恢复分组身份（保持 Id 跨会话稳定，便于活动分组引用）
                var g = new ClipboardGroup(gDto.Name);
                g.RestoreIdentity(gDto.Id, gDto.CreatedAt);
                g.IsExpanded = gDto.IsExpanded;
                g.IsPinned = gDto.IsPinned;
                g.PinnedAt = gDto.PinnedAt;

                foreach (var itemDto in gDto.Items)
                {
                    var item = ReadItem(itemDto);
                    if (item == null) continue;
                    // 组内置顶是"原地置顶"：条目留在分组里，置顶状态必须随条目一起还原
                    item.IsPinned = itemDto.IsPinned;
                    g.Items.Add(item);
                }

                groups.Add(g);
            }
            return groups;
        }
        catch (Exception ex)
        {
            AppLog.Warn("分组条目解析中断，已返回解析成功的部分: " + ex.Message);
            return groups;
        }
    }

    /// <summary>保存分组列表到磁盘。原子写入索引 + 同步管理图片文件（不清理孤儿）。</summary>
    public static void SaveGroups(IEnumerable<ClipboardGroup> groups)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            Directory.CreateDirectory(ImagesDir);

            var dtos = new List<GroupDto>();
            foreach (var g in groups)
            {
                var gDto = new GroupDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    IsPinned = g.IsPinned,
                    IsExpanded = g.IsExpanded,
                    CreatedAt = g.CreatedAt,
                    PinnedAt = g.PinnedAt,
                    Items = new List<ItemDto>(),
                };

                foreach (var item in g.Items)
                {
                    var dto = ToDto(item);
                    if (dto == null) continue;
                    // 组内置顶状态随条目落盘。ToDto 不带这个字段：pinned.json 里的条目按定义全部置顶，
                    // 它只对分组条目有意义。false 不写出，没有组内置顶的 groups.json 格式保持不变。
                    dto.IsPinned = item.IsPinned;
                    gDto.Items.Add(dto);
                }

                dtos.Add(gDto);
            }

            JsonFileStore.Save(GroupsFilePath, dtos, JsonOptions);
        }
        catch (Exception ex)
        {
            AppLog.Error("分组保存失败（本次改动未落盘）", ex);
        }
    }

    // ---------- 条目级共享逻辑（置顶与分组唯一的一份实现） ----------

    /// <summary>DTO → 条目。图片文件缺失/文件名非法/解码失败均返回 null（跳过该项）。</summary>
    private static ClipboardItem? ReadItem(ItemDto dto)
    {
        switch (dto)
        {
            case TextItemDto textDto:
                if (string.IsNullOrEmpty(textDto.Text)) return null; // 跳过空文本项
                var textItem = new TextClipboardItem(textDto.Text, textDto.SourceApp ?? string.Empty, textDto.CreatedAt);
                textItem.RestoreId(textDto.Id);
                return textItem;

            case ImageItemDto imgDto:
                // 文件名来自不可信 json：必须是 images 目录内的纯文件名，否则跳过
                if (!IdGuard.IsSafeFileName(imgDto.ImageFile)) return null;
                string imgPath = Path.Combine(ImagesDir, imgDto.ImageFile);
                if (!File.Exists(imgPath)) return null; // 文件缺失：下次 Save 时索引被自然清理
                try
                {
                    var bitmap = LoadImageFromFile(imgPath);
                    if (bitmap == null) return null;
                    var imgItem = new ImageClipboardItem(bitmap, imgDto.SourceApp ?? string.Empty, imgDto.CreatedAt);
                    // Id 必须还原：它是 PNG 文件名的外键。旧版 DTO 没有 id 字段，
                    // 此时从文件名反推（文件名本就是上次保存时的 Id），实现无损迁移；
                    // id 非法（被手工改坏）时同样退回文件名，避免与磁盘文件对不上。
                    imgItem.RestoreId(IdGuard.IsSafe(imgDto.Id)
                        ? imgDto.Id!
                        : Path.GetFileNameWithoutExtension(imgDto.ImageFile));
                    return imgItem;
                }
                catch
                {
                    return null;
                }

            default:
                return null;
        }
    }

    /// <summary>条目 → DTO。图片项按需把 PNG 落盘（文件已存在则跳过重复编码）。</summary>
    private static ItemDto? ToDto(ClipboardItem item)
    {
        switch (item)
        {
            case TextClipboardItem textItem:
                return new TextItemDto
                {
                    Id = textItem.Id,
                    Text = textItem.Text,
                    SourceApp = textItem.SourceApp,
                    CreatedAt = textItem.CreatedAt,
                };

            case ImageClipboardItem imgItem:
                string imgFileName = $"{imgItem.Id}.png";
                string imgPath = Path.Combine(ImagesDir, imgFileName);
                // 文件不存在就排队到后台写；索引引用的文件名是确定的，不必等文件写完（见 EnqueueImageWrite）
                if (!File.Exists(imgPath)) EnqueueImageWrite(imgItem, imgPath);
                return new ImageItemDto
                {
                    Id = imgItem.Id,
                    ImageFile = imgFileName,
                    Width = imgItem.Width,
                    Height = imgItem.Height,
                    // 用非强制访问器：哈希是惰性计算的，保存索引时不该为了填一个字段去算全图 SHA256
                    Hash = imgItem.ComputedHashOrEmpty,
                    SourceApp = imgItem.SourceApp,
                    CreatedAt = imgItem.CreatedAt,
                };

            default:
                return null;
        }
    }

    /// <summary>从文件加载图片为已 Freeze 的 BitmapSource（跨线程安全）。失败返回 null。</summary>
    private static BitmapSource? LoadImageFromFile(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // ---------- 图片文件：后台写入 ----------
    //
    // PNG 编码是 O(W×H) 的重活（4096² 约 160ms），而保存索引发生在界面线程上（写盘虽然被延迟到
    // 钩子返回之后，但仍在界面线程）。以前这里是同步编码：往分组里复制 / 置顶一张大图，界面会跟着卡一下。
    // 现在索引照常立刻写（只是文本），图片文件交给线程池写。
    // 代价是"索引已写、文件未落盘"之间多了一个很短的窗口：进程在这个窗口里被强杀，下次启动会因
    // 文件缺失而跳过这一条（见 ReadItem）。正常退出会先等写完（见 FlushPendingImages）。

    private static readonly object ImageWriteGate = new();
    private static readonly HashSet<string> PendingImageWrites = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>排队在后台写图片文件；同一路径已有写入在排队 / 进行中时不重复排队。</summary>
    private static void EnqueueImageWrite(ImageClipboardItem item, string path)
    {
        lock (ImageWriteGate)
        {
            if (!PendingImageWrites.Add(path)) return;
        }

        var image = item.Image; // 已 Freeze，可跨线程使用
        Task.Run(() =>
        {
            try
            {
                SaveImageToFile(image, path);
            }
            catch (Exception ex)
            {
                // 写失败的后果：索引已引用该文件，下次启动这一条会被跳过。必须留痕
                AppLog.Error($"图片文件写入失败 {Path.GetFileName(path)}", ex);
            }
            finally
            {
                lock (ImageWriteGate)
                {
                    PendingImageWrites.Remove(path);
                    Monitor.PulseAll(ImageWriteGate);
                }
            }
        });
    }

    /// <summary>
    /// 等所有排队中的图片文件写完（正常退出时调用），带上限以免卡住退出流程。返回是否全部写完。
    /// </summary>
    internal static bool FlushPendingImages(int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        lock (ImageWriteGate)
        {
            while (PendingImageWrites.Count > 0)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0 || !Monitor.Wait(ImageWriteGate, remaining)) break;
            }
            return PendingImageWrites.Count == 0;
        }
    }

    /// <summary>把图片编码为 PNG 并原子写入文件（.tmp + File.Replace / File.Move）。可在后台线程调用。</summary>
    private static void SaveImageToFile(BitmapSource image, string path)
    {
        byte[]? png = ImageEncoding.EncodePng(image);
        if (png == null) throw new InvalidOperationException("PNG 编码失败");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, png);
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }

    /// <summary>
    /// 数据目录里是否还留有被隔离的置顶 / 分组索引
    /// （<c>pinned.json*.corrupt-*</c>、<c>groups.json*.corrupt-*</c>，含它们被中断的保存副本）。
    ///
    /// 为什么不能只看 <see cref="JsonFileStore.AnyQuarantined"/>：那是进程内的状态，只覆盖「本次启动
    /// 刚隔离的」这一次。隔离本身是持久的（文件改名留在目录里），而下一次启动时内存里的置顶 / 分组
    /// 依然是空的，那一次的孤儿图片清理照样会删掉被隔离索引所引用的图片。
    /// 这里只认索引类文件：设置、片段库的隔离文件与图片无关，不该阻止清理。
    /// 目录读不了时按「有」处理——拿不准的时候宁可多留孤儿图片，也不能冒险删用户数据。
    /// </summary>
    internal static bool HasQuarantinedIndex()
    {
        try
        {
            if (!Directory.Exists(AppPaths.DataDir)) return false;
            return Directory.EnumerateFiles(AppPaths.DataDir, Path.GetFileName(PinnedFilePath) + "*.corrupt-*").Any()
                || Directory.EnumerateFiles(AppPaths.DataDir, Path.GetFileName(GroupsFilePath) + "*.corrupt-*").Any();
        }
        catch (Exception ex)
        {
            AppLog.Warn("检查隔离索引失败，按存在处理（本次启动不清理孤儿图片）: " + ex.Message);
            return true;
        }
    }

    /// <summary>
    /// 清理孤儿图片文件：删除 images 目录下不在 usedImageFiles 中的 *.png，
    /// 以及被中断的写入残留（*.png.tmp——永远不可能是完整内容）。
    /// 供 App.OnStartup 统一调用（联合置顶 + 分组的图片引用，避免互相误删）。
    /// </summary>
    internal static void CleanupOrphanImages(HashSet<string> usedImageFiles)
    {
        try
        {
            if (!Directory.Exists(ImagesDir)) return;
            foreach (var file in Directory.EnumerateFiles(ImagesDir, "*.png.tmp"))
            {
                try { File.Delete(file); } catch { /* 忽略单个文件删除失败 */ }
            }
            foreach (var file in Directory.EnumerateFiles(ImagesDir, "*.png"))
            {
                string name = Path.GetFileName(file);
                if (!usedImageFiles.Contains(name))
                {
                    try { File.Delete(file); } catch { /* 忽略单个文件删除失败 */ }
                }
            }
        }
        catch { /* 忽略目录遍历失败 */ }
    }

    // ---------- DTO ----------

    private sealed class GroupDto
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsPinned { get; set; }
        public bool IsExpanded { get; set; } = true;
        public DateTime CreatedAt { get; set; }
        public DateTime? PinnedAt { get; set; }
        public List<ItemDto> Items { get; set; } = new();
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(TextItemDto), "text")]
    [JsonDerivedType(typeof(ImageItemDto), "image")]
    private abstract class ItemDto
    {
        /// <summary>条目 Id（图片文件名的外键），必须落盘并在加载时还原。</summary>
        public string? Id { get; set; }
        public string? SourceApp { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>组内置顶标记（仅分组条目使用）。false 时不写出，保持旧版文件格式不变。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsPinned { get; set; }
    }

    private sealed class TextItemDto : ItemDto
    {
        public string Text { get; set; } = string.Empty;
    }

    private sealed class ImageItemDto : ItemDto
    {
        public string ImageFile { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public string Hash { get; set; } = string.Empty;
    }
}
