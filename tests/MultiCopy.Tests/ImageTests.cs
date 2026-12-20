using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.State;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

// =====================================================================
// 图片持久化
// =====================================================================

/// <summary>图片持久化：索引立刻写、PNG 文件在后台写、退出前等待写完。</summary>
public sealed class ImagePersistenceTests : IDisposable
{
    private readonly TempDataDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static (byte B, byte G, byte R, byte A) PixelAt(BitmapSource image, int x, int y)
    {
        var conv = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var buf = new byte[conv.PixelWidth * conv.PixelHeight * 4];
        conv.CopyPixels(buf, conv.PixelWidth * 4, 0);
        int i = (y * conv.PixelWidth + x) * 4;
        return (buf[i], buf[i + 1], buf[i + 2], buf[i + 3]);
    }

    [Fact]
    public void PinnedImage_IsWrittenAndReloaded_WithSamePixelsAndId()
    {
        var q = new ClipboardQueue();
        var img = new ImageClipboardItem(NoisyBitmap(8, 6, seed: 1), "src");
        q.Enqueue(img);
        q.Pin(img);

        ClipboardStorageService.SavePinned(q.PinnedItems);
        Assert.True(ClipboardStorageService.FlushPendingImages());
        Assert.True(File.Exists(Path.Combine(AppPaths.ImagesDir, img.Id + ".png")));

        var reloaded = new ClipboardQueue();
        reloaded.LoadPinned(ClipboardStorageService.LoadPinned());

        var loaded = Assert.IsType<ImageClipboardItem>(Assert.Single(reloaded.PinnedItems));
        Assert.Equal(img.Id, loaded.Id); // Id 是图片文件名的外键，必须跨会话稳定
        Assert.Equal(8, loaded.Width);
        Assert.Equal(6, loaded.Height);
        for (int y = 0; y < 6; y++)
            for (int x = 0; x < 8; x++)
                Assert.Equal(PixelAt(img.Image, x, y), PixelAt(loaded.Image, x, y));
    }

    [Fact]
    public void GroupImage_InGroupPinned_RoundTrips()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var img = new ImageClipboardItem(NoisyBitmap(5, 5, seed: 2), "src");
        q.Enqueue(a, g.Id);
        q.Enqueue(img, g.Id);
        q.Pin(img);

        ClipboardStorageService.SaveGroups(q.Groups);
        Assert.True(ClipboardStorageService.FlushPendingImages());

        var reloaded = new ClipboardQueue();
        reloaded.LoadGroups(ClipboardStorageService.LoadGroups());

        var g2 = Assert.Single(reloaded.Groups);
        Assert.Equal(2, g2.Items.Count);
        Assert.True(g2.Items[0].IsPinned);
        Assert.Equal(img.Id, g2.Items[0].Id);
        Assert.Equal("A", ((TextClipboardItem)g2.Items[1]).Text);
    }

    /// <summary>
    /// 保存索引不该等 PNG 编码：用一张编码很慢的噪点图验证 SavePinned 立刻返回。
    /// 实测（本机）3072² 噪点图的 PNG 编码约 1 秒；旧的同步实现会让界面线程卡住这么久。
    /// </summary>
    [Fact]
    public void SaveIndex_DoesNotWaitForPngEncoding()
    {
        var q = new ClipboardQueue();
        var img = new ImageClipboardItem(NoisyBitmap(3072, 3072, seed: 3), "src");
        q.Enqueue(img);
        q.Pin(img);

        var sw = Stopwatch.StartNew();
        ClipboardStorageService.SavePinned(q.PinnedItems);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 300, $"保存索引耗时 {sw.ElapsedMilliseconds}ms：不应等待 PNG 编码");
        Assert.True(ClipboardStorageService.FlushPendingImages(timeoutMs: 60_000)); // 后台写最终完成
        Assert.True(File.Exists(Path.Combine(AppPaths.ImagesDir, img.Id + ".png")));
    }

    [Fact]
    public void SavingAgainWhileWriteIsPending_DoesNotDuplicateTheFile()
    {
        var q = new ClipboardQueue();
        var img = new ImageClipboardItem(NoisyBitmap(64, 64, seed: 4), "src");
        q.Enqueue(img);
        q.Pin(img);

        ClipboardStorageService.SavePinned(q.PinnedItems);
        ClipboardStorageService.SavePinned(q.PinnedItems);
        Assert.True(ClipboardStorageService.FlushPendingImages());

        Assert.Equal(img.Id + ".png", Path.GetFileName(Assert.Single(Directory.GetFiles(AppPaths.ImagesDir))));
    }

    [Fact]
    public void FlushPendingImages_ReturnsTrueImmediately_WhenNothingIsPending()
    {
        Assert.True(ClipboardStorageService.FlushPendingImages(timeoutMs: 1));
    }

    [Fact]
    public void CleanupOrphanImages_RemovesInterruptedWriteLeftovers()
    {
        string images = Path.Combine(_temp.Dir, "images");
        Directory.CreateDirectory(images);
        File.WriteAllBytes(Path.Combine(images, "x.png.tmp"), new byte[] { 1 });

        ClipboardStorageService.CleanupOrphanImages(new HashSet<string>());

        Assert.Empty(Directory.GetFiles(images));
    }
}

// =====================================================================
// 图片内存预算
// =====================================================================

