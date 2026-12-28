using MultiCopy.Models;
using MultiCopy.ViewModels;
using static MultiCopy.Tests.TestSupport;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 随机操作 + 每步不变量校验。队列是个小状态机（置顶 / 分组 / 撤销 / 批量操作互相影响），
/// 定向用例只能覆盖"想到过的"路径；这里用固定种子的随机序列把没想到的组合也走一遍，
/// 任何一步破坏不变量或让界面行与队列不一致，都会带着 seed / 步数 / 操作类型报出来。
/// </summary>
public sealed class ClipboardQueueFuzzTests
{
    private const int Operations = 1500;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    public void RandomOperations_KeepInvariantsAndRowsConsistent(int seed)
    {
        var rnd = new Random(seed);
        var q = new ClipboardQueue();
        var vm = CreateViewModel(q);

        for (int op = 0; op < Operations; op++)
        {
            int pick = rnd.Next(15);
            string? failure = Apply(q, vm, rnd, pick);
            Assert.True(failure == null, $"seed={seed} op={op} pick={pick}: {failure}");

            string broken = FindBrokenInvariant(q);
            Assert.True(broken == "", $"seed={seed} op={op} pick={pick}: 不变量被破坏：{broken}");

            string brokenRows = FindBrokenRows(q, vm);
            Assert.True(brokenRows == "", $"seed={seed} op={op} pick={pick}: 行构建不一致：{brokenRows}");
        }
    }

    /// <summary>执行一种随机操作；操作本身若返回失败原因则返回它，否则返回 null。</summary>
    private static string? Apply(ClipboardQueue q, MainViewModel vm, Random rnd, int pick)
    {
        var all = AllItems(q);
        var pinned = q.EnumeratePinnedItems().ToList();
        var normals = q.UngroupedItems
            .Concat(q.Groups.Where(g => !g.IsPinned).SelectMany(g => g.Items).Where(i => !i.IsPinned)).ToList();
        var openGroups = q.Groups.Where(g => !g.IsPinned).ToList();

        switch (pick)
        {
            case 0: // 入队（文本 / 链接 / 图片，落到未分组或某个普通分组）
                if (all.Count < 60)
                {
                    int roll = rnd.Next(6);
                    ClipboardItem item = roll == 0
                        ? Image()
                        : roll == 1 ? Text("https://e" + rnd.Next(3))
                        : Text("t" + rnd.Next(8));
                    if (openGroups.Count > 0 && rnd.Next(2) == 0)
                        q.Enqueue(item, openGroups[rnd.Next(openGroups.Count)].Id);
                    else
                        q.Enqueue(item);
                }
                break;
            case 1:
                if (all.Count > 0) q.Pin(all[rnd.Next(all.Count)]);
                break;
            case 2:
                if (pinned.Count > 0)
                    q.Unpin(pinned[rnd.Next(pinned.Count)],
                        openGroups.Count > 0 ? openGroups[rnd.Next(openGroups.Count)].Id : null);
                break;
            case 3:
                if (normals.Count > 0) q.RemoveNormal(normals[rnd.Next(normals.Count)]);
                break;
            case 4:
                if (pinned.Count > 0) q.RemovePinned(pinned[rnd.Next(pinned.Count)]);
                break;
            case 5:
                q.UndoLastRemoval();
                break;
            case 6:
                if (normals.Count > 0)
                {
                    var target = openGroups.Count > 0 ? openGroups[rnd.Next(openGroups.Count)].Id : null;
                    q.MoveItem(normals[rnd.Next(normals.Count)], target);
                }
                break;
            case 7:
                if (rnd.Next(25) == 0) q.ClearNormal();
                break;
            case 8:
            case 9: // 整组置顶 / 取消整组置顶
                if (q.Groups.Count > 0)
                {
                    var g = q.Groups[rnd.Next(q.Groups.Count)];
                    if (g.IsPinned) q.UnpinGroup(g);
                    else q.PinGroup(g);
                }
                break;
            case 10:
                if (q.Groups.Count > 0 && rnd.Next(20) == 0)
                    q.RemoveGroup(q.Groups[rnd.Next(q.Groups.Count)], rnd.Next(2) == 0);
                break;
            case 11:
                if (q.Groups.Count > 0 && rnd.Next(20) == 0)
                    q.ClearGroup(q.Groups[rnd.Next(q.Groups.Count)]);
                break;
            case 12:
                if (q.Groups.Count < 4) q.AddGroup("G" + rnd.Next(100));
                break;
            case 13: // 原地编辑：只改内容不改结构，所有不变量与行构建都应保持
                var texts = all.OfType<TextClipboardItem>().ToList();
                if (texts.Count > 0)
                    q.EditText(texts[rnd.Next(texts.Count)], "e" + rnd.Next(5));
                break;
            case 14: // 批量移动：随机取若干条（混着置顶/非置顶），移动到随机目标分组
                if (all.Count > 0)
                {
                    var sample = Enumerable.Range(0, rnd.Next(1, 5))
                        .Select(_ => all[rnd.Next(all.Count)])
                        .ToList();
                    string? target = q.Groups.Count > 0 && rnd.Next(3) > 0
                        ? q.Groups[rnd.Next(q.Groups.Count)].Id
                        : null;
                    q.MoveItems(sample, target);
                }
                break;
        }
        return null;
    }
}
