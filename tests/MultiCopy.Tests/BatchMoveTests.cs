using MultiCopy.Models;
using MultiCopy.ViewModels;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 多选批量移动到分组：模型层 MoveItems 的顺序/跳过/单次通知语义，以及 ViewModel 多选模式状态流。
/// </summary>
public sealed class BatchMoveTests
{
    [Fact]
    public void MoveItems_FollowsDisplayOrder_SkipsPinnedAndExistingTarget_RaisesOnce()
    {
        var q = new ClipboardQueue();
        var g1 = q.AddGroup("G1");
        var g2 = q.AddGroup("G2");

        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a);
        q.Enqueue(b);

        var c = Text("C");
        q.Enqueue(c, g1.Id);

        var already = Text("Already");
        q.Enqueue(already, g2.Id);
        q.MoveItem(already, g2.Id);

        var globalPinned = Text("GP");
        q.Enqueue(globalPinned);
        q.Pin(globalPinned);

        var groupPinned = Text("GrpP");
        q.Enqueue(groupPinned, g1.Id);
        q.Pin(groupPinned);

        int changedCount = 0;
        q.Changed += (_, _) => changedCount++;

        // 传入顺序故意打乱，并混入置顶项、组内置顶项、已在目标分组的项
        int moved = q.MoveItems(new ClipboardItem[] { c, groupPinned, already, b, globalPinned, a }, g2.Id);

