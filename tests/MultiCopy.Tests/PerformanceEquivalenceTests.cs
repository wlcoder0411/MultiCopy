using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MultiCopy.Infrastructure;
using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.ViewModels;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 性能优化等价性回归：所有优化前后的输出（预览、规范化文本、哈希、DIB 字节、解码像素、加密字段）必须完全一致，
/// 同时验证集合批量通知收敛、速取框虚拟化与 DPAPI 密文复用。不用脆弱的毫秒阈值断言。
/// </summary>
public sealed class PerformanceEquivalenceTests : IDisposable
{
    private readonly TempDataDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string LegacyBuildPreview(string text)
    {
        var oneLine = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        if (string.IsNullOrEmpty(oneLine)) return "(空)";
        return oneLine.Length <= 80 ? oneLine : oneLine.Substring(0, 80) + "…";
    }

    [Fact]
    public void BuildPreview_MatchesLegacyReplaceTrimFormula()
    {
        string[] special =
        [
            "", "   ", "\r\n\t ", "a", new string('x', 79), new string('x', 80), new string('x', 81),
            "\r\n\t  前 80 字" + new string('中', 100) + "\n\t ",
            new string(' ', 200) + new string('a', 80) + new string(' ', 200),
            "x" + new string(' ', 500) + "y", "\u00A0\u2003\u3000abc\u3000\u2003\u00A0",
            "ab\r\ncd\nef\rgh\tij", new string('\r', 90), new string('中', 45) + new string('a', 50),
        ];
        foreach (var s in special)
            Assert.Equal(LegacyBuildPreview(s), new TextClipboardItem(s, "t").Preview);

        var rnd = new Random(20261230);
        char[] alphabet = ['a', '中', '\r', '\n', '\t', ' ', '\u00A0', '\u2003', '\u3000', 'x'];
        for (int i = 0; i < 2000; i++)
        {
            int len = rnd.Next(0, 320);
            var chars = new char[len];
            for (int j = 0; j < len; j++) chars[j] = alphabet[rnd.Next(alphabet.Length)];
            string s = new(chars);
            Assert.Equal(LegacyBuildPreview(s), new TextClipboardItem(s, "t").Preview);
        }
    }

    [Fact]
    public void NormalizedTextForDedup_CachedAndInvalidatedOnEdit_AndCaptureStillDedups()
    {
        var item = new TextClipboardItem("  第一行\r\n第二行\r尾行  \n", "src");
        string expected = item.Text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
        Assert.Equal(expected, item.NormalizedTextForDedup);
        Assert.Same(item.NormalizedTextForDedup, item.NormalizedTextForDedup); // 第二次直接命中缓存

        item.Text = "新文本\r\n末尾\r";
        Assert.Equal("新文本\n末尾", item.NormalizedTextForDedup);

        var q = new ClipboardQueue();
        q.Enqueue(new TextClipboardItem("账号A\r\n密码B   \n", "src"));
        var listener = new ClipboardListenerService(q, new ClipboardService());
        using var scope = new AppStateScope(capacity: 100);
        // 换行与末尾空白不同但规范化后相同 → 与优化前一样判重，不重复入队
        var outcome = listener.CaptureText("账号A\n密码B", "src", isAdoption: true);
        Assert.Equal(CaptureStatus.AlreadyInQueue, outcome.Status);
        Assert.Single(q.UngroupedItems);
    }

    [Fact]
    public void ComputeHash_BandedSha256_MatchesWholeBufferSha256_AcrossFormatsAndOddSizes()
    {
        (int W, int H, PixelFormat Fmt)[] cases =
        [
            (1, 1, PixelFormats.Bgra32),
            (37, 101, PixelFormats.Bgra32),
            (4096, 33, PixelFormats.Bgra32), // 宽跨多行块、行数非整除
            (65, 130, PixelFormats.Bgr24),
            (64, 65, PixelFormats.Pbgra32),
            (31, 17, PixelFormats.Gray8),
        ];

        foreach (var (w, h, fmt) in cases)
        {
            int bpp = fmt.BitsPerPixel / 8;
            byte[] raw = new byte[w * h * bpp];
            new Random(w * 1000 + h + bpp).NextBytes(raw);
            var bmp = BitmapSource.Create(w, h, 96, 96, fmt, null, raw, w * bpp);
            bmp.Freeze();
            var item = new ImageClipboardItem(bmp, "src");

            var converted = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            byte[] full = new byte[converted.PixelWidth * converted.PixelHeight * 4];
            converted.CopyPixels(full, converted.PixelWidth * 4, 0);
            string expectedHash = Convert.ToHexString(SHA256.HashData(full));

            Assert.Equal(expectedHash, item.ImageHash);
        }
    }

