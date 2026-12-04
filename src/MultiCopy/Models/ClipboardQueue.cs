using System.Collections.ObjectModel;

namespace MultiCopy.Models;

/// <summary>
/// 剪贴板队列。支持内容分组（QQ 风格）：
/// - UngroupedItems：未分组普通项（默认状态全部落此，UI 扁平渲染）。
/// - Groups：用户创建的分组列表，每个分组含自己的 Items。
/// - PinnedItems：置顶集合（不归属任何分组，不参与自动出队）。
/// 出队（Peek/Dequeue）范围由 activeGroupId 参数决定：
/// 选中分组时仅该分组内 FIFO；未选中（null）时按界面展示顺序（未分组 → 各分组）取第一条，
/// 与列表左侧编号严格一致。全部访问在 UI 线程，故直接使用 ObservableCollection 兼做逻辑与绑定。
/// </summary>
public sealed class ClipboardQueue
{
    /// <summary>未分组普通项（默认状态全部落此，UI 扁平渲染）。</summary>
    public ObservableCollection<ClipboardItem> UngroupedItems { get; } = new();

    /// <summary>用户创建的分组列表。</summary>
    public ObservableCollection<ClipboardGroup> Groups { get; } = new();

    /// <summary>置顶集合（不参与自动出队，双击粘贴后保留）。不归属任何分组。</summary>
    public ObservableCollection<ClipboardItem> PinnedItems { get; } = new();

    public bool HasNormal => UngroupedItems.Count > 0 || AnyGroupHasItems();

    public bool HasUngrouped => UngroupedItems.Count > 0;

    public bool IsEmpty => !HasNormal && PinnedItems.Count == 0;

    /// <summary>普通项数量（不含置顶分组内的项，用于容量上限检查）。</summary>
    public int NormalCount => UngroupedItems.Count + SumNonPinnedGroupItems();

    /// <summary>队列内容变化时触发（用于重建列表行、刷新状态与空状态提示）。</summary>
    public event EventHandler? Changed;

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private bool AnyGroupHasItems()
    {
        foreach (var g in Groups)
            if (g.Items.Count > 0) return true;
        return false;
    }

    /// <summary>非置顶分组内的项数总和（置顶分组内的项不占用容量上限）。</summary>
    private int SumNonPinnedGroupItems()
    {
        int sum = 0;
        foreach (var g in Groups)
            if (!g.IsPinned) sum += g.Items.Count;
        return sum;
    }

    /// <summary>查找分组。</summary>
    public ClipboardGroup? FindGroup(string? id) =>
        string.IsNullOrEmpty(id) ? null : Groups.FirstOrDefault(g => g.Id == id);

    // ---------- 入队 ----------

    /// <summary>入队。groupId 非空且存在则归入该分组，否则归入未分组。</summary>
    public void Enqueue(ClipboardItem item, string? groupId = null)
    {
        if (FindGroup(groupId) is { } g)
            g.Items.Add(item);
        else
            UngroupedItems.Add(item);
        OnChanged();
    }

    // ---------- 出队（范围 FIFO：活动分组非空时仅该分组，否则全局） ----------

    /// <summary>
    /// 查看下一条待粘贴项（不移除）。
    /// 范围由 activeGroupId 决定：
    /// - 非空且分组存在：仅在该分组内取队首（分组内 FIFO，按 Items 顺序）。
    /// - null 或分组不存在：按**界面展示顺序**取第一条（未分组 → 各分组，组内按入队顺序）。
    /// 设计意图：选中分组=粘贴范围隔离；未选中=保住"连续复制→连续粘贴"核心场景。
    ///
    /// 全局范围刻意与 <see cref="EnumerateIndexedItems"/>（列表左侧编号的分配顺序）保持一致：
    /// 编号顺序 = 出队顺序，用户不会再看到「编号是 2 的先被粘走」。
    /// 旧实现按跨集合 CreatedAt 最早出队，与展示顺序在多分组时会分叉，编号失去意义。
    /// 连续复制的内容总是落在同一个集合里（要么全在未分组，要么全在活动分组），
    /// 因此组内 FIFO 仍然完整保住"连续复制→连续粘贴"场景。
    ///
    /// 精确语义（不要过度承诺）：编号覆盖**全部**条目，而自动出队只消费其中的可出队项——
    /// 置顶项与置顶分组内的项不参与。因此「下一次 Ctrl+V 粘的是编号最小的可出队项」，
    /// 而不是「编号 1」。另外：选中某分组时只在组内出队，编号仍是全局的；
    /// 搜索过滤不改变编号，被过滤掉的项照样可能被粘走。
    /// </summary>
    public ClipboardItem? Peek(string? activeGroupId = null)
    {
        // 选中了某分组：只看这一组。分组内按 Items 顺序（入队顺序）出队。
        // 置顶分组不参与自动出队（组内项享有置顶语义，Ctrl+V 不消费）。
        if (FindGroup(activeGroupId) is { } g)
        {
            if (g.IsPinned) return null;
            return g.Items.Count > 0 ? g.Items[0] : null;
        }

        // 未选中分组：按展示顺序（未分组 → 各分组）取第一条；跳过置顶分组。
        if (UngroupedItems.Count > 0) return UngroupedItems[0];
        foreach (var grp in Groups)
        {
            if (grp.IsPinned) continue;
            if (grp.Items.Count > 0) return grp.Items[0];
        }
        return null;
    }

