using System.Buffers;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MultiCopy.Models;

/// <summary>
/// 队列中的一项复制内容（抽象基类）。公共字段 Id / SourceApp / CreatedAt / Preview / IsPinned。
/// TextClipboardItem 承载文本，ImageClipboardItem 承载图片（后续 Phase 实现）。
/// IsPinned 可变（驱动 UI 图钉状态），其余创建后不变。
/// </summary>
public abstract partial class ClipboardItem : ObservableObject
{
    /// <summary>
    /// 唯一标识，用于 UI 跟踪、编码缓存键与**图片文件名的外键**（images\&lt;Id&gt;.png）。
    /// 必须跨会话稳定：若每次加载都重新生成，图片文件名会漂移，启动时的孤儿清理
    /// 会把上次会话写下的 PNG 全部当孤儿删除（进程被强杀即永久丢图）。
    /// 因此持久化层通过 <see cref="RestoreId"/> 还原，而不是依赖初始化器。
    /// </summary>
    public string Id { get; private set; } = Guid.NewGuid().ToString("N");

    /// <summary>还原持久化的 Id（仅持久化层在反序列化时调用；非法或空值保持新生成的 Id）。</summary>
    internal void RestoreId(string? id)
    {
        if (IdGuard.IsSafe(id)) Id = id!;
    }

    /// <summary>来源应用窗口标题（复制/截图时抓取）。</summary>
    public string SourceApp { get; }

    /// <summary>入队时间。</summary>
    public DateTime CreatedAt { get; }

    /// <summary>
    /// 是否置顶。全局置顶项（在 PinnedItems 中）与组内置顶项（留在原分组、排在组首）都为 true；
    /// 置顶分组里的项靠分组自身的 IsPinned 表达整组置顶，这个字段保持 false。
    /// </summary>
    [ObservableProperty]
    private bool _isPinned;

    /// <summary>列表显示的全局序号（1 基，0=不显示）。由 ViewModel 按展示顺序统一分配。</summary>
    [ObservableProperty]
    private int _displayIndex;

    /// <summary>多选批量移动模式的勾选状态（纯内存 UI 状态，不持久化；退出多选或移动完成后清空）。</summary>
    [ObservableProperty]
    private bool _isCheckedForBatch;

    /// <summary>相对复制时间（空串 / 3 分钟前 / 昨天），由 ViewModel 定时刷新；刚复制时为空串不显示。</summary>
    [ObservableProperty]
    private string _relativeTime = string.Empty;

    /// <summary>单行预览。子类在构造函数体中赋值。</summary>
    public string Preview { get; protected set; } = string.Empty;

    protected ClipboardItem(string sourceApp, DateTime? createdAt)
    {
        SourceApp = sourceApp ?? string.Empty;
        CreatedAt = createdAt ?? DateTime.Now;
    }
}

/// <summary>
/// 文本剪贴板项。Text 可经编辑改变（统一走 <see cref="ClipboardQueue.EditText"/>，
/// 它会触发 Changed 以刷新界面并落盘）；变化时刷新 Preview / IsLink 并递增 <see cref="EditVersion"/>。
/// </summary>
public sealed partial class TextClipboardItem : ClipboardItem
{
    /// <summary>完整文本内容。仅编辑时变化，变化时发出属性变更通知。</summary>
    [ObservableProperty]
    private string _text = string.Empty;

    /// <summary>
    /// 内容修订号：每次 Text 变化递增。App 的持久化指纹包含它——指纹只看 Text.Length 的话，
    /// 改一个字而长度不变（如改错别字）时，置顶 / 分组里的这次修改会因"指纹没变"而不落盘。
    /// </summary>
    public int EditVersion { get; private set; }

    /// <summary>是否为链接（单行无空白的 http/https 绝对 URI）。随 Text 重算，供列表行的链接着色用。</summary>
    public bool IsLink { get; private set; }

    private string? _normalizedForDedup;

