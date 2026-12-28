using System.Collections.ObjectModel;

namespace MultiCopy.Models;

/// <summary>
/// 剪贴板队列。支持内容分组（QQ 风格）：
/// - UngroupedItems：未分组普通项（默认状态全部落此，UI 扁平渲染）。
/// - Groups：用户创建的分组列表，每个分组含自己的 Items。
/// - PinnedItems：全局置顶集合（不归属任何分组，不参与自动出队）。
/// 置顶有两种落点，语义一致（不参与自动出队、双击粘贴后保留、跨会话保留）：
/// - 未分组的项置顶 → 移入 PinnedItems；
/// - 分组内的项置顶 → **留在原分组**（IsPinned=true，排到组首），不从分组移走——
///   用户在分组里置顶的内容，在本组标签里仍要能看到；它同时出现在「全部」的置顶区
///   （见 <see cref="EnumeratePinnedItems"/>）。
/// 不变量：IsPinned=true 的项只存在于 PinnedItems 或分组的 Items 中，UngroupedItems 里不会有；
/// 普通分组里置顶项恒排在组首（连续的置顶块）。置顶分组里的项靠分组自身的 IsPinned 表达
/// 整组置顶，个别项也可以再带 IsPinned（先单项置顶、后整组置顶）。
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

    /// <summary>全局置顶集合（不参与自动出队，双击粘贴后保留）。不归属任何分组；分组内置顶的项不在此列。</summary>
    public ObservableCollection<ClipboardItem> PinnedItems { get; } = new();

    public bool HasNormal => UngroupedItems.Count > 0 || AnyGroupHasItems();

    public bool HasUngrouped => UngroupedItems.Count > 0;

    public bool IsEmpty => !HasNormal && PinnedItems.Count == 0;

    /// <summary>普通项数量（不含全局置顶、组内置顶与置顶分组内的项，用于容量上限检查）。</summary>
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

    /// <summary>非置顶分组内的未置顶项数总和（置顶分组内的项与组内置顶项都不占用容量上限）。</summary>
    private int SumNonPinnedGroupItems()
    {
        int sum = 0;
        foreach (var g in Groups)
        {
            if (g.IsPinned) continue;
            foreach (var it in g.Items)
                if (!it.IsPinned) sum++;
        }
        return sum;
    }

    /// <summary>
    /// 所有在内存中的图片的像素字节总量（全局置顶 + 组内置顶 + 未分组 + 各分组）。
    /// 图片以全尺寸像素常驻内存，采集前的内存预算按它判断（见 AppState.MaxImageMemoryBytes）。
    /// </summary>
    public long ImagePixelBytes()
    {
        long sum = 0;
        foreach (var item in EnumerateIndexedItems()) // 恰好枚举每个条目一次
            if (item is ImageClipboardItem img) sum += img.PixelBytes;
        return sum;
    }

    /// <summary>查找分组。</summary>
    public ClipboardGroup? FindGroup(string? id) =>
        string.IsNullOrEmpty(id) ? null : Groups.FirstOrDefault(g => g.Id == id);

    /// <summary>条目是否仍在队列的任一集合中（全局置顶 / 未分组 / 各分组）。</summary>
    private bool ContainsItem(ClipboardItem item)
        => PinnedItems.Contains(item)
           || UngroupedItems.Contains(item)
           || Groups.Any(g => g.Items.Contains(item));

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
    /// 全局置顶项、组内置顶项与置顶分组内的项不参与。因此「下一次 Ctrl+V 粘的是编号最小的可出队项」，
    /// 而不是「编号 1」。另外：选中某分组时只在组内出队，编号仍是全局的；
    /// 搜索过滤不改变编号，被过滤掉的项照样可能被粘走。
    /// </summary>
    public ClipboardItem? Peek(string? activeGroupId = null)
    {
        // 选中了某分组：只看这一组。分组内按 Items 顺序（入队顺序）出队。
        // 置顶分组不参与自动出队（组内项享有置顶语义，Ctrl+V 不消费）；组内置顶项同样跳过。
        if (FindGroup(activeGroupId) is { } g)
        {
            if (g.IsPinned) return null;
            return FirstUnpinned(g.Items);
        }

        // 未选中分组：按展示顺序（未分组 → 各分组）取第一条；跳过置顶分组。
        // UngroupedItems 里不会有置顶项（见类注释的不变量），直接取队首。
        if (UngroupedItems.Count > 0) return UngroupedItems[0];
        foreach (var grp in Groups)
        {
            if (grp.IsPinned) continue;
            if (FirstUnpinned(grp.Items) is { } next) return next;
        }
        return null;
    }

    /// <summary>分组内第一条未置顶的项（组内置顶项排在组首、不参与出队）；组内只剩置顶项时为 null。</summary>
    private static ClipboardItem? FirstUnpinned(ObservableCollection<ClipboardItem> items)
    {
        foreach (var item in items)
            if (!item.IsPinned) return item;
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
        // 置顶项（含组内置顶）不从这里移除：它们留在原集合里，只能经 RemovePinned 删除
        if (item.IsPinned) return false;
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
        if (ContainsItem(record.Item))
            return null;

        // 原分组还在：回原分组，并恢复删除时的置顶状态（组内置顶项插回分组、仍是组内置顶）
        if (record.Group != null && Groups.Contains(record.Group))
        {
            var items = record.Group.Items;
            // 置顶项恒排在组首。删除之后组内可能又置顶 / 取消置顶过，原下标未必还落在对应的区段里：
            // 置顶项只能插回置顶块内，普通项只能插回置顶块之后，否则置顶块会被从中间劈开。
            int blockEnd = 0;
            while (blockEnd < items.Count && items[blockEnd].IsPinned) blockEnd++;
            int index = Math.Clamp(record.Index, 0, items.Count);
            index = record.WasPinned ? Math.Min(index, blockEnd) : Math.Max(index, blockEnd);
            record.Item.IsPinned = record.WasPinned;
            items.Insert(index, record.Item);
        }
        else if (record.WasPinned)
        {
            // 全局置顶项；或原分组已不在了的组内置顶项——置顶状态不能丢，落到全局置顶集合
            int pinnedIndex = Math.Clamp(record.Index, 0, PinnedItems.Count);
            record.Item.IsPinned = true;
            PinnedItems.Insert(pinnedIndex, record.Item);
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
    /// 按界面展示顺序枚举条目：置顶（全局 → 组内）→ 未分组 → 各分组的未置顶项（分组顺序）。
    /// 与「全部」视图的行顺序一致（组内置顶项已计入置顶区，不再出现在分组段里）。
    /// 用于给列表左侧分配连续编号，不随搜索过滤或分组折叠变化。
    /// </summary>
    public IEnumerable<ClipboardItem> EnumerateIndexedItems()
    {
        foreach (var item in EnumeratePinnedItems()) yield return item;
        foreach (var item in UngroupedItems) yield return item;
        foreach (var g in Groups)
            foreach (var item in g.Items)
                if (!item.IsPinned) yield return item;
    }

    /// <summary>
    /// 按展示顺序枚举全部置顶项：全局置顶 → 组内置顶（按分组顺序，组内按自身顺序）。
    /// 「全部」的置顶区与列表编号共用这一顺序，保证两处一致。
    /// </summary>
    public IEnumerable<ClipboardItem> EnumeratePinnedItems()
    {
        foreach (var item in PinnedItems) yield return item;
        foreach (var g in Groups)
            foreach (var item in g.Items)
                if (item.IsPinned) yield return item;
    }

    /// <summary>
    /// 把一条文本按行拆分为多条，按原位置插入（保留来源应用与创建时间）。
    /// 拆分属于批量变更，会清空撤销栈，避免撤销后状态不一致。
    /// </summary>
    public bool SplitIntoLines(TextClipboardItem item, IReadOnlyList<string> lines)
    {
        // 置顶项不拆分（含组内置顶）：拆分会用未置顶的新项替换原项，置顶状态会静默丢失
        if (lines.Count == 0 || item.IsPinned) return false;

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

    // ---------- 原地编辑 ----------

    /// <summary>
    /// 原地修改文本条目的内容：位置、置顶状态、分组归属、创建时间与 Id 全部保留。
    /// "复制 → 发现不合适 → 改一下 → 再粘"是最自然的用法，改完仍排在原位（队列粘贴模式下
    /// 下一次 Ctrl+V 粘的就是改好的这条）。若换成"删旧插新"，位置与状态都得小心翼翼地复制，
    /// 置顶 / 分组里的项还会牵动持久化。条目不在队列中或内容未变时不做事，返回 false。
    /// </summary>
    public bool EditText(TextClipboardItem item, string? newText)
    {
        if (newText == null || newText == item.Text) return false;
        if (!ContainsItem(item)) return false;
        item.Text = newText;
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
        // 置顶项不移动（含组内置顶）：否则带着 IsPinned 落到别的集合末尾，破坏"置顶项排在置顶区/组首"的不变量
        if (item.IsPinned) return;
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

    /// <summary>
    /// 批量移动普通项到目标分组（targetGroupId=null 或分组不存在时移到未分组，与 MoveItem 一致）。
    /// 规则：跳过置顶项与置顶分组内项；已在目标集合中的项原地不动（不重排、不计入移动数）；
    /// 其余项按界面展示顺序（编号顺序）依次追加到目标集合末尾，保持相对顺序。
    /// 整批只做一次移除与一次添加，最后只触发一次 Changed（合并 UI 重建与落盘）。
    /// 与单项移动一样不写入撤销栈。返回实际移动的条目数。
    /// </summary>
    public int MoveItems(IEnumerable<ClipboardItem> items, string? targetGroupId)
    {
        var wanted = new HashSet<ClipboardItem>(items);
        if (wanted.Count == 0) return 0;

        var targetGroup = FindGroup(targetGroupId);
        // 不接收移入置顶分组的目标：置顶分组里的普通项不参与出队且移不出来，移进去会“卡住”
        if (targetGroup is { IsPinned: true }) return 0;
        var targetItems = targetGroup?.Items ?? UngroupedItems;

        var movable = new List<ClipboardItem>();
        foreach (var it in EnumerateIndexedItems())
        {
            if (!wanted.Contains(it) || it.IsPinned || IsInPinnedGroup(it)) continue;
            if (targetItems.Contains(it)) continue; // 已在目标位置，避免无谓地挪到末尾
            movable.Add(it);
        }
        if (movable.Count == 0) return 0;

        foreach (var it in movable)
        {
            if (!UngroupedItems.Remove(it))
            {
                foreach (var g in Groups)
                    if (g.Items.Remove(it)) break;
            }
            targetItems.Add(it);
        }

        OnChanged();
        return movable.Count;
    }

    /// <summary>条目是否位于某个置顶分组内（置顶分组内的项不参与普通项移动）。</summary>
    private bool IsInPinnedGroup(ClipboardItem item)
    {
        foreach (var g in Groups)
            if (g.IsPinned && g.Items.Contains(item)) return true;
        return false;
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
            if (Groups.Contains(g)) continue;
            MovePinnedToTop(g);
            Groups.Add(g);
        }
    }

    /// <summary>
    /// 把组内置顶项稳定地移到组首。正常保存的文件本就是"置顶在前"的顺序，这里只是兜底：
    /// 文件被手工改过顺序、或旧版程序改写过 groups.json 之后，置顶块仍必须出现在组的顶部。
    /// </summary>
    private static void MovePinnedToTop(ClipboardGroup g)
    {
        int insertAt = 0;
        for (int i = 0; i < g.Items.Count; i++)
        {
            if (!g.Items[i].IsPinned) continue;
            if (i != insertAt) g.Items.Move(i, insertAt);
            insertAt++;
        }
    }

    /// <summary>
    /// 置顶。落点取决于条目当前在哪：
    /// - 分组内：原地置顶——条目留在本组，排到组首置顶块的末尾，不从分组移走；
    /// - 未分组：移入全局置顶集合（未分组队列不落盘，置顶项要有自己的持久化归属）。
    /// 置顶分组里的项已享有整组置顶语义，不做事。
    /// </summary>
    public void Pin(ClipboardItem item)
    {
        if (item.IsPinned) return;

        foreach (var g in Groups)
        {
            int index = g.Items.IndexOf(item);
            if (index < 0) continue;
            if (g.IsPinned) return;

            // 插入点 = 该项之前的置顶块末尾（置顶项恒排在组首，这里数到第一个未置顶项为止）。
            // 先定位再改标记：标记一改，项自身就会被认为是置顶块的一部分，位置会算错一位。
            int insertAt = 0;
            while (insertAt < index && g.Items[insertAt].IsPinned) insertAt++;
            item.IsPinned = true;
            if (insertAt != index) g.Items.Move(index, insertAt);
            OnChanged();
            return;
        }

        if (RemoveNormalInternal(item))
        {
            item.IsPinned = true;
            PinnedItems.Add(item);
            OnChanged();
        }
    }

    /// <summary>
    /// 取消置顶。落点与 <see cref="Pin"/> 对称：
    /// - 组内置顶项：留在原分组，回到组内普通项末尾。刻意不跟随 activeGroupId——
    ///   用户可能在「全部」的置顶区里取消一个属于别组的项，它应当回到自己原来的分组；
    /// - 全局置顶项：回到活动分组（或未分组）末尾。
    /// </summary>
    public void Unpin(ClipboardItem item, string? activeGroupId = null)
    {
        if (!item.IsPinned) return;

        foreach (var g in Groups)
        {
            if (!g.Items.Remove(item)) continue;
            item.IsPinned = false;
            // 回到组内普通项末尾。已整组置顶的分组里也照样挪：组内始终保持"置顶项在前"的布局，
            // 之后取消整组置顶时置顶块才仍然在组首
            g.Items.Add(item);
            OnChanged();
            return;
        }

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

    /// <summary>删除置顶项（全局或组内置顶）。撤销时插回原集合原位置，并保持置顶。</summary>
    public void RemovePinned(ClipboardItem item)
    {
        int index = PinnedItems.IndexOf(item);
        if (index >= 0)
        {
            PinnedItems.RemoveAt(index);
            // 置顶项删除也可撤销：记录 WasPinned，撤销时插回置顶集合
            RecordRemoval(item, null, index, wasPinned: true);
            OnChanged();
            return;
        }

        // 组内置顶项：从所在分组移除。只认 IsPinned 的项，普通项走 RemoveNormal
        foreach (var g in Groups)
        {
            index = g.Items.IndexOf(item);
            if (index < 0 || !item.IsPinned) continue;
            g.Items.RemoveAt(index);
            RecordRemoval(item, g, index, wasPinned: true);
            OnChanged();
            return;
        }
    }

    // ---------- 清空 ----------

    /// <summary>清空普通队列：未分组与各非置顶分组的未置顶项。全局置顶项、组内置顶项与置顶分组保留。</summary>
    public void ClearNormal()
    {
        bool changed = UngroupedItems.Count > 0;
        UngroupedItems.Clear();
        foreach (var g in Groups)
        {
            if (g.IsPinned) continue; // 置顶分组不被清空
            // 组内置顶项与全局置顶项一样保留：清的是"普通队列"，置顶的东西用户明确要常驻
            for (int i = g.Items.Count - 1; i >= 0; i--)
            {
                if (g.Items[i].IsPinned) continue;
                g.Items.RemoveAt(i);
                changed = true;
            }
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

    /// <summary>删除分组。moveItemsToUngrouped=true 时组内项保留（普通项移至未分组，组内置顶项移至全局置顶），否则连同删除。</summary>
    public void RemoveGroup(ClipboardGroup g, bool moveItemsToUngrouped = true)
    {
        if (!Groups.Contains(g)) return;
        if (moveItemsToUngrouped)
        {
            foreach (var it in g.Items)
            {
                // 组内置顶项不能变成"未分组却带置顶标记"的非法状态（未分组区不放置顶项）：
                // 分组没了，它改落到全局置顶集合，置顶状态与"不会被删除"的承诺都保住
                if (it.IsPinned) PinnedItems.Add(it);
                else UngroupedItems.Add(it);
            }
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
        // 从"整组置顶"变回普通分组：组内单项置顶的项必须回到组首（兜底，正常布局本就如此）
        MovePinnedToTop(g);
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
