using MultiCopy.Models;
using MultiCopy.ViewModels;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>各标签的行构建：置顶区、分组标签、类型筛选、搜索，以及行上的操作开关。</summary>
public sealed class MainViewModelRowTests
{
    private sealed class Fixture
    {
        public required ClipboardQueue Queue { get; init; }
        public required MainViewModel Vm { get; init; }
        public required ClipboardGroup G1 { get; init; }
        public required ClipboardGroup G2 { get; init; }
        public required ClipboardItem U1 { get; init; }
        public required ClipboardItem A { get; init; }
        public required ClipboardItem B { get; init; }
        public required ClipboardItem Link { get; init; }
        public required ClipboardItem U { get; init; }

        public ClipboardTab GroupTab(ClipboardGroup g) => Vm.Tabs.First(t => t.Kind == ClipboardTabKind.Group && t.Group == g);
    }

    /// <summary>未分组 [U1, U]，分组 G1 [A, B]，分组 G2 [链接]；pinBoth 时再把 U 置为全局置顶、B 置为组内置顶。</summary>
    private static Fixture Create(bool pinBoth = true)
    {
        var q = new ClipboardQueue();
        var u1 = Text("U1");
        q.Enqueue(u1);
        var g1 = q.AddGroup("G1");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g1.Id);
        q.Enqueue(b, g1.Id);
        var g2 = q.AddGroup("G2");
        var link = Text("https://example.com");
        q.Enqueue(link, g2.Id);
        var u = Text("U");
        q.Enqueue(u);
        var vm = CreateViewModel(q);
        if (pinBoth)
        {
            q.Pin(u);
            q.Pin(b);
        }
        return new Fixture { Queue = q, Vm = vm, G1 = g1, G2 = g2, U1 = u1, A = a, B = b, Link = link, U = u };
    }

    [Fact]
    public void AllTab_PinnedSectionUnionsGlobalAndInGroupPinned_EachItemOnce()
    {
        var f = Create(pinBoth: false);
        Assert.Equal("5/30", f.Vm.CapacityText);

        f.Queue.Pin(f.U);
        f.Queue.Pin(f.B);

        Assert.Equal("#置顶|U*|B*|U1|A|https://example.com", RowNames(f.Vm));
        Assert.Equal("3/30", f.Vm.CapacityText); // 组内置顶不占容量
        var rows = f.Vm.Rows.OfType<ClipboardItemRow>().ToList();
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, rows.Select(r => r.Item.DisplayIndex)); // 行顺序 = 编号
        var bRow = RowOf(f.Vm, f.B);
        Assert.True(bRow.IsPinnedContext);
        Assert.True(bRow.CanUnpin);
        Assert.False(bRow.CanPin);
        Assert.True(f.Vm.IsKeepAfterPaste(f.B));
        Assert.Equal("", FindBrokenRows(f.Queue, f.Vm));
    }

    [Fact]
    public void PinnedTab_ListsGlobalAndInGroupPinned()
    {
        var f = Create();
        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.Pinned));

        Assert.Equal("U*|B*", RowNames(f.Vm));
    }

    [Fact]
    public void GroupTab_InGroupPinnedStaysFirst()
    {
        var f = Create();
        f.Vm.SelectTabCommand.Execute(f.GroupTab(f.G1));

        Assert.Equal("B*|A", RowNames(f.Vm));
        var bRow = RowOf(f.Vm, f.B);
        Assert.True(bRow.IsPinnedContext);
        Assert.True(bRow.CanUnpin);
        Assert.False(bRow.CanPin);
        Assert.False(bRow.CanManage); // 不可"移动到分组"
        Assert.False(bRow.CanSplit); // 不可"按行拆分"
        Assert.Same(f.G1, bRow.Group);
        Assert.Equal(f.G1.Id, f.Vm.ActiveGroupId); // 分组标签仍是活动分组
    }

    [Fact]
    public void TypeFilterTabs_ShowEveryItemOnce()
    {
        var f = Create();

        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.TypeText));
        Assert.Equal("U*|B*|U1|A", RowNames(f.Vm));

        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.TypeLink));
        Assert.Equal("https://example.com", RowNames(f.Vm));

        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.TypeImage));
        Assert.Empty(f.Vm.Rows);
    }

    [Fact]
    public void Search_FindsInGroupPinnedInsidePinnedSection()
    {
        var f = Create();

        f.Vm.SearchText = "B";
        Assert.Equal("#置顶|B*", RowNames(f.Vm));

        f.Vm.SearchText = null;
        Assert.Equal("#置顶|U*|B*|U1|A|https://example.com", RowNames(f.Vm));
    }

    [Fact]
    public void RevealItem_CanLocateInGroupPinnedFromAnotherGroupTab()
    {
        var f = Create();
        f.Vm.SelectTabCommand.Execute(f.GroupTab(f.G2));

        f.Vm.RevealItem(f.B);

        Assert.Same(f.B, f.Vm.SelectedItem);
        Assert.Equal(ClipboardTabKind.TypeText, f.Vm.SelectedTab!.Kind);
    }

    [Fact]
    public void UnpinCommand_InGroupPinned_ReturnsToItsGroupEnd()
    {
        var f = Create();

        f.Vm.UnpinCommand.Execute(f.B);

        Assert.Equal("A,B", Names(f.G1.Items));
        Assert.False(f.B.IsPinned);
        Assert.Equal("#置顶|U*|U1|A|B|https://example.com", RowNames(f.Vm));
        var bRow = RowOf(f.Vm, f.B);
        Assert.False(bRow.IsPinnedContext);
        Assert.True(bRow.CanPin);
        Assert.False(bRow.CanUnpin);
        Assert.True(bRow.CanManage);
    }

    // ---------- "来自分组"标记 ----------

    [Fact]
    public void GroupTag_ShowsOnlyForInGroupPinned_InSummaryViews()
    {
        var f = Create();

        // 「全部」的置顶区：B 标出所属分组，U（全局置顶）不标
        var bAll = RowOf(f.Vm, f.B);
        Assert.True(bAll.ShowGroupTag);
        Assert.Same(f.G1, bAll.Group);
        Assert.False(RowOf(f.Vm, f.U).ShowGroupTag);

        // 「置顶」标签：同样标出
        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.Pinned));
        Assert.True(RowOf(f.Vm, f.B).ShowGroupTag);
        Assert.False(RowOf(f.Vm, f.U).ShowGroupTag);

        // 它自己分组的标签里：每行都属于该分组，不标
        f.Vm.SelectTabCommand.Execute(f.GroupTab(f.G1));
        Assert.False(RowOf(f.Vm, f.B).ShowGroupTag);

        // 类型筛选里也不标
        f.Vm.SelectTabCommand.Execute(TabOf(f.Vm, ClipboardTabKind.TypeText));
        Assert.False(RowOf(f.Vm, f.B).ShowGroupTag);
    }

    [Fact]
    public void GroupTag_DisappearsAfterUnpin()
    {
        var f = Create();
        f.Vm.UnpinCommand.Execute(f.B);

        Assert.False(RowOf(f.Vm, f.B).ShowGroupTag);
    }
}
