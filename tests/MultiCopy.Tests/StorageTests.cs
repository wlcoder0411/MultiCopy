using System.IO;
using System.Reflection;
using System.Text.Json;
using MultiCopy.Models;
using MultiCopy.Native;
using MultiCopy.Services;
using MultiCopy.State;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 持久化：索引与设置的真实落盘 / 读回（数据目录指向一次性临时目录），以及数据韧性——
/// 损坏隔离、中断恢复、"读不出来 ≠ 损坏"。后三类都对应过真实事故（v8.4 / v8.5）。
/// </summary>
public sealed class StorageTests : IDisposable
{
    private readonly TempDataDir _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string GroupJson(string name) =>
        "[{\"id\":\"g1\",\"name\":\"" + name + "\",\"isPinned\":false,\"isExpanded\":true,\"createdAt\":\"2026-01-01T00:00:00\",\"pinnedAt\":null,"
        + "\"items\":[{\"type\":\"text\",\"id\":\"t1\",\"sourceApp\":\"s\",\"createdAt\":\"2026-01-01T00:00:00\",\"text\":\"hello\"}]}]";

    // ---------- 分组 / 置顶：落盘与读回 ----------

    [Fact]
    public void Groups_RoundTrip_PreservesInGroupPinnedStateAndOrder()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Pin(b);

        ClipboardStorageService.SaveGroups(q.Groups);

        var reloaded = new ClipboardQueue();
        reloaded.LoadGroups(ClipboardStorageService.LoadGroups());

