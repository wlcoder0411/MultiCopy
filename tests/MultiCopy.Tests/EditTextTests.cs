using MultiCopy.Models;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 原地编辑：改的是内容，不是条目——位置、置顶、分组都不该被牵动；
/// 持久化指纹必须感知"改了字但长度没变"的修改，否则置顶 / 分组里的修改重启后丢失。
/// </summary>
public sealed class EditTextTests
{
    [Fact]
    public void EditText_KeepsPositionAndIdentity()
    {
        var q = new ClipboardQueue();
        var a = Text("a");
        var b = Text("teh");
        var c = Text("c");
        q.Enqueue(a);
        q.Enqueue(b);
        q.Enqueue(c);

        Assert.True(q.EditText(b, "the"));

        Assert.Equal(new[] { a, b, c }, q.UngroupedItems); // 仍在原位，且是同一个对象
        Assert.Equal("the", b.Text);
        Assert.Equal("the", b.Preview);
    }

    [Fact]
    public void EditText_KeepsPinnedAndGroupMembership()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var pinned = Text("teh");
        var inGroup = Text("teh");
        q.Enqueue(pinned);
        q.Enqueue(inGroup, g.Id);
        q.Pin(pinned);
        q.Pin(inGroup);

        Assert.True(q.EditText(pinned, "the"));
        Assert.True(q.EditText(inGroup, "the"));

        Assert.Same(pinned, Assert.Single(q.PinnedItems));
        Assert.True(pinned.IsPinned);
        Assert.Same(inGroup, Assert.Single(g.Items));
        Assert.True(inGroup.IsPinned);
        Assert.Equal("", FindBrokenInvariant(q));
    }

    [Fact]
    public void EditText_RefreshesPreviewAndLinkMark()
    {
        var q = new ClipboardQueue();
        var link = Text("https://example.com");
        q.Enqueue(link);
        Assert.True(link.IsLink);
        int version = link.EditVersion;

        q.EditText(link, "hello");

        Assert.False(link.IsLink);
        Assert.Equal("hello", link.Preview);
        Assert.Equal(version + 1, link.EditVersion);
    }

    /// <summary>列表行绑定的是 Item.Preview / Item.IsLink：它们必须随 Text 一起发出变更通知，否则行上还显示旧内容。</summary>
    [Fact]
    public void EditText_RaisesPropertyChangedForBoundMembers()
    {
        var item = Text("a");
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        item.Text = "b";

        Assert.Contains(nameof(TextClipboardItem.Text), changed);
        Assert.Contains(nameof(TextClipboardItem.Preview), changed);
        Assert.Contains(nameof(TextClipboardItem.IsLink), changed);
    }

    [Fact]
    public void EditText_SameText_OrItemNotInQueue_IsNoOp()
    {
        var q = new ClipboardQueue();
        var item = Text("same");
        q.Enqueue(item);
        int changes = 0;
        q.Changed += (_, _) => changes++;

        Assert.False(q.EditText(item, "same")); // 内容没变
        Assert.False(q.EditText(item, null));
        Assert.Equal(0, changes);
        Assert.Equal(0, item.EditVersion);

        q.RemoveNormal(item);
        Assert.False(q.EditText(item, "other")); // 已不在队列里
        Assert.Equal("same", item.Text);
    }

    [Fact]
    public void EditText_RaisesChangedOnce()
    {
        var q = new ClipboardQueue();
        var item = Text("a");
        q.Enqueue(item);
        int changes = 0;
        q.Changed += (_, _) => changes++;

        q.EditText(item, "b");

        Assert.Equal(1, changes);
    }

    /// <summary>改错别字这种"长度不变"的修改必须改变指纹——指纹原先只看 Text.Length。</summary>
    [Fact]
    public void Fingerprints_SenseEditOfSameLength()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var pinned = Text("teh");
        var grouped = Text("teh");
        q.Enqueue(pinned);
        q.Enqueue(grouped, g.Id);
        q.Pin(pinned);
        string pinnedBefore = App.BuildPinnedFingerprint(q.PinnedItems);
        string groupsBefore = App.BuildGroupsFingerprint(q.Groups);

        q.EditText(pinned, "the");
        q.EditText(grouped, "the");

        Assert.NotEqual(pinnedBefore, App.BuildPinnedFingerprint(q.PinnedItems));
        Assert.NotEqual(groupsBefore, App.BuildGroupsFingerprint(q.Groups));
    }
}