    private static byte[] LegacyEncodeDib(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight, stride = width * 4;
        byte[] pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        byte[] buffer = new byte[40 + pixels.Length];
        BitConverter.GetBytes(40).CopyTo(buffer, 0);
        BitConverter.GetBytes(width).CopyTo(buffer, 4);
        BitConverter.GetBytes(height).CopyTo(buffer, 8);
        BitConverter.GetBytes((ushort)1).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)32).CopyTo(buffer, 14);
        BitConverter.GetBytes(0).CopyTo(buffer, 16);
        BitConverter.GetBytes(pixels.Length).CopyTo(buffer, 20);
        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(pixels, y * stride, buffer, 40 + (height - 1 - y) * stride, stride);
        return buffer;
    }

    [Fact]
    public void EncodeDib_SingleBuffer_MatchesLegacyByteForByte()
    {
        foreach (var (w, h, fmt) in new[] { (1, 1, PixelFormats.Bgra32), (33, 77, PixelFormats.Bgra32), (19, 23, PixelFormats.Bgr24) })
        {
            int bpp = fmt.BitsPerPixel / 8;
            byte[] raw = new byte[w * h * bpp];
            new Random(w * 31 + h).NextBytes(raw);
            var bmp = BitmapSource.Create(w, h, 96, 96, fmt, null, raw, w * bpp);
            bmp.Freeze();

            byte[] expected = LegacyEncodeDib(bmp);
            byte[]? actual = ImageEncoding.EncodeDib(bmp);
            Assert.NotNull(actual);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void LockedClipboardStream_ReadSeek_AndDecodeMatchByteArrayPipeline()
    {
        // 构造 32x24 32bpp DIB 与 8-bit 调色板 DIB 两种格式，验证「内存指针分段流」与旧 byte[] 拼接解码像素完全一致
        foreach (int bitCount in new[] { 32, 24, 8 })
        {
            int w = 32, h = 24;
            int biSize = 40;
            int paletteSize = bitCount <= 8 ? (1 << bitCount) * 4 : 0;
            int stride = (w * bitCount + 31) / 32 * 4;
            int dibLen = biSize + paletteSize + stride * h;
            byte[] dib = new byte[dibLen];
            BitConverter.GetBytes(biSize).CopyTo(dib, 0);
            BitConverter.GetBytes(w).CopyTo(dib, 4);
            BitConverter.GetBytes(h).CopyTo(dib, 8);
            BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);
            BitConverter.GetBytes((ushort)bitCount).CopyTo(dib, 14);
            BitConverter.GetBytes(stride * h).CopyTo(dib, 20);
            byte[] pixels = new byte[stride * h];
            new Random(bitCount).NextBytes(pixels);
            Buffer.BlockCopy(pixels, 0, dib, biSize + paletteSize, pixels.Length);
            if (bitCount == 8)
            {
                for (int i = 0; i < 256; i++)
                {
                    dib[biSize + i * 4] = (byte)i;
                    dib[biSize + i * 4 + 1] = (byte)(255 - i);
                    dib[biSize + i * 4 + 2] = 128;
                }
                Array.Clear(dib, biSize + paletteSize, stride * h);
                for (int i = 0; i < stride * h; i++) dib[biSize + paletteSize + i] = (byte)(i % 256);
            }

            // 旧管线参考：14 字节 BMP 头 + DIB → MemoryStream
            byte[] fileBytes = new byte[14 + dib.Length];
            fileBytes[0] = (byte)'B'; fileBytes[1] = (byte)'M';
            BitConverter.GetBytes(fileBytes.Length).CopyTo(fileBytes, 2);
            BitConverter.GetBytes(14 + biSize + paletteSize).CopyTo(fileBytes, 10);
            Array.Copy(dib, 0, fileBytes, 14, dib.Length);
            using var refMs = new MemoryStream(fileBytes);
            var refBmp = ClipboardService.DecodeBitmap(refMs);
            Assert.NotNull(refBmp);

            IntPtr native = Marshal.AllocHGlobal(dib.Length);
            try
            {
                Marshal.Copy(dib, 0, native, dib.Length);
                byte[]? prefix = ClipboardService.BuildBmpFileHeader(native, dib.Length);
                Assert.NotNull(prefix);
                using var stream = new ClipboardService.LockedClipboardStream(native, dib.Length, prefix);
                Assert.Equal(fileBytes.Length, stream.Length);

                // 随机 Seek + 分段 Read，结果必须与完整字节数组对应区间一致
                using var refStream = new MemoryStream(fileBytes);
                var rnd = new Random(7 + bitCount);
                for (int step = 0; step < 60; step++)
                {
                    int seekPos = rnd.Next(0, fileBytes.Length + 5);
                    int readCount = rnd.Next(0, 200);
                    stream.Seek(seekPos, SeekOrigin.Begin);
                    refStream.Seek(seekPos, SeekOrigin.Begin);
                    byte[] a = new byte[readCount], b = new byte[readCount];
                    int na = stream.Read(a, 0, readCount);
                    int nb = refStream.Read(b, 0, readCount);
                    Assert.Equal(nb, na);
                    Assert.Equal(b.AsSpan(0, nb).ToArray(), a.AsSpan(0, na).ToArray());
                }

                stream.Position = 0;
                var bmp = ClipboardService.DecodeBitmap(stream);
                Assert.NotNull(bmp);
                Assert.Equal(refBmp.PixelWidth, bmp.PixelWidth);
                Assert.Equal(refBmp.PixelHeight, bmp.PixelHeight);
                byte[] pxA = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
                byte[] pxB = new byte[pxA.Length];
                new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0).CopyPixels(pxA, bmp.PixelWidth * 4, 0);
                new FormatConvertedBitmap(refBmp, PixelFormats.Bgra32, null, 0).CopyPixels(pxB, refBmp.PixelWidth * 4, 0);
                Assert.Equal(pxB, pxA);
            }
            finally
            {
                Marshal.FreeHGlobal(native);
            }
        }

        IntPtr bad = Marshal.AllocHGlobal(40);
        try
        {
            byte[] zero = new byte[40];
            Marshal.Copy(zero, 0, bad, 40); // biSize = 0 非法
            Assert.Null(ClipboardService.BuildBmpFileHeader(bad, 40));
        }
        finally { Marshal.FreeHGlobal(bad); }
    }

    [Fact]
    public void SnippetCipherCache_MarkUsedReusesCipherBytes_UpdateReEncryptsOnlyChangedSnippet()
    {
        var lib = new SnippetLibrary(new List<Snippet>());
        var s1 = lib.Add("手机号", "13800001111", isSecret: true);
        var s2 = lib.Add("密码", "FakePass!99", isSecret: true);
        lib.MarkUsed(s1.Id);

        Dictionary<string, (string NameEnc, string ContentEnc)> ReadCiphers()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_temp.File("snippets.json")));
            var result = new Dictionary<string, (string, string)>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                result[el.GetProperty("id").GetString()!] = (
                    el.GetProperty("nameEnc").GetString()!,
                    el.GetProperty("contentEnc").GetString()!);
            }
            return result;
        }

        var first = ReadCiphers();
        lib.MarkUsed(s2.Id);
        var second = ReadCiphers();
        // DPAPI 每次新加密的密文都含随机 IV（必不同）；两次 MarkUsed 后密文逐字节相同 → 证明未重算全库加密
        Assert.Equal(first, second);
        Assert.Equal(File.ReadAllBytes(_temp.File("snippets.json")), File.ReadAllBytes(_temp.File("snippets.json.v2bak")));

        lib.Update(s1.Id, s1.Name, "13800009999", isSecret: true);
        var third = ReadCiphers();
        Assert.NotEqual(second[s1.Id].ContentEnc, third[s1.Id].ContentEnc);
        Assert.Equal(second[s2.Id], third[s2.Id]); // 未改动的 s2 仍复用缓存

        var loaded = SnippetStorageService.Load();
        Assert.Equal("13800009999", loaded.Single(s => s.Id == s1.Id).Content);
        Assert.Equal("FakePass!99", loaded.Single(s => s.Id == s2.Id).Content);
        // 从磁盘加载后密文已预填缓存，再保存一次密文仍不变
        SnippetStorageService.Save(loaded);
        Assert.Equal(third, ReadCiphers());
    }

    [Fact]
    public void SnippetEntryPreview_MatchesLegacyFirstLineFormula()
    {
        string LegacyPreview(string content)
        {
            if (string.IsNullOrEmpty(content)) return string.Empty;
            string line = content.Split('\n')[0].TrimEnd('\r');
            if (line.Length > 60) line = line[..60] + "…";
            if (content.Contains('\n')) line += " ↵";
            return line;
        }

        string[] samples = ["", "abc", "abc\r\n", "abc\n", "\nabc", new string('中', 61) + "\r\n下一行", "a\r\r\nb", "单行多\r字符"];
        foreach (var content in samples)
        {
            var named = new SnippetEntry(new Snippet { Name = " 备注 ", Content = content, IsSecret = false });
            Assert.Equal("备注", named.Title);
            Assert.Equal(LegacyPreview(content), named.Subtitle);

            var unnamed = new SnippetEntry(new Snippet { Name = "  ", Content = content, IsSecret = false });
            Assert.Equal(LegacyPreview(content), unnamed.Title);

            var secret = new SnippetEntry(new Snippet { Name = "", Content = content, IsSecret = true });
            Assert.Equal("●●●●●●", secret.Title);
        }
    }

    [Fact]
    public void RangeObservableCollection_ReplaceAll_RaisesSingleResetOrNothing()
    {
        var col = new RangeObservableCollection<string>();
        int resetCount = 0, otherCount = 0, propCount = 0;
        col.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resetCount++;
            else otherCount++;
        };
        ((System.ComponentModel.INotifyPropertyChanged)col).PropertyChanged += (_, _) => propCount++;

        var first = new[] { "a", "b", "c" };
        col.ReplaceAll(first);
        Assert.Equal(1, resetCount);
        Assert.Equal(0, otherCount);
        Assert.Equal(2, propCount);

        resetCount = propCount = 0;
        col.ReplaceAll(first); // 引用序列完全相同：零通知
        Assert.Equal(0, resetCount);
        Assert.Equal(0, propCount);

        var second = new[] { "a", "b" };
        col.ReplaceAll(second);
        Assert.Equal(new[] { "a", "b" }, col.ToArray());
        Assert.Equal(1, resetCount);
        Assert.Equal(0, otherCount);
    }

    [Fact]
    public void RebuildRows_FreshRowWrappers_AndSingleReset_NotificationSafeForNonNotifyingComputedProps()
    {
        var q = new ClipboardQueue();
        q.UngroupedItems.Add(TestSupport.Text("a1"));
        q.UngroupedItems.Add(TestSupport.Text("a2"));
        var vm = TestSupport.CreateViewModel(q);

        // 模拟 XAML 中直接绑定 row.CanPin 的 TextBlock：首次读 true，原地置顶后必须靠新 DataContext 读到 false
        string renderedCanPin = vm.Rows.OfType<ClipboardItemRow>().First().CanPin.ToString();
        Assert.Equal("True", renderedCanPin);

        var first = q.UngroupedItems[0];
        vm.RebuildRows(false);
        int events = 0;
        vm.Rows.CollectionChanged += (_, _) => events++;
        q.Pin(first); // a1 已在未分组首，Pin 走 Move(0,0) 不改变顺序 → 最考验引用复用是否误判无变化
        Assert.True(first.IsPinned);
        Assert.True(events <= 1); // 只发一次 Reset（或空列表不重复发），绝不再是 N 次 Add
        var a1Row = vm.Rows.OfType<ClipboardItemRow>().Single(r => ReferenceEquals(r.Item, first));
        Assert.False(a1Row.CanPin);
        Assert.Equal("False", a1Row.CanPin.ToString());
    }

    [Fact]
    public void PackagingProfile_CompactIsLooseSelfContained_AndInstallerPackagesSubdirs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "installer", "MultiCopy.iss")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var compactXml = System.Xml.Linq.XDocument.Load(
            Path.Combine(dir!.FullName, "src", "MultiCopy", "Properties", "PublishProfiles", "win-x64-compact.pubxml"));
        var props = compactXml.Descendants().ToDictionary(x => x.Name.LocalName, x => x.Value);
        Assert.Equal("true", props["SelfContained"]);
        Assert.Equal("false", props["PublishSingleFile"]);
        Assert.Equal("false", props["EnableCompressionInSingleFile"]);
        Assert.Contains("zh-Hans", props["SatelliteResourceLanguages"]);

        // 原单文件配置保留可切回
        var legacyXml = System.Xml.Linq.XDocument.Load(
            Path.Combine(dir.FullName, "src", "MultiCopy", "Properties", "PublishProfiles", "win-x64-selfcontained.pubxml"));
        Assert.Contains(legacyXml.Descendants(), x => x.Name.LocalName == "PublishSingleFile" && x.Value == "true");

        string iss = File.ReadAllText(Path.Combine(dir.FullName, "installer", "MultiCopy.iss"));
        Assert.Contains("Compression=lzma2/ultra64", iss);
        Assert.Contains("recursesubdirs", iss); // 必须包含卫星语言子目录，不能只打包根目录文件
    }

    [Fact]
    public void PinGroup_WhenGroupPositionUnchanged_StillReplacesTabAndUpdatesPinBadge()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("唯一分组"); // 只有一个分组：PinGroup 后 curIdx==targetIdx，Groups 顺序不变
        var vm = TestSupport.CreateViewModel(q);
        var oldTab = vm.Tabs.Single(t => t.Group == g);
        Assert.False(oldTab.IsPinnedGroup);

        int tabEvents = 0;
        vm.Tabs.CollectionChanged += (_, _) => tabEvents++;
        q.PinGroup(g);

        var newTab = vm.Tabs.Single(t => t.Group == g);
        Assert.True(newTab.IsPinnedGroup);
        Assert.NotSame(oldTab, newTab); // 新实例触发 XAML 对非通知属性 IsPinnedGroup 的重绑
        Assert.True(tabEvents >= 1);

        // 反过来取消置顶也一致恢复普通分组标签
        q.UnpinGroup(g);
        Assert.False(vm.Tabs.Single(t => t.Group == g).IsPinnedGroup);
    }

    private sealed class CyclicDto
    {
        public CyclicDto? Self { get; set; }
    }

    [Fact]
    public void JsonFileStoreSave_SerializationFailure_ReturnsFalseWithoutThrowing()
    {
        var cyclic = new CyclicDto();
        cyclic.Self = cyclic; // System.Text.Json 默认抛 JsonException（循环引用）
        bool ok = JsonFileStore.Save(_temp.File("cyclic.json"), cyclic, new JsonSerializerOptions());
        Assert.False(ok);
        Assert.False(File.Exists(_temp.File("cyclic.json")));
    }

    [Fact]
    public void TextBlockBinding_UpdatesAfterPinToggleWithFreshRowWrapper()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var q = new ClipboardQueue();
                q.UngroupedItems.Add(TestSupport.Text("x1"));
                q.UngroupedItems.Add(TestSupport.Text("x2"));
                var vm = TestSupport.CreateViewModel(q);
                // 与 XAML 中 TextBlock Text="{Binding CanPin}" 同一绑定机制；显式 UpdateTarget 同步刷新不依赖消息泵
                var tb = new TextBlock();
                var expr = System.Windows.Data.BindingOperations.SetBinding(
                    tb, TextBlock.TextProperty, new System.Windows.Data.Binding("CanPin"))!;
                void PumpDataBind() => tb.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.DataBind,
                    (Action)(() => { }));

                tb.DataContext = vm.Rows.OfType<ClipboardItemRow>().First(r => !r.Item.IsPinned);
                expr.UpdateTarget();
                PumpDataBind();
                if (tb.Text != "True") throw new InvalidOperationException("初始绑定文本应为 True，实际=" + tb.Text);

                q.Pin(q.UngroupedItems[0]); // 触发 OnChanged → RebuildRows → ReplaceAll(Reset)
                var pinnedRow = vm.Rows.OfType<ClipboardItemRow>().Single(r => r.Item.IsPinned);
                tb.DataContext = pinnedRow; // 列表容器换绑新 DataContext
                expr.UpdateTarget();
                PumpDataBind();
                if (tb.Text != "False") throw new InvalidOperationException("置顶行绑定文本应为 False，实际=" + tb.Text);
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(error);
    }
}
