using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.State;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 采集管线（监听路径与收编路径共用的那一份逻辑），直接传入现成内容驱动，不经剪贴板。
/// 这里每一条规则都对应过真实问题：Word 回车重广播、粘贴回音、划词助手注入复制键、队列满时刷屏。
/// </summary>
public sealed class CapturePipelineTests
{
    private static ClipboardListenerService NewListener(ClipboardQueue q) => new(q, new ClipboardService());

    [Fact]
    public void Text_SameContentTwiceQuickly_SecondIsSuppressed()
    {
        using var scope = new AppStateScope();
        var q = new ClipboardQueue();
        var listener = NewListener(q);

        Assert.Equal(CaptureStatus.Captured, listener.CaptureText("x", "src", isAdoption: false).Status);
        Assert.Equal(CaptureStatus.Suppressed, listener.CaptureText("x", "src", isAdoption: false).Status);
        Assert.Single(q.UngroupedItems);
    }

    [Fact]
    public void Text_Adoption_IsIdempotent_AndLocatesExistingItem()
    {
        using var scope = new AppStateScope();
        var q = new ClipboardQueue();
        var listener = NewListener(q);

        var first = listener.CaptureText("x", "src", isAdoption: false);
        var again = listener.CaptureText("x", "src", isAdoption: true);

        Assert.Equal(CaptureStatus.AlreadyInQueue, again.Status);
        Assert.Same(first.Item, again.Item);
        Assert.Single(q.UngroupedItems);
    }

    [Fact]
    public void Text_QueueFull_NotifiesOnce_AndRepeatedBroadcastDoesNotSpam()
    {
        using var scope = new AppStateScope(capacity: AppState.MinQueueItems);
        var state = AppState.Instance;
        var q = new ClipboardQueue();
        var listener = NewListener(q);
        for (int i = 0; i < AppState.MinQueueItems; i++)
            Assert.Equal(CaptureStatus.Captured, listener.CaptureText($"t{i}", "src", isAdoption: false).Status);

        int notifications = 0;
        state.QueueFullNotification += Count;
        try
        {
            Assert.Equal(CaptureStatus.QueueFull, listener.CaptureText("overflow", "src", isAdoption: false).Status);
            Assert.Equal(1, notifications);

            // 同一内容被应用重复广播：去重指纹已更新，不能再弹一次
            Assert.Equal(CaptureStatus.Suppressed, listener.CaptureText("overflow", "src", isAdoption: false).Status);
            Assert.Equal(1, notifications);
        }
        finally
        {
            state.QueueFullNotification -= Count;
        }

        void Count(object? sender, EventArgs e) => notifications++;
    }

    [Fact]
    public void Text_NewCopies_GoToActiveGroup()
    {
        using var scope = new AppStateScope();
        var q = new ClipboardQueue();
        var listener = NewListener(q);
        var g = q.AddGroup("G");

        listener.CaptureText("u", "src", isAdoption: false);
        AppState.Instance.ActiveGroupId = g.Id;
        listener.CaptureText("g1", "src", isAdoption: false);

        Assert.Equal("u", Names(q.UngroupedItems));
        Assert.Equal("g1", Names(g.Items));
    }

    [Fact]
    public void Text_OverLengthLimit_IsTruncated()
    {
        using var scope = new AppStateScope();
        var q = new ClipboardQueue();
        var listener = NewListener(q);

        var outcome = listener.CaptureText(new string('a', AppState.MaxItemLength + 500), "src", isAdoption: false);

        Assert.Equal(AppState.MaxItemLength, ((TextClipboardItem)outcome.Item!).Text.Length);
    }

    /// <summary>资源管理器新建文件夹的重命名框会把刚粘贴的内容写回剪贴板——那不是一次新的复制。</summary>
    [Fact]
    public void Text_PasteEcho_IsNotRecaptured_ButExplicitAdoptionStillWorks()
    {
        using var scope = new AppStateScope();
        var state = AppState.Instance;
        var q = new ClipboardQueue();
        var listener = NewListener(q);
        state.RecordPastedText("echo");

        Assert.Equal(CaptureStatus.Suppressed, listener.CaptureText("echo", "src", isAdoption: false).Status);
        Assert.Equal(CaptureStatus.Captured, listener.CaptureText("echo", "src", isAdoption: true).Status);
    }

    /// <summary>划词助手注入的 Ctrl+C 不是用户的复制动作；用户实按的复制键会立即解除抑制。</summary>
    [Fact]
    public void Text_InjectedCopyWindow_SuppressesCapture_UntilARealKeyIsPressed()
    {
        using var scope = new AppStateScope();
        var state = AppState.Instance;
        var q = new ClipboardQueue();
        var listener = NewListener(q);

        state.RecordCopyKey(injected: true);
        Assert.Equal(CaptureStatus.Suppressed, listener.CaptureText("merely selected", "src", isAdoption: false).Status);

        state.RecordCopyKey(injected: false);
        Assert.Equal(CaptureStatus.Captured, listener.CaptureText("really copied", "src", isAdoption: false).Status);
    }
}