/// <summary>图片内存预算：按所有在内存中的图片的像素总量计；超出则停止采集并提示，不静默淘汰。</summary>
public sealed class ImageMemoryBudgetTests
{
    private const int SixteenBytes = 2 * 2 * 4; // 一张 2×2 Bgra32 的图

    private static CaptureOutcome Capture(ClipboardListenerService listener, int seed, bool adoption = false)
        => listener.CaptureImage(NoisyBitmap(2, 2, seed), 2, 2, "src", isAdoption: adoption);

    [Fact]
    public void DefaultBudget_Is512Megabytes()
    {
        Assert.Equal(512L * 1024 * 1024, AppState.DefaultImageMemoryBudgetBytes);
        Assert.Equal(AppState.DefaultImageMemoryBudgetBytes, AppState.Instance.MaxImageMemoryBytes);
    }

    [Fact]
    public void Queue_ImagePixelBytes_SumsImagesAcrossAllCollections()
    {
        var q = new ClipboardQueue();
        var u = new ImageClipboardItem(NoisyBitmap(2, 2, 1), "s");
        var g = q.AddGroup("G");
        var a = new ImageClipboardItem(NoisyBitmap(2, 2, 2), "s");
        var b = new ImageClipboardItem(NoisyBitmap(2, 2, 3), "s");
        var p = new ImageClipboardItem(NoisyBitmap(4, 4, 4), "s");
        q.Enqueue(u);
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Enqueue(p);
        q.Pin(p); // 全局置顶
        q.Pin(b); // 组内置顶

        Assert.Equal(16L * 3 + 64L, q.ImagePixelBytes()); // 置顶的也还在内存里
    }

    [Fact]
    public void Capture_StopsWhenBudgetExceeded_AndNotifies_WithoutDroppingExistingItems()
    {
        using var scope = new AppStateScope(imageMemoryBudget: 6L * SixteenBytes); // 放得下 6 张，第 7 张超预算
        var state = AppState.Instance;
        var q = new ClipboardQueue();
        var listener = new ClipboardListenerService(q, new ClipboardService());
        int notifications = 0;
        state.ImageMemoryFullNotification += Count;

        try
        {
            for (int i = 0; i < 6; i++)
                Assert.Equal(CaptureStatus.Captured, Capture(listener, seed: 10 + i).Status);
            Assert.Equal(6L * SixteenBytes, q.ImagePixelBytes());

            Assert.Equal(CaptureStatus.ImageMemoryFull, Capture(listener, seed: 99).Status);

            Assert.Equal(6, q.UngroupedItems.Count); // 已复制的内容一条没少
            Assert.Equal(1, notifications);
        }
        finally
        {
            state.ImageMemoryFullNotification -= Count;
        }

        void Count(object? sender, EventArgs e) => notifications++;
    }

    [Fact]
    public void Budget_CountsImagesInGroups_AndInGroupPinnedOnes()
    {
        using var scope = new AppStateScope(imageMemoryBudget: 3L * SixteenBytes);
        var q = new ClipboardQueue();
        var listener = new ClipboardListenerService(q, new ClipboardService());
        var g = q.AddGroup("G");

        Assert.Equal(CaptureStatus.Captured, Capture(listener, seed: 21).Status);
        AppState.Instance.ActiveGroupId = g.Id;
        Assert.Equal(CaptureStatus.Captured, Capture(listener, seed: 22).Status);
        var third = Capture(listener, seed: 23);
        Assert.Equal(CaptureStatus.Captured, third.Status);
        q.Pin(third.Item!); // 组内置顶：还在内存里

        Assert.Equal(CaptureStatus.ImageMemoryFull, Capture(listener, seed: 24).Status);
    }

    [Fact]
    public void FreeingMemory_ResumesCapture()
    {
        using var scope = new AppStateScope(imageMemoryBudget: 2L * SixteenBytes);
        var q = new ClipboardQueue();
        var listener = new ClipboardListenerService(q, new ClipboardService());

        var first = Capture(listener, seed: 31);
        var second = Capture(listener, seed: 32);
        Assert.Equal(CaptureStatus.ImageMemoryFull, Capture(listener, seed: 33).Status);

        q.RemoveNormal(second.Item!); // 粘贴出队 / 删除：内存释放

        Assert.Equal(CaptureStatus.Captured, first.Status);
        Assert.Equal(CaptureStatus.Captured, Capture(listener, seed: 34).Status);
    }

    [Fact]
    public void AdoptingAnImageAlreadyInQueue_IsNotBlockedByBudget()
    {
        using var scope = new AppStateScope(imageMemoryBudget: SixteenBytes);
        var q = new ClipboardQueue();
        var listener = new ClipboardListenerService(q, new ClipboardService());
        var bmp = NoisyBitmap(2, 2, 41);

        var first = listener.CaptureImage(bmp, 2, 2, "src", isAdoption: false);

        // 预算已满；收编的是队列里已有的同一张图，不新增内存 → 应报告"已在队列"而不是"内存已满"
        var again = listener.CaptureImage(bmp, 2, 2, "src", isAdoption: true);
        Assert.Equal(CaptureStatus.AlreadyInQueue, again.Status);
        Assert.Same(first.Item, again.Item);
        Assert.Single(q.UngroupedItems);
    }
}