        Assert.Equal(3, moved); // 只有普通项 a、b、c 被移动，其余三项跳过
        Assert.Equal(1, changedCount);
        // G2 原有 already 保持在最前；新移入项按展示顺序（未分组 a → b，再到分组非置顶项 c）追加到末尾
        Assert.Equal(new[] { already, a, b, c }, g2.Items);
        Assert.DoesNotContain(g1.Items, i => !i.IsPinned);
        Assert.True(globalPinned.IsPinned && q.PinnedItems.Contains(globalPinned));
        Assert.True(groupPinned.IsPinned && g1.Items.Contains(groupPinned));
    }

    [Fact]
    public void MoveItems_NullOrUnknownTarget_MovesToUngrouped_AndSameTargetIsNoOp()
    {
        var q = new ClipboardQueue();
        var g1 = q.AddGroup("G1");
        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a, g1.Id);
        q.Enqueue(b);

        // 目标不存在 -> 未分组；b 已在未分组保持原位置末尾，a 追加到未分组
        int moved = q.MoveItems(new[] { b, a }, "not-exist-group-id");
        Assert.Equal(1, moved);
        Assert.Equal(new[] { b, a }, q.UngroupedItems);

        // 移回未分组（已在未分组的项不重复移动）
        int movedAgain = q.MoveItems(new[] { a }, null);
        Assert.Equal(0, movedAgain);
        Assert.Equal(new[] { b, a }, q.UngroupedItems);
    }

    [Fact]
    public void MultiSelect_ChecksSurviveSearchRebuild_AndExitClearsFlags()
    {
        var q = new ClipboardQueue();
        var vm = CreateViewModel(q);
        var a = new TextClipboardItem("alpha", "test");
        var b = new TextClipboardItem("beta", "test");
        var p = new TextClipboardItem("pinned", "test");
        q.Enqueue(a);
        q.Enqueue(b);
        q.Enqueue(p);
        q.Pin(p);

        vm.EnterMultiSelectCommand.Execute(a);
        Assert.True(vm.IsMultiSelectMode);
        Assert.False(vm.IsNormalMode);
        Assert.True(a.IsCheckedForBatch);
        Assert.Equal("已选 1 项", vm.BatchCountText);

        Assert.True(vm.ToggleBatchItem(b));
        Assert.False(vm.ToggleBatchItem(p)); // 置顶项不可勾选
        Assert.Equal(2, vm.CheckedBatchCount);

        // 搜索过滤导致 Rows 重建，勾选标记仍保留在条目对象上
        vm.SearchText = "alpha";
        Assert.True(a.IsCheckedForBatch && b.IsCheckedForBatch);
        vm.SearchText = null;

        vm.ExitMultiSelectCommand.Execute(null);
        Assert.False(vm.IsMultiSelectMode);
        Assert.True(vm.IsNormalMode);
        Assert.Equal(0, vm.CheckedBatchCount);
        Assert.False(a.IsCheckedForBatch || b.IsCheckedForBatch);
    }

    [Fact]
    public void BatchMode_GuardsDestructiveCommands_AndMoveItemsRefusesPinnedGroupTarget()
    {
        var q = new ClipboardQueue();
        var vm = CreateViewModel(q);
        var pinnedG = q.AddGroup("置顶组");
        q.PinGroup(pinnedG);

        var a = Text("A");
        var b = Text("B");
        q.Enqueue(a);
        q.Enqueue(b);

        // 批量移动拒绝以置顶分组为目标（普通项移入置顶分组会粘不出来且无法移回）
        Assert.Equal(0, q.MoveItems(new[] { a }, pinnedG.Id));
        Assert.Contains(a, q.UngroupedItems);

        // 多选模式下删除/置顶/撤销/清空命令均被拦截
        vm.EnterMultiSelectCommand.Execute(a);
        vm.ToggleBatchItem(b); // 现在 a、b 均已勾选
        q.RemoveNormal(b); // 模拟外部移除 b：b 已不在普通集合，计数应变回 1
        Assert.Equal(1, vm.CheckedBatchCount);
        Assert.True(a.IsCheckedForBatch);

        var beforeB = new TextClipboardItem("B2", "t");
        q.Enqueue(beforeB);
        vm.DeleteItemCommand.Execute(a);
        vm.PinCommand.Execute(a);
        Assert.Contains(a, q.UngroupedItems);
        Assert.False(a.IsPinned);

        // 外部把 a 置顶后，a 不再可移动：勾选被自动剪掉，计数刷新
        q.Pin(a);
        Assert.False(a.IsCheckedForBatch);
        Assert.Equal(0, vm.CheckedBatchCount);
        Assert.False(vm.HasBatchChecked);

        vm.ExitMultiSelectCommand.Execute(null);
        Assert.False(vm.IsMultiSelectMode);
        Assert.False(a.IsCheckedForBatch);
    }

    [Fact]
    public void MultiSelect_SwitchTabInBatchMode_DoesNotChangeActiveGroup()
    {
        var q = new ClipboardQueue();
        var vm = CreateViewModel(q);
        var g1 = q.AddGroup("采集组");
        var g2 = q.AddGroup("浏览组");
        q.AddGroup("第三组");
        // 进入 g1 作为活动分组
        var tab1 = vm.Tabs.First(t => t.Kind == ClipboardTabKind.Group && t.Group == g1);
        vm.SelectTabCommand.Execute(tab1);
        Assert.Equal(g1.Id, vm.ActiveGroupId);

        // 多选模式下切到 g2 标签只改过滤，不改采集目标
        var a = Text("A");
        q.Enqueue(a, g1.Id);
        vm.EnterMultiSelectCommand.Execute(a);
        var tab2 = vm.Tabs.First(t => t.Kind == ClipboardTabKind.Group && t.Group == g2);
        vm.SelectTabCommand.Execute(tab2);
        Assert.Equal(g2, vm.SelectedTab!.Group);
        Assert.Equal(g1.Id, vm.ActiveGroupId);

        vm.ExitMultiSelectCommand.Execute(null);
        var tab3 = vm.Tabs.First(t => t.Kind == ClipboardTabKind.Group && t.Group == g2);
        vm.SelectTabCommand.Execute(tab3); // 已在同一标签时 SelectTab 早退，换 g1 再验证退出后恢复正常切换
        var back = vm.Tabs.First(t => t.Kind == ClipboardTabKind.Group && t.Group == g1);
        vm.SelectTabCommand.Execute(back);
        Assert.Equal(g1.Id, vm.ActiveGroupId);
    }

    [Fact]
    public void MultiSelect_SelectAllVisibleThenMove_MovesOnlyVisibleMovableAndExitsMode()
    {
        var q = new ClipboardQueue();
        var vm = CreateViewModel(q);
        var g1 = q.AddGroup("源组");
        var g2 = q.AddGroup("目标组");

        var x1 = new TextClipboardItem("xx-1", "t");
        var x2 = new TextClipboardItem("xx-2", "t");
        var y1 = new TextClipboardItem("yy-1", "t");
        q.Enqueue(x1);
        q.Enqueue(x2);
        q.Enqueue(y1, g1.Id);

        vm.EnterMultiSelectCommand.Execute(x1);
        vm.SearchText = "xx"; // 当前可见只剩 x1、x2
        vm.SelectAllVisibleBatch();
        Assert.Equal(2, vm.CheckedBatchCount);
        Assert.False(y1.IsCheckedForBatch);

        int moved = vm.MoveCheckedBatchToGroup(g2.Id);
        Assert.Equal(2, moved);
        Assert.Equal(new[] { x1, x2 }, g2.Items);
        Assert.Contains(y1, g1.Items);
        Assert.False(vm.IsMultiSelectMode);
        Assert.False(x1.IsCheckedForBatch || x2.IsCheckedForBatch);
    }
}