    /// <summary>出队下一条（Ctrl+V 自动粘贴消费）。范围语义同 <see cref="Peek"/>。</summary>
    public ClipboardItem? Dequeue(string? activeGroupId = null)
    {
        var item = Peek(activeGroupId);
        if (item == null) return null;
        RemoveNormal(item);
        return item;
    }

    // ---------- 移除 ----------

    /// <summary>移除指定普通项（点选粘贴 / Dequeue 共用）。跨所有集合查找移除。</summary>
    public bool RemoveNormal(ClipboardItem item)
    {
        int index = UngroupedItems.IndexOf(item);
        if (index >= 0)
        {
            UngroupedItems.RemoveAt(index);
            RecordRemoval(item, null, index, wasPinned: false);
            OnChanged();
            return true;
        }
        foreach (var g in Groups)
        {
            index = g.Items.IndexOf(item);
            if (index >= 0)
            {
                g.Items.RemoveAt(index);
                RecordRemoval(item, g, index, wasPinned: false);
                OnChanged();
                return true;
            }
        }
        return false;
    }

    // ---------- 撤销最近一次移除 ----------

    private sealed record RemovalRecord(ClipboardItem Item, ClipboardGroup? Group, int Index, bool WasPinned);

    private const int MaxRemovalRecords = 8;
    private readonly List<RemovalRecord> _recentRemovals = new(MaxRemovalRecords);

    private void RecordRemoval(ClipboardItem item, ClipboardGroup? group, int index, bool wasPinned)
    {
        _recentRemovals.Add(new RemovalRecord(item, group, index, wasPinned));
        if (_recentRemovals.Count > MaxRemovalRecords)
            _recentRemovals.RemoveRange(0, _recentRemovals.Count - MaxRemovalRecords);
    }

    /// <summary>是否存在可撤销的移除记录（供 UI 撤销按钮可用性绑定）。</summary>
    public bool CanUndo => _recentRemovals.Count > 0;

    /// <summary>清空撤销栈：批量清空/删除分组后，不允许 Ctrl+Z 把无关旧项倒灌回队列。</summary>
    private void ClearRemovalHistory() => _recentRemovals.Clear();

    /// <summary>
    /// 撤销最近一次移除（粘贴出队或删除），恢复到原集合的原索引位置。
    /// 分组已不存在时回退到未分组。返回被恢复的项；无记录或项已存在时返回 null。
    /// </summary>
    public ClipboardItem? UndoLastRemoval()
    {
        if (_recentRemovals.Count == 0) return null;

        var record = _recentRemovals[^1];
        _recentRemovals.RemoveAt(_recentRemovals.Count - 1);

        // 已被重新加入则视为无需撤销，避免重复插入
        if (PinnedItems.Contains(record.Item)
            || UngroupedItems.Contains(record.Item)
            || Groups.Any(g => g.Items.Contains(record.Item)))
            return null;

        if (record.WasPinned)
        {
            int pinnedIndex = Math.Clamp(record.Index, 0, PinnedItems.Count);
            record.Item.IsPinned = true;
            PinnedItems.Insert(pinnedIndex, record.Item);
        }
        else if (record.Group != null && Groups.Contains(record.Group))
        {
            int index = Math.Clamp(record.Index, 0, record.Group.Items.Count);
            record.Group.Items.Insert(index, record.Item);
        }
        else
        {
            int index = Math.Clamp(record.Index, 0, UngroupedItems.Count);
            UngroupedItems.Insert(index, record.Item);
        }

        OnChanged();
        return record.Item;
    }

    /// <summary>
    /// 按界面展示顺序枚举条目：置顶 → 未分组 → 各分组（分组顺序）。
    /// 用于给列表左侧分配连续编号，不随搜索过滤或分组折叠变化。
    /// </summary>
    public IEnumerable<ClipboardItem> EnumerateIndexedItems()
    {
        foreach (var item in PinnedItems) yield return item;
        foreach (var item in UngroupedItems) yield return item;
        foreach (var g in Groups)
            foreach (var item in g.Items)
                yield return item;
    }