    /// <summary>去重用的规范化文本（换行统一、去尾部空白）：惰性算一次并缓存，Text 变化时失效重算。</summary>
    internal string NormalizedTextForDedup => _normalizedForDedup ??= NormalizeForDedup(Text);

    public TextClipboardItem(string text, string sourceApp, DateTime? createdAt = null)
        : base(sourceApp, createdAt)
    {
        _text = text ?? string.Empty;
        RefreshDerived();
    }

    // ObservableProperty 生成的 Text setter 变化时：刷新派生字段并通知绑定
    partial void OnTextChanged(string value)
    {
        EditVersion++;
        RefreshDerived();
        // Preview 的 setter 在基类上是 protected，这里手动发通知让列表行跟着刷新
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(IsLink));
    }

    /// <summary>按当前 Text 重算单行预览与链接标记。</summary>
    private void RefreshDerived()
    {
        Preview = BuildPreview(Text);
        IsLink = ComputeIsLink(Text);
        _normalizedForDedup = null;
    }

    internal static string NormalizeForDedup(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();

    /// <summary>
    /// 链接判定：单行（无换行）、不含空白字符，且能解析为 http/https 绝对 URI。
    /// 仅接受显式协议前缀，避免把"file.txt"这类普通词误判为链接。
    /// </summary>
    private static bool ComputeIsLink(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Contains('\r') || text.Contains('\n') || text.IndexOfAny([' ', '\t']) >= 0) return false;
        if (!text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        return Uri.TryCreate(text, UriKind.Absolute, out _);
    }

    private const int PreviewMaxLength = 80;

    private static string BuildPreview(string text)
    {
        // 与旧实现等价：把 \r \n \t 视为空格，整串 Trim() 后再取前 80 字。
        // Replace(char,char) 不改变长度，因此只需在首尾找非空白边界并在栈上截取至多 80 字，
        // 不必为 10 万字的多行文本分配三份全文大字符串再丢弃。
        int len = text.Length;
        int start = 0;
        while (start < len && char.IsWhiteSpace(text[start])) start++;
        if (start == len) return "(空)";

        int end = len;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        int trimmedLength = end - start;
        int count = Math.Min(trimmedLength, PreviewMaxLength);

        Span<char> buffer = stackalloc char[PreviewMaxLength];
        for (int i = 0; i < count; i++)
        {
            char c = text[start + i];
            buffer[i] = c is '\r' or '\n' or '\t' ? ' ' : c;
        }
        string head = new(buffer[..count]);
        return trimmedLength <= PreviewMaxLength ? head : head + "…";
    }
}

/// <summary>
/// 图片剪贴板项。承载截图/复制的图片数据。
/// Image 为深拷贝并 Freeze 的 BitmapSource（跨线程安全）。
/// Thumbnail 为 96×96 缩略图（惰性生成并 Freeze，供 UI 绑定，禁止实时解码）。
/// ImageHash 为像素哈希，用于去重和持久化指纹（惰性计算）。
///
/// 为什么惰性：哈希要对全图做 Bgra32 转换 + SHA256（1080p 约 20ms、4096² 约 150ms），
/// 缩略图要整图重采样。两者在构造时急切算，会让「从磁盘加载置顶/分组图片」在 UI 线程上
/// 逐张付费——20 张 1080p 置顶图就是约 1 秒的启动卡顿，而加载路径根本不需要它们。
/// 真正需要哈希的只有两处：采集去重、图片成为队首时的编码缓存键，这两处都会按需触发。
///
/// 线程：所有成员仅在 UI 线程访问（与 ClipboardQueue / 键盘钩子回调同线程），惰性初始化无需加锁。
/// </summary>
public sealed partial class ImageClipboardItem : ClipboardItem
{
    /// <summary>原始图片（已 Freeze，跨线程安全）。</summary>
    public BitmapSource Image { get; }

