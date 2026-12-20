using System.IO;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.State;
using MultiCopy.ViewModels;

namespace MultiCopy.Tests;

/// <summary>
/// 测试辅助：构造条目、紧凑表示、构造 ViewModel、不变量校验。
/// 所有辅助都只操作内存，不碰剪贴板、不碰用户数据目录（需要落盘的用例用 <see cref="TempDataDir"/>）。
/// </summary>
internal static class TestSupport
{
    private static int _imgSeq;

    public static TextClipboardItem Text(string text) => new(text, "test");

    /// <summary>构造一张已 Freeze 的小图（默认 2×2 Bgra32，全透明）。</summary>
    public static ImageClipboardItem Image(int width = 2, int height = 2)
    {
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            new byte[width * height * 4], width * 4);
        bmp.Freeze();
        return new ImageClipboardItem(bmp, "img" + Interlocked.Increment(ref _imgSeq));
    }

    public static string NameOf(ClipboardItem item) => item switch
    {
        TextClipboardItem t => t.Text,
        ImageClipboardItem img => "IMG" + img.Id[..4],
        _ => "?"
    };

    /// <summary>内容互不相同的图片（像素用确定性伪随机填充，哈希必然不同，可绕开采集管线的去重）。</summary>
    public static BitmapSource NoisyBitmap(int width, int height, int seed)
    {
        var bytes = new byte[width * height * 4];
        new Random(seed).NextBytes(bytes);
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bytes, width * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>"B*,A" 这样的紧凑表示：* 表示已置顶。</summary>
    public static string Names(IEnumerable<ClipboardItem> items)
        => string.Join(",", items.Select(i => NameOf(i) + (i.IsPinned ? "*" : "")));

    /// <summary>"#置顶|U*|B*"：# 开头的是标题行。</summary>
    public static string RowNames(MainViewModel vm)
    {
        var parts = new List<string>();
        foreach (var row in vm.Rows)
        {
            if (row is ClipboardHeaderRow header)
            {
                parts.Add("#" + header.Title);
                continue;
            }
            var itemRow = (ClipboardItemRow)row;
            parts.Add(NameOf(itemRow.Item) + (itemRow.Item.IsPinned ? "*" : ""));
        }
        return string.Join("|", parts);
    }

    /// <summary>构造真实的 ViewModel（PasteExecutor 的构造是 internal，靠 InternalsVisibleTo 访问）。</summary>
    public static MainViewModel CreateViewModel(ClipboardQueue queue) =>
        new(queue,
            new PasteExecutor(new ClipboardService(), new ImageEncodeCache()),
            new SnippetLibrary(new List<Snippet>()));

    public static ClipboardTab TabOf(MainViewModel vm, ClipboardTabKind kind) =>
        vm.Tabs.First(t => t.Kind == kind);

    public static ClipboardItemRow RowOf(MainViewModel vm, ClipboardItem item) =>
        vm.Rows.OfType<ClipboardItemRow>().Single(r => ReferenceEquals(r.Item, item));

    public static List<ClipboardItem> AllItems(ClipboardQueue queue)
    {
        var all = new List<ClipboardItem>();
        all.AddRange(queue.PinnedItems);
        all.AddRange(queue.UngroupedItems);
        foreach (var g in queue.Groups) all.AddRange(g.Items);
        return all;
    }

    /// <summary>
    /// 队列不变量；全部成立返回空串，否则返回第一条被破坏的说明。
    /// 置顶有两种落点（全局 / 组内）之后，集合间的关系变复杂了，这些不变量就是"状态没坏"的定义。
    /// </summary>
    public static string FindBrokenInvariant(ClipboardQueue q)
    {
        var all = AllItems(q);
        if (all.Distinct().Count() != all.Count) return "条目出现在多个集合";
        if (q.UngroupedItems.Any(i => i.IsPinned)) return "未分组区出现置顶项";
        if (q.PinnedItems.Any(i => !i.IsPinned)) return "全局置顶集合里出现未置顶项";
        foreach (var g in q.Groups)
        {
            if (g.IsPinned) continue;
            bool seenNormal = false;
            foreach (var it in g.Items)
            {
                if (!it.IsPinned) { seenNormal = true; continue; }
                if (seenNormal) return "置顶项不在组首";
            }
        }

        var pinned = q.EnumeratePinnedItems().ToList();
        if (pinned.Distinct().Count() != pinned.Count) return "置顶枚举出现重复";
        int expectedNormal = q.UngroupedItems.Count
                             + q.Groups.Where(g => !g.IsPinned).Sum(g => g.Items.Count(i => !i.IsPinned));
        if (q.NormalCount != expectedNormal) return "NormalCount 不符";

        // 展示顺序 = 全部置顶 → 未分组 → 各分组里尚未出现的项（即未置顶项）
        var expectedOrder = pinned
            .Concat(q.UngroupedItems)
            .Concat(q.Groups.SelectMany(g => g.Items.Where(i => !i.IsPinned)))
            .ToList();
        var indexed = q.EnumerateIndexedItems().ToList();
        if (indexed.Count != all.Count || indexed.Distinct().Count() != all.Count) return "编号枚举不重不漏被破坏";
        if (!indexed.SequenceEqual(expectedOrder)) return "编号顺序 ≠ 展示顺序";

        var consumable = q.UngroupedItems
            .Concat(q.Groups.Where(g => !g.IsPinned).SelectMany(g => g.Items).Where(i => !i.IsPinned)).ToList();
        if (!ReferenceEquals(q.Peek(), consumable.FirstOrDefault())) return "全局 Peek ≠ 可出队首项";
        foreach (var g in q.Groups)
        {
            var head = q.Peek(g.Id);
            if (g.IsPinned)
            {
                if (head != null) return "置顶分组 Peek 非 null";
            }
            else if (!ReferenceEquals(head, g.Items.FirstOrDefault(i => !i.IsPinned)))
            {
                return "组内 Peek ≠ 组内首个未置顶项";
            }
        }
        return "";
    }

    private static bool Matches(ClipboardTabKind kind, ClipboardItem item) => kind switch
    {
        ClipboardTabKind.TypeText => item is TextClipboardItem { IsLink: false },
        ClipboardTabKind.TypeImage => item is ImageClipboardItem,
        ClipboardTabKind.TypeLink => item is TextClipboardItem { IsLink: true },
        _ => true
    };

    /// <summary>各标签的行构建必须与队列状态一致；全部成立返回空串。</summary>
    public static string FindBrokenRows(ClipboardQueue q, MainViewModel vm)
    {
        var pinned = q.EnumeratePinnedItems().ToList();

        vm.SelectTabCommand.Execute(TabOf(vm, ClipboardTabKind.All));
        var rowsAll = vm.Rows.ToList();
        var itemRows = rowsAll.OfType<ClipboardItemRow>().Select(r => r.Item).ToList();
        int headers = rowsAll.OfType<ClipboardHeaderRow>().Count();
        if (headers != (pinned.Count > 0 ? 1 : 0)) return "全部：置顶标题行数量不对";
        if (!itemRows.SequenceEqual(q.EnumerateIndexedItems())) return "全部：行顺序 ≠ 编号顺序";
        if (!itemRows.Select(i => i.DisplayIndex).SequenceEqual(Enumerable.Range(1, itemRows.Count)))
            return "全部：DisplayIndex 不是 1..N";

        vm.SelectTabCommand.Execute(TabOf(vm, ClipboardTabKind.Pinned));
        if (!vm.Rows.OfType<ClipboardItemRow>().Select(r => r.Item).SequenceEqual(pinned))
            return "置顶标签：行 ≠ EnumeratePinnedItems";
        if (vm.Rows.OfType<ClipboardItemRow>().Any(r => !r.IsPinnedContext || !r.CanUnpin || r.CanPin))
            return "置顶标签：行标志不对";

        foreach (var g in q.Groups)
        {
            var tab = vm.Tabs.FirstOrDefault(t => t.Kind == ClipboardTabKind.Group && t.Group == g);
            if (tab == null) return "分组标签缺失";
            vm.SelectTabCommand.Execute(tab);
            var gRows = vm.Rows.OfType<ClipboardItemRow>().ToList();
            if (!gRows.Select(r => r.Item).SequenceEqual(g.Items)) return "分组标签：行 ≠ 组内顺序";
            foreach (var r in gRows)
            {
                bool pinnedHere = r.Item.IsPinned || g.IsPinned;
                if (r.IsPinnedContext != pinnedHere || r.CanPin == pinnedHere || r.CanUnpin != r.Item.IsPinned)
                    return "分组标签：行标志不对";
            }
        }

        foreach (var kind in new[] { ClipboardTabKind.TypeText, ClipboardTabKind.TypeLink, ClipboardTabKind.TypeImage })
        {
            vm.SelectTabCommand.Execute(TabOf(vm, kind));
            var filtered = vm.Rows.OfType<ClipboardItemRow>().Select(r => r.Item).ToList();
            var expected = q.EnumerateIndexedItems().Where(i => Matches(kind, i)).ToList();
            if (!filtered.SequenceEqual(expected)) return $"类型筛选 {kind}：行不符";
        }

        // 点回「全部」：顺带把活动分组复位为 null
        vm.SelectTabCommand.Execute(TabOf(vm, ClipboardTabKind.All));
        return "";
    }
}