    /// <summary>
    /// 把一条文本按行拆分为多条，按原位置插入（保留来源应用与创建时间）。
    /// 拆分属于批量变更，会清空撤销栈，避免撤销后状态不一致。
    /// </summary>
    public bool SplitIntoLines(TextClipboardItem item, IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return false;

        ClipboardGroup? group = null;
        int index = UngroupedItems.IndexOf(item);
        if (index < 0)
        {
            foreach (var g in Groups)
            {
                index = g.Items.IndexOf(item);
                if (index >= 0)
                {
                    group = g;
                    break;
                }
            }
        }
        if (index < 0) return false;

        var target = group?.Items ?? UngroupedItems;
        target.RemoveAt(index);
        for (int i = 0; i < lines.Count; i++)
        {
            target.Insert(index + i,
                new TextClipboardItem(lines[i], item.SourceApp, item.CreatedAt));
        }

        ClearRemovalHistory();
        OnChanged();
        return true;
    }

    /// <summary>查询项当前所属分组 Id（null=未分组或不属于任何集合）。</summary>
    public string? GetGroupIdOf(ClipboardItem item)
    {
        if (UngroupedItems.Contains(item)) return null;
        foreach (var g in Groups)
            if (g.Items.Contains(item)) return g.Id;
        return null;
    }

    /// <summary>
    /// 移动普通项到目标分组。跨集合查找源位置移除，再加到目标集合末尾。
    /// targetGroupId=null 移到未分组；指向不存在的分组则视为未分组。
    /// </summary>
    public void MoveItem(ClipboardItem item, string? targetGroupId)
    {
        bool removed = UngroupedItems.Remove(item);
        if (!removed)
        {
            foreach (var g in Groups)
            {
                if (g.Items.Remove(item)) { removed = true; break; }
            }
        }
        if (!removed) return; // 项不在任何普通集合（可能已置顶或已删除）

        if (FindGroup(targetGroupId) is { } tg)
            tg.Items.Add(item);
        else
            UngroupedItems.Add(item);
        OnChanged();
    }

    // ---------- 置顶 / 取消置顶 ----------

    /// <summary>
    /// 从持久化存储加载置顶项（应用启动时调用）。
    /// 直接加到 PinnedItems 末尾，不触发 OnChanged（启动阶段 UI 尚未就绪）。
    /// </summary>
    public void LoadPinned(IEnumerable<ClipboardItem> pinnedItems)
    {
        foreach (var item in pinnedItems)
        {
            if (item.IsPinned && !PinnedItems.Contains(item))
                PinnedItems.Add(item);
        }
    }

    /// <summary>从持久化存储加载分组列表（应用启动时调用）。不触发 OnChanged（启动阶段 UI 尚未就绪）。</summary>
    public void LoadGroups(IEnumerable<ClipboardGroup> groups)
    {
        foreach (var g in groups)
        {
            if (!Groups.Contains(g))
                Groups.Add(g);
        }
    }

    /// <summary>置顶：从普通队列（未分组或某分组）移到置顶集合。</summary>
    public void Pin(ClipboardItem item)
    {
        if (item.IsPinned) return;
        if (RemoveNormalInternal(item))
        {
            item.IsPinned = true;
            PinnedItems.Add(item);
            OnChanged();
        }
    }

    /// <summary>取消置顶：回到活动分组（或未分组）末尾。</summary>
    public void Unpin(ClipboardItem item, string? activeGroupId = null)
    {
        if (!item.IsPinned) return;
        if (PinnedItems.Remove(item))
        {
            item.IsPinned = false;
            if (FindGroup(activeGroupId) is { } g)
                g.Items.Add(item);
            else
                UngroupedItems.Add(item);
            OnChanged();
        }
    }

    public void RemovePinned(ClipboardItem item)
    {
        int index = PinnedItems.IndexOf(item);
        if (index < 0) return;
        PinnedItems.RemoveAt(index);
        // 置顶项删除也可撤销：记录 WasPinned，撤销时插回置顶集合
        RecordRemoval(item, null, index, wasPinned: true);
        OnChanged();
    }

    // ---------- 清空 ----------

    public void ClearNormal()
    {
        bool changed = UngroupedItems.Count > 0;
        UngroupedItems.Clear();
        foreach (var g in Groups)
        {
            if (g.IsPinned) continue; // 置顶分组不被清空
            if (g.Items.Count > 0) changed = true;
            g.Items.Clear();
        }
        // 批量清空后不再允许撤销更早的单条移除，避免把无关内容倒灌回来
        ClearRemovalHistory();
        if (changed) OnChanged();
    }

    public void ClearAll()
    {
        UngroupedItems.Clear();
        foreach (var g in Groups) g.Items.Clear();
        PinnedItems.Clear();
        ClearRemovalHistory();
        OnChanged();
    }

    // ---------- 分组 CRUD ----------