        var g2 = Assert.Single(reloaded.Groups);
        Assert.Equal(g.Id, g2.Id); // Id 跨会话稳定（活动分组引用依赖它）
        Assert.Equal("B*,A", Names(g2.Items));
    }

    [Fact]
    public void Groups_IsPinnedField_IsWrittenOnlyForPinnedItems()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Pin(b);

        ClipboardStorageService.SaveGroups(q.Groups);

        using var doc = JsonDocument.Parse(File.ReadAllText(_temp.File("groups.json")));
        var items = doc.RootElement[0].GetProperty("items").EnumerateArray().ToList();
        var pinnedItem = Assert.Single(items, i => i.GetProperty("text").GetString() == "B");
        var normalItem = Assert.Single(items, i => i.GetProperty("text").GetString() == "A");
        Assert.False(normalItem.TryGetProperty("isPinned", out _)); // 未置顶条目不写该字段：旧版格式不变
        Assert.True(pinnedItem.GetProperty("isPinned").GetBoolean());
        Assert.Equal("type", pinnedItem.EnumerateObject().First().Name); // 多态判别符仍在首位
    }

    [Fact]
    public void GroupsFile_WithoutIsPinnedField_LoadsAsUnpinned()
    {
        File.WriteAllText(_temp.File("groups.json"), GroupJson("old"));

        var groups = ClipboardStorageService.LoadGroups();

        var item = Assert.Single(Assert.Single(groups).Items);
        Assert.False(item.IsPinned);
        Assert.Equal("hello", ((TextClipboardItem)item).Text);
    }

    [Fact]
    public void Pinned_RoundTrip_Text()
    {
        var q = new ClipboardQueue();
        var u = Text("U");
        q.Enqueue(u);
        q.Pin(u);

        ClipboardStorageService.SavePinned(q.PinnedItems);

        var reloaded = new ClipboardQueue();
        reloaded.LoadPinned(ClipboardStorageService.LoadPinned());

        Assert.Equal("U*", Names(reloaded.PinnedItems));
        Assert.Equal(u.Id, reloaded.PinnedItems[0].Id);
    }

    [Fact]
    public void GroupsFile_ReferencingMissingImage_SkipsThatItem()
    {
        Directory.CreateDirectory(Path.Combine(_temp.Dir, "images"));
        const string json = """
            [{"id":"g1","name":"G","isPinned":false,"isExpanded":true,"createdAt":"2026-01-01T00:00:00","pinnedAt":null,
              "items":[{"type":"image","id":"ghost","imageFile":"ghost.png","width":2,"height":2,"hash":"","sourceApp":"s","createdAt":"2026-01-01T00:00:00"},
                       {"type":"text","id":"t1","sourceApp":"s","createdAt":"2026-01-01T00:00:00","text":"kept"}]}]
            """;
        File.WriteAllText(_temp.File("groups.json"), json);

        var items = Assert.Single(ClipboardStorageService.LoadGroups()).Items;

        Assert.Equal("kept", ((TextClipboardItem)Assert.Single(items)).Text);
    }

    // ---------- 数据韧性 ----------

    [Fact]
    public void CorruptIndex_IsQuarantinedNotDeleted_AndLoadsEmpty()
    {
        File.WriteAllText(_temp.File("groups.json"), "{ this is not json");

        Assert.Empty(ClipboardStorageService.LoadGroups());

        Assert.False(File.Exists(_temp.File("groups.json")));
        string quarantined = Assert.Single(Directory.GetFiles(_temp.Dir, "groups.json.corrupt-*"));
        Assert.Contains("this is not json", File.ReadAllText(quarantined)); // 原内容完整保留，可供人工抢救
        Assert.True(ClipboardStorageService.HasQuarantinedIndex());
        Assert.True(JsonFileStore.AnyQuarantined);
    }

    /// <summary>
    /// v8.5 的真实事故：条目缺少 type 判别符时，System.Text.Json 抛的是 NotSupportedException 而不是 JsonException；
    /// 只接 JsonException 会让程序启动即崩、且每次启动都崩。
    /// </summary>
    [Fact]
    public void ItemMissingTypeDiscriminator_IsTreatedAsCorrupt_NotCrash()
    {
        File.WriteAllText(_temp.File("pinned.json"), """[{"id":"x","text":"hello"}]""");

        Assert.Empty(ClipboardStorageService.LoadPinned());

        Assert.Single(Directory.GetFiles(_temp.Dir, "pinned.json.corrupt-*"));
    }

    [Fact]
    public void LockedFile_IsNotTreatedAsCorrupt()
    {
        File.WriteAllText(_temp.File("groups.json"), GroupJson("locked"));

        using (File.Open(_temp.File("groups.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 被别的进程占着：读不出来 ≠ 损坏，绝不能隔离
            Assert.Empty(ClipboardStorageService.LoadGroups());
        }

        Assert.Empty(Directory.GetFiles(_temp.Dir, "groups.json.corrupt-*"));
        Assert.Equal(GroupJson("locked"), File.ReadAllText(_temp.File("groups.json")));
        Assert.Equal("locked", Assert.Single(ClipboardStorageService.LoadGroups()).Name); // 解锁后下次就能读到
    }

    [Fact]
    public void InterruptedSave_NewerTmpFile_WinsAndIsPromotedToMainFile()
    {
        File.WriteAllText(_temp.File("groups.json"), GroupJson("old"));
        File.WriteAllText(_temp.File("groups.json.tmp"), GroupJson("new")); // 写完 .tmp 还没来得及替换主文件

        Assert.Equal("new", Assert.Single(ClipboardStorageService.LoadGroups()).Name);
        Assert.Equal(GroupJson("new"), File.ReadAllText(_temp.File("groups.json")));
        Assert.False(File.Exists(_temp.File("groups.json.tmp")));
    }

    [Fact]
    public void InterruptedReplace_WindowsBackupFile_IsRecoveredWhenMainFileIsLost()
    {
        // File.Replace 中途被中断时，Windows 会在同目录留下 <目标>~RF<随机>.TMP（被替换下来的旧内容）
        File.WriteAllText(_temp.File("groups.json~RFa1b2c3.TMP"), GroupJson("backup"));

        Assert.Equal("backup", Assert.Single(ClipboardStorageService.LoadGroups()).Name);
        Assert.Equal(GroupJson("backup"), File.ReadAllText(_temp.File("groups.json"))); // 已扶正为主文件
    }

    [Fact]
    public void QuarantinedIndex_BlocksImageCleanup_UntilUserResolvesIt()
    {
        File.WriteAllText(_temp.File("groups.json"), "broken");
        ClipboardStorageService.LoadGroups(); // 触发隔离

        Assert.True(ClipboardStorageService.HasQuarantinedIndex()); // App.OnStartup 据此跳过孤儿图片清理

        foreach (var file in Directory.GetFiles(_temp.Dir, "groups.json.corrupt-*"))
            File.Delete(file);

        Assert.False(ClipboardStorageService.HasQuarantinedIndex()); // 处理掉隔离文件后恢复清理
    }

    [Fact]
    public void CleanupOrphanImages_KeepsReferencedImages_DeletesTheRest()
    {
        string images = Path.Combine(_temp.Dir, "images");
        Directory.CreateDirectory(images);
        File.WriteAllBytes(Path.Combine(images, "keep.png"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(images, "drop.png"), new byte[] { 2 });
        File.WriteAllBytes(Path.Combine(images, "drop.png.tmp"), new byte[] { 3 }); // 中断的写入残留，不属于 *.png

        ClipboardStorageService.CleanupOrphanImages(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "KEEP.png" });

        Assert.Equal("keep.png", Path.GetFileName(Assert.Single(Directory.GetFiles(images))));
        Assert.False(File.Exists(Path.Combine(images, "drop.png.tmp"))); // 中断写入的残留也一并清掉
    }

    // ---------- 落盘指纹 ----------

    /// <summary>
    /// 组内置顶是"原地置顶"：条目已在组首时，置顶 / 取消置顶都不改变顺序、只翻标记。
    /// 指纹若不含标记，这次变化会被判成"没变"而不落盘，重启后置顶丢失。
    /// </summary>
    [Fact]
    public void GroupsFingerprint_ChangesWhenOnlyPinFlagFlips()
    {
        var method = typeof(App).GetMethod("BuildGroupsFingerprint", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        q.Enqueue(a, g.Id);

        string before = (string)method.Invoke(null, new object[] { q.Groups })!;
        q.Pin(a);
        string pinned = (string)method.Invoke(null, new object[] { q.Groups })!;
        q.Unpin(a);
        string after = (string)method.Invoke(null, new object[] { q.Groups })!;

        Assert.NotEqual(before, pinned);
        Assert.Equal(before, after);
    }

    // ---------- 设置 / 片段 ----------

    [Fact]
    public void Settings_MissingFile_GivesDefaults()
    {
        var s = SettingsStorageService.Load();

        Assert.True(s.HotkeyEnabled);
        Assert.Equal((uint)HotkeyModifierKeys.Alt, s.Modifiers);
        Assert.Equal(0x5A, s.Key);
        Assert.Equal(AppState.DefaultMaxQueueItems, s.MaxQueueItems);
    }

    [Fact]
    public void Settings_LegacySingleSuffix_MigratesToPrefix()
    {
        File.WriteAllText(_temp.File("settings.json"),
            """{"hotkeyEnabled":true,"modifiers":1,"key":90,"pasteSuffix":"—— 签名","pasteSuffixIsPostfix":false}""");

        var s = SettingsStorageService.Load();

        Assert.Equal("—— 签名", s.PastePrefix);
        Assert.True(s.IsPastePrefixEnabled);
        Assert.False(s.IsPasteSuffixEnabled);
    }

    [Fact]
    public void Settings_RoundTrip_AndIncrementalUpdateKeepsOtherFields()
    {
        var s = SettingsStorageService.CreateDefault();
        s.PastePrefix = "P";
        s.MaxQueueItems = 50;
        s.PrefixSequenceCurrent = 7;
        Assert.True(SettingsStorageService.Save(s));

        Assert.True(SettingsStorageService.Update(x => x.PrefixSequenceCurrent = 8));

        var back = SettingsStorageService.Load();
        Assert.Equal("P", back.PastePrefix);
        Assert.Equal(50, back.MaxQueueItems);
        Assert.Equal(8, back.PrefixSequenceCurrent);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(500)]
    public void Settings_OutOfRangeCapacity_FallsBackToDefault(int value)
    {
        File.WriteAllText(_temp.File("settings.json"), $"{{\"maxQueueItems\":{value}}}");

        Assert.Equal(AppState.DefaultMaxQueueItems, SettingsStorageService.Load().MaxQueueItems);
    }

    [Fact]
    public void Snippets_RoundTrip_AndCorruptFileGivesEmptyList()
    {
        var lib = new SnippetLibrary(new List<Snippet>());
        lib.Add("签名", "你好", isSecret: false);
        lib.Add("密码", "p@ss", isSecret: true);

        var loaded = new SnippetLibrary(SnippetStorageService.Load());

        Assert.Equal(2, loaded.Count);
        Assert.True(loaded.Snippets[1].IsSecret);

        File.WriteAllText(_temp.File("snippets.json"), "[{ broken");
        Assert.Empty(SnippetStorageService.Load());
        Assert.Single(Directory.GetFiles(_temp.Dir, "snippets.json.corrupt-*"));
    }
}