/// <summary>
/// 在给定的运行参数下执行用例，Dispose 时还原 AppState 单例上的全部全局状态
/// （容量、图片内存预算、活动分组、注入式复制窗口）。采集管线的用例都应包在这个作用域里。
/// </summary>
internal sealed class AppStateScope : IDisposable
{
    private readonly int _capacity = AppState.Instance.MaxQueueItems;
    private readonly long _budget = AppState.Instance.MaxImageMemoryBytes;
    private readonly string? _group = AppState.Instance.ActiveGroupId;
    private readonly long _injected = AppState.Instance.LastInjectedCopyKeyTicks;

    public AppStateScope(int? capacity = null, long? imageMemoryBudget = null)
    {
        var state = AppState.Instance;
        if (capacity is int c) state.MaxQueueItems = c;
        if (imageMemoryBudget is long b) state.MaxImageMemoryBytes = b;
        state.ActiveGroupId = null;
        state.LastInjectedCopyKeyTicks = 0;
    }

    public void Dispose()
    {
        var state = AppState.Instance;
        state.MaxQueueItems = _capacity;
        state.MaxImageMemoryBytes = _budget;
        state.ActiveGroupId = _group;
        state.LastInjectedCopyKeyTicks = _injected;
    }
}

/// <summary>把 AppPaths 的数据目录指到一个一次性临时目录，Dispose 时删除并还原。绝不触碰 %APPDATA% 里的真实数据。</summary>
internal sealed class TempDataDir : IDisposable
{
    private readonly string _previous = AppPaths.DataDir;

    public string Dir { get; }

    public TempDataDir()
    {
        Dir = Path.Combine(Path.GetTempPath(), "MultiCopyTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        AppPaths.OverrideDataDir(Dir);
    }

    public string File(string name) => Path.Combine(Dir, name);

    public void Dispose()
    {
        AppPaths.OverrideDataDir(_previous);
        try { Directory.Delete(Dir, recursive: true); } catch { /* 临时目录删不掉不影响结果 */ }
    }
}