    public ClipboardGroup AddGroup(string name)
    {
        var g = new ClipboardGroup(name);
        Groups.Add(g);
        OnChanged();
        return g;
    }

    public void RenameGroup(ClipboardGroup g, string newName)
    {
        if (!Groups.Contains(g)) return;
        g.Name = newName ?? g.Name;
        // 必须触发 Changed：否则顶部标签栏标题不刷新，且 App 的指纹持久化
        // （BuildGroupsFingerprint 含 Group.Name）不会感知变化，改名延迟落盘
        OnChanged();
    }

    /// <summary>删除分组。moveItemsToUngrouped=true 时组内项移至未分组，否则连同删除。</summary>
    public void RemoveGroup(ClipboardGroup g, bool moveItemsToUngrouped = true)
    {
        if (!Groups.Contains(g)) return;
        if (moveItemsToUngrouped)
        {
            foreach (var it in g.Items)
                UngroupedItems.Add(it);
        }
        g.Items.Clear();
        Groups.Remove(g);
        ClearRemovalHistory();
        OnChanged();
    }

    public void ClearGroup(ClipboardGroup g)
    {
        if (!Groups.Contains(g)) return;
        g.Items.Clear();
        ClearRemovalHistory();
        OnChanged();
    }

    // ---------- 分组置顶 / 取消置顶 ----------

    /// <summary>
    /// 置顶分组：标记 IsPinned=true，记录 PinnedAt，移到 Groups 中所有已置顶分组之后、普通分组之前。
    /// 组内项享有置顶语义（双击粘贴并保留、不参与自动出队、跨会话保留），但仍归属本分组。
    /// </summary>
    public void PinGroup(ClipboardGroup g)
    {
        if (!Groups.Contains(g) || g.IsPinned) return;
        g.IsPinned = true;
        g.PinnedAt = DateTime.Now;
        // 移到所有已置顶分组之后、普通分组之前（即置顶分组的末尾位置）
        // 注意：此时 g.IsPinned 已为 true，CountPinnedGroups 包含 g 自身
        int targetIdx = CountPinnedGroups() - 1;
        int curIdx = Groups.IndexOf(g);
        if (curIdx != targetIdx)
            Groups.Move(curIdx, targetIdx);
        OnChanged();
    }

    /// <summary>取消置顶分组：标记 IsPinned=false，移到所有置顶分组之后（普通分组的开头）。</summary>
    public void UnpinGroup(ClipboardGroup g)
    {
        if (!Groups.Contains(g) || !g.IsPinned) return;
        g.IsPinned = false;
        g.PinnedAt = null;
        // 移到所有置顶分组之后（此时 g.IsPinned 已为 false，CountPinnedGroups 不含 g）
        int targetIdx = CountPinnedGroups();
        int curIdx = Groups.IndexOf(g);
        if (curIdx != targetIdx)
            Groups.Move(curIdx, targetIdx);
        OnChanged();
    }

    /// <summary>统计当前置顶分组数量。</summary>
    private int CountPinnedGroups()
    {
        int n = 0;
        foreach (var g in Groups)
            if (g.IsPinned) n++;
        return n;
    }

    /// <summary>
    /// 拖拽重排分组标签：把 source 分组移动到 target 分组之前/之后。
    /// 约束（与用户约定一致）：置顶分组固定在普通分组之前且不可移动，
    /// 因此仅普通分组可移动，目标索引收敛到普通分组区间 [置顶分组数, 总数-1]。
    /// 顺序变化经 Changed 事件即时持久化（分组指纹包含顺序）。
    /// </summary>
    public void MoveGroup(ClipboardGroup source, ClipboardGroup target, bool beforeTarget)
    {
        if (source == null || target == null) return;
        if (source.IsPinned || target.IsPinned) return;
        if (ReferenceEquals(source, target)) return;
        if (!Groups.Contains(source) || !Groups.Contains(target)) return;

        int sourceIndex = Groups.IndexOf(source);
        int targetIndex = Groups.IndexOf(target);

        // Move 先移除再插入：目标在源之后时，插入位相应前移/后移一位
        int newIndex = beforeTarget
            ? (sourceIndex < targetIndex ? targetIndex - 1 : targetIndex)
            : (sourceIndex < targetIndex ? targetIndex : targetIndex + 1);

        newIndex = Math.Clamp(newIndex, CountPinnedGroups(), Groups.Count - 1);
        if (newIndex == sourceIndex) return;

        Groups.Move(sourceIndex, newIndex);
        OnChanged();
    }

    // ---------- 内部：跨集合移除不触发 OnChanged（供 Pin 复用） ----------

    private bool RemoveNormalInternal(ClipboardItem item)
    {
        if (UngroupedItems.Remove(item)) return true;
        foreach (var g in Groups)
            if (g.Items.Remove(item)) return true;
        return false;
    }
}
