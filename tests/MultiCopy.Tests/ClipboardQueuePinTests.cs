using MultiCopy.Models;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 队列的置顶语义：全局置顶 / 组内置顶 / 整组置顶三种状态，
/// 以及它们与出队、编号、撤销、批量操作的关系。
/// </summary>
public sealed class ClipboardQueuePinTests
{
    private static (ClipboardQueue Q, ClipboardGroup G, ClipboardItem A, ClipboardItem B, ClipboardItem C) GroupWithThreeItems()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        var c = Text("C");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Enqueue(c, g.Id);
        return (q, g, a, b, c);
    }

    private static ClipboardQueue MixedQueue()
    {
        var q = new ClipboardQueue();
        q.Enqueue(Text("U1"));
        q.Enqueue(Text("U2"));
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        var c = Text("C");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Enqueue(c, g.Id);
        var g2 = q.AddGroup("G2");
        q.Enqueue(Text("X"), g2.Id);
        return q;
    }

    // ---------- 组内置顶 ----------

    [Fact]
    public void PinInsideGroup_KeepsItemInGroupAndMovesItToTop()
    {
        var (q, g, _, b, _) = GroupWithThreeItems();
        int changed = 0;
        q.Changed += (_, _) => changed++;

        q.Pin(b);

        Assert.Equal("B*,A,C", Names(g.Items));
        Assert.True(b.IsPinned);
        Assert.Contains(b, g.Items);
        Assert.Empty(q.PinnedItems);
        Assert.Equal("B*", Names(q.EnumeratePinnedItems()));
        Assert.Equal(g.Id, q.GetGroupIdOf(b));
        Assert.Equal(1, changed);
        Assert.Equal(2, q.NormalCount); // 组内置顶不占容量
        Assert.Equal("", FindBrokenInvariant(q));
    }

    [Fact]
    public void PinTwice_AppendsNewPinnedAfterExistingOnes()
    {
        var (q, g, _, b, c) = GroupWithThreeItems();
        q.Pin(b);
        q.Pin(c);
        Assert.Equal("B*,C*,A", Names(g.Items));

        int changed = 0;
        q.Changed += (_, _) => changed++;
        q.Pin(c); // 重复置顶无副作用
        Assert.Equal("B*,C*,A", Names(g.Items));
        Assert.Equal(0, changed);
    }

    [Fact]
    public void PeekAndDequeue_NeverConsumeInGroupPinned()
    {
        var q = MixedQueue();
        var g = q.Groups[0];
        var a = g.Items[0];
        var b = g.Items[1];
        var c = g.Items[2];
        var u1 = q.UngroupedItems[0];
        var u2 = q.UngroupedItems[1];
        var x = q.Groups[1].Items[0];
        q.Pin(b);
        q.Pin(c);

        Assert.Same(u1, q.Peek()); // 全局：先取未分组队首
        Assert.Same(a, q.Peek(g.Id)); // 组内：跳过置顶项
        Assert.Same(a, q.Dequeue(g.Id));
        Assert.Equal("B*,C*", Names(g.Items));
        Assert.Null(q.Peek(g.Id)); // 组内只剩置顶项：放行，不消耗
        Assert.Null(q.Dequeue(g.Id));
        Assert.Equal("B*,C*", Names(g.Items));

        // 未分组清空后，全局出队跳过 G 的置顶项落到 G2
        q.RemoveNormal(u1);
        q.RemoveNormal(u2);
        Assert.Same(x, q.Peek());
        q.Pin(x);
        Assert.Null(q.Peek());
        Assert.Equal("", FindBrokenInvariant(q));
    }

    [Fact]
    public void Numbering_ListsAllPinnedFirstThenUngroupedThenGroupNormals()
    {
        var q = MixedQueue();
        var g = q.Groups[0];
        q.Pin(g.Items[1]);
        q.Pin(g.Items[2]);

        var indexed = q.EnumerateIndexedItems().ToList();

        Assert.Equal("B*,C*,U1,U2,A,X", Names(indexed));
        Assert.Equal(6, indexed.Distinct().Count()); // 每项恰好编号一次
    }

    // ---------- 取消置顶 ----------

    [Fact]
    public void Unpin_InGroupPinned_StaysInItsOwnGroup()
    {
        var q = new ClipboardQueue();
        var g1 = q.AddGroup("G1");
        var g2 = q.AddGroup("G2");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g1.Id);
        q.Enqueue(b, g1.Id);
        q.Enqueue(Text("X"), g2.Id);

        q.Pin(b);
        q.Unpin(b, g2.Id); // 活动分组是 G2，也不该跑过去

        Assert.Equal("A,B", Names(g1.Items));
        Assert.False(b.IsPinned);
        Assert.Equal("X", Names(g2.Items));
        Assert.Equal(3, q.NormalCount);
        Assert.Empty(q.EnumeratePinnedItems());
    }

    [Fact]
    public void PinAndUnpin_UngroupedItem_UsesGlobalPinnedCollection()
    {
        var q = new ClipboardQueue();
        var g2 = q.AddGroup("G2");
        q.Enqueue(Text("X"), g2.Id);
        var u = Text("U");
        q.Enqueue(u);

        q.Pin(u);
        Assert.Equal("U*", Names(q.PinnedItems));
        Assert.DoesNotContain(u, q.UngroupedItems);

        q.Unpin(u, g2.Id);
        Assert.Equal("X,U", Names(g2.Items));
        Assert.False(u.IsPinned);
    }

    // ---------- 删除与撤销 ----------

    [Fact]
    public void RemovePinned_FindsInGroupItem_AndUndoRestoresItStillPinned()
    {
        var (q, g, a, b, c) = GroupWithThreeItems();
        q.Pin(b);
        q.Pin(c); // B*,C*,A

        q.RemovePinned(c);
        Assert.Equal("B*,A", Names(g.Items));
        Assert.DoesNotContain(c, g.Items);
        Assert.True(q.CanUndo);

        Assert.Same(c, q.UndoLastRemoval());
        Assert.Equal("B*,C*,A", Names(g.Items));
        Assert.True(c.IsPinned);

        q.RemoveNormal(a);
        Assert.Same(a, q.UndoLastRemoval());
        Assert.Equal("B*,C*,A", Names(g.Items));
        Assert.False(a.IsPinned);
    }

    [Fact]
    public void RemoveNormal_RefusesPinnedItems()
    {
        var (q, g, _, b, _) = GroupWithThreeItems();
        q.Pin(b);

        Assert.False(q.RemoveNormal(b));
        Assert.Equal("B*,A,C", Names(g.Items));
    }

    [Fact]
    public void RemovePinned_GlobalPinned_DeleteAndUndoUnchanged()
    {
        var q = new ClipboardQueue();
        var u = Text("U");
        q.Enqueue(u);
        q.Pin(u);

        q.RemovePinned(u);
        Assert.Same(u, q.UndoLastRemoval());
        Assert.Equal("U*", Names(q.PinnedItems));
    }

    /// <summary>
    /// 回归：删除组内某项后再置顶 / 取消置顶别的项，此时撤销会按"删除时的旧下标"插回，
    /// 把置顶块从中间劈开（随机校验发现的缺陷，定向用例当时没覆盖到）。
    /// </summary>
    [Fact]
    public void Undo_KeepsPinnedBlockLeading()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        var c = Text("C");
        var d = Text("D");
        foreach (var it in new[] { a, b, c, d }) q.Enqueue(it, g.Id);
        q.Pin(b);
        q.Pin(c); // B*,C*,A,D
        q.RemoveNormal(a); // B*,C*,D
        q.Pin(d); // B*,C*,D*

        Assert.Same(a, q.UndoLastRemoval());
        Assert.Equal("B*,C*,D*,A", Names(g.Items)); // 普通项不会被插回置顶块中间

        q.RemovePinned(c); // B*,D*,A
        q.Unpin(b); // D*,A,B
        Assert.Same(c, q.UndoLastRemoval());
        Assert.Equal("D*,C*,A,B", Names(g.Items)); // 置顶项只会插回置顶块内
        Assert.Equal("", FindBrokenInvariant(q));
    }

    // ---------- 批量操作 ----------

    [Fact]
    public void ClearNormal_KeepsInGroupPinnedItems()
    {
        var q = new ClipboardQueue();
        q.Enqueue(Text("U"));
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Pin(b);
        var gp = q.AddGroup("GP");
        var p = Text("P");
        q.Enqueue(p, gp.Id);
        q.PinGroup(gp);

        q.ClearNormal();

        Assert.Empty(q.UngroupedItems);
        Assert.Equal("B*", Names(g.Items));
        Assert.Equal("P", Names(gp.Items));
        Assert.True(gp.IsPinned);
        Assert.False(q.CanUndo);
    }

    [Fact]
    public void RemoveGroup_MovesInGroupPinnedItemsToGlobalPinned()
    {
        var (q, g, a, b, c) = GroupWithThreeItems();
        q.Pin(b);

        q.RemoveGroup(g, moveItemsToUngrouped: true);

        Assert.Equal("B*", Names(q.PinnedItems));
        Assert.True(b.IsPinned);
        Assert.Equal("A,C", Names(q.UngroupedItems));
        Assert.Null(q.FindGroup(g.Id));
        Assert.Same(a, q.UngroupedItems[0]);
        Assert.Same(c, q.UngroupedItems[1]);
    }

    [Fact]
    public void ClearGroup_StillClearsWholeGroup()
    {
        var (q, g, _, b, _) = GroupWithThreeItems();
        q.Pin(b);

        q.ClearGroup(g);

        Assert.Empty(g.Items);
    }

    // ---------- 守卫 ----------

    [Fact]
    public void MoveItem_And_SplitLines_RefusePinnedItems()
    {
        var q = new ClipboardQueue();
        var g1 = q.AddGroup("G1");
        var g2 = q.AddGroup("G2");
        var a = Text("A\nB");
        q.Enqueue(a, g1.Id);
        q.Pin(a);

        q.MoveItem(a, g2.Id);
        Assert.Contains(a, g1.Items);
        Assert.DoesNotContain(a, g2.Items);

        Assert.False(q.SplitIntoLines(a, new List<string> { "A", "B" }));
        Assert.Single(g1.Items);
    }

    [Fact]
    public void Pin_InsidePinnedGroup_IsNoOp()
    {
        var q = new ClipboardQueue();
        var gp = q.AddGroup("GP");
        var p = Text("P");
        q.Enqueue(p, gp.Id);
        q.PinGroup(gp);

        q.Pin(p);

        Assert.False(p.IsPinned);
        Assert.Equal("P", Names(gp.Items));
    }

    // ---------- 组内置顶 × 整组置顶 ----------

    [Fact]
    public void PinnedGroup_And_InGroupPinned_Interplay()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g.Id);
        q.Enqueue(b, g.Id);
        q.Pin(b);

        q.PinGroup(g);
        Assert.Equal("B*,A", Names(g.Items));
        Assert.Null(q.Peek(g.Id));
        Assert.Null(q.Peek());

        q.UnpinGroup(g);
        Assert.Equal("B*,A", Names(g.Items));
        Assert.Same(a, q.Peek(g.Id));
        Assert.Same(a, q.Peek());

        q.PinGroup(g);
        q.Unpin(b); // 整组置顶的分组里取消单项置顶：标记清除、回到组尾
        Assert.Equal("A,B", Names(g.Items));
        q.UnpinGroup(g);
        Assert.Same(a, q.Peek(g.Id));
        Assert.Equal("", FindBrokenInvariant(q));
    }

    /// <summary>
    /// 回归：整组置顶的分组里有两个单项置顶时取消第一个，
    /// 必须把它挪到后面，否则之后取消整组置顶会留下"普通项, 置顶项"的布局。
    /// </summary>
    [Fact]
    public void Unpin_InsidePinnedGroup_KeepsLeadingPinnedBlockValid()
    {
        var q = new ClipboardQueue();
        var g = q.AddGroup("G");
        var b = Text("B2");
        var c = Text("C2");
        q.Enqueue(b, g.Id);
        q.Enqueue(c, g.Id);
        q.Pin(b);
        q.Pin(c); // B*,C*
        q.PinGroup(g);
        q.Unpin(b); // C*,B
        q.UnpinGroup(g);

        Assert.Equal("C2*,B2", Names(g.Items));
        Assert.Same(b, q.Peek(g.Id));
        Assert.Equal("", FindBrokenInvariant(q));
    }

    // ---------- 加载 ----------

    [Fact]
    public void LoadGroups_StablyMovesPinnedItemsToTop()
    {
        var q = new ClipboardQueue();
        var g = new ClipboardGroup("G");
        var a = Text("A");
        var b = Text("B");
        var c = Text("C");
        var d = Text("D");
        b.IsPinned = true;
        d.IsPinned = true;
        foreach (var it in new[] { a, b, c, d }) g.Items.Add(it);

        q.LoadGroups(new[] { g });

        Assert.Equal("B*,D*,A,C", Names(g.Items));
    }
}