    /// <summary>96×96 缩略图（已 Freeze，供 UI 绑定）。首次访问时生成。</summary>
    public BitmapSource Thumbnail => _thumbnail ??= BuildThumbnail(Image);

    /// <summary>图片宽度（像素）。</summary>
    public int Width { get; }

    /// <summary>图片高度（像素）。</summary>
    public int Height { get; }

    /// <summary>位图占用的像素字节数（宽 × 高 × 每像素字节）。图片内存预算按它统计。</summary>
    public long PixelBytes => (long)Width * Height * ((Image.Format.BitsPerPixel + 7) / 8);

    /// <summary>像素哈希，用于去重和编码缓存键。首次访问时计算。</summary>
    public string ImageHash => _imageHash ??= ComputeHash(Image);

    /// <summary>
    /// 已算出的哈希（未计算时为空串，**不触发计算**）。
    /// 持久化写盘与变更指纹用它：这些路径不该为了填一个字段或比对一次指纹去算全图 SHA256。
    /// </summary>
    internal string ComputedHashOrEmpty => _imageHash ?? string.Empty;

    private BitmapSource? _thumbnail;
    private string? _imageHash;

    public ImageClipboardItem(BitmapSource image, string sourceApp, DateTime? createdAt = null)
        : base(sourceApp, createdAt)
    {
        Image = FreezeCopy(image);
        Width = Image.PixelWidth;
        Height = Image.PixelHeight;
        Preview = $"截图 {Width}x{Height}";
    }

    /// <summary>深拷贝 BitmapSource 并 Freeze（跨线程安全）。</summary>
    private static BitmapSource FreezeCopy(BitmapSource source)
    {
        if (source.IsFrozen) return source;
        var copy = new WriteableBitmap(source);
        copy.Freeze();
        return copy;
    }

    /// <summary>生成 96×96 缩略图（保持宽高比，居中裁剪后缩放）。</summary>
    private static BitmapSource BuildThumbnail(BitmapSource image)
    {
        const int thumbSize = 96;
        int srcW = image.PixelWidth;
        int srcH = image.PixelHeight;

        // 居中正方形裁剪
        int cropSize = Math.Min(srcW, srcH);
        int cropX = (srcW - cropSize) / 2;
        int cropY = (srcH - cropSize) / 2;

        var cropped = new CroppedBitmap(image, new Int32Rect(cropX, cropY, cropSize, cropSize));
        var scaled = new TransformedBitmap(cropped,
            new ScaleTransform((double)thumbSize / cropSize, (double)thumbSize / cropSize));
        var writable = new WriteableBitmap(scaled);
        writable.Freeze();
        return writable;
    }

    /// <summary>计算像素哈希（SHA256 over pixel bytes，与逐字节全图哈希结果完全一致）。</summary>
    private static string ComputeHash(BitmapSource image)
    {
        // 分块（每块 32 行）+ ArrayPool 复用缓冲：4K 图不再每次分配 32~64MB 的 LOH 像素数组，
        // 哈希输入仍是逐行 Bgra32 字节流，结果与一次性 ComputeHash(全图像素) 完全相同。
        BitmapSource converted = image.Format == PixelFormats.Bgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        converted.Freeze();

        int width = converted.PixelWidth;
        int height = converted.PixelHeight;
        int stride = checked(width * 4);
        int rowsPerBand = Math.Max(1, Math.Min(32, 1_048_576 / Math.Max(1, stride)));
        int bandStride = stride * rowsPerBand;
        byte[] band = ArrayPool<byte>.Shared.Rent(bandStride);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int y = 0; y < height; y += rowsPerBand)
            {
                int rows = Math.Min(rowsPerBand, height - y);
                converted.CopyPixels(new Int32Rect(0, y, width, rows), band, stride, 0);
                hash.AppendData(band, 0, stride * rows);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            // 清零归还：截图像素可能含敏感内容，避免留在共享池中供后续租用者未写满区域读到
            ArrayPool<byte>.Shared.Return(band, clearArray: true);
        }
    }
}
