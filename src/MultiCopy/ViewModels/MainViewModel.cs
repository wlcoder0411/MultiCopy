using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MultiCopy.Infrastructure;
using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.State;
using MultiCopy.Views;

namespace MultiCopy.ViewModels;

/// <summary>
/// 主窗口视图模型。维护单一的扁平显示行集合（<see cref="Rows"/>），
/// 由视图用一个 ListBox 统一渲染；选择、粘贴、分组操作都作用在行上。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ClipboardQueue _queue;
    private readonly PasteExecutor _pasteExecutor;
    private readonly AppState _state = AppState.Instance;

    /// <summary>未分组普通项（默认状态全部落此）。</summary>
    public ObservableCollection<ClipboardItem> UngroupedItems => _queue.UngroupedItems;

    /// <summary>用户创建的分组列表。</summary>
    public ObservableCollection<ClipboardGroup> Groups => _queue.Groups;

    public ObservableCollection<ClipboardItem> PinnedItems => _queue.PinnedItems;

    /// <summary>扁平显示行：区域标题行 + 内容行，直接绑定到 ListBox。整批替换只发一次 Reset。</summary>
    public RangeObservableCollection<ClipboardListEntry> Rows { get; } = new();

    /// <summary>顶部标签栏（全部 + 各分组）。复用标签实例，引用序列未变时不发集合通知。</summary>
    public RangeObservableCollection<ClipboardTab> Tabs { get; } = new();

    /// <summary>当前选中的标签。仅由 SelectTab（用户点击）与 RebuildTabs（重建恢复）设置。</summary>
    [ObservableProperty]
    private ClipboardTab? _selectedTab;

    /// <summary>空状态主文案（随当前标签类型变化）。</summary>
    [ObservableProperty]
    private string _emptyStateText = "暂无复制内容";

    /// <summary>空状态副文案（操作指引，随标签类型变化）。</summary>
    [ObservableProperty]
    private string _emptyStateHint = "在任意应用按 Ctrl+C 即可收集到这里";

    [ObservableProperty]
    private bool _modeOn;

    /// <summary>剪贴板监控开关（双向同步 AppState.IsMonitoring）。</summary>
    [ObservableProperty]
    private bool _isMonitoring;

    /// <summary>是否为亮色主题（用于主题切换菜单的动态文案）。</summary>
    public bool IsLightTheme => ThemeService.CurrentTheme == AppTheme.Light;

    /// <summary>全部为空（用于空状态提示）。</summary>
    [ObservableProperty]
    private bool _allEmpty = true;

    /// <summary>是否显示空状态覆盖层（空队列或搜索无结果；仅剩空分组标题时不覆盖）。</summary>
    [ObservableProperty]
    private bool _showEmptyState;

    /// <summary>搜索无结果（关键字非空且没有任何内容行）。</summary>
    [ObservableProperty]
    private bool _searchNoResult;

    /// <summary>搜索关键字（双向绑定搜索框，UpdateSourceTrigger=PropertyChanged）。</summary>
    [ObservableProperty]
    private string? _searchText;

    /// <summary>当前选中的列表行（可能为标题行；粘贴操作只认内容行）。</summary>
    [ObservableProperty]
    private ClipboardListEntry? _selectedEntry;

    /// <summary>相对时间刷新定时器（30 秒）。</summary>
    private readonly DispatcherTimer _relativeTimeTimer;

    /// <summary>容量指示文本（如 "18/30"，分母为可配置的队列容量上限）。</summary>
    [ObservableProperty]
    private string _capacityText = $"0/{AppState.DefaultMaxQueueItems}";

    /// <summary>粘贴附加内容徽标文本（如 "前缀·序号·后缀"；空=未启用任何附加内容）。</summary>
    [ObservableProperty]
    private string _pasteBadgeText = string.Empty;

    /// <summary>粘贴附加内容徽标是否可见（任一附加内容启用）。</summary>
    [ObservableProperty]
    private bool _hasPasteBadge;

    /// <summary>容量是否已达上限（用于警示色）。</summary>
    [ObservableProperty]
    private bool _isCapacityWarning;

    /// <summary>是否存在可撤销的上一步操作（控制撤销按钮可用性）。</summary>
    [ObservableProperty]
    private bool _canUndo;

    /// <summary>是否显示首次使用引导。</summary>
    [ObservableProperty]
    private bool _showOnboarding;

    /// <summary>是否处于多选批量移动模式（模式下左键单击只勾选不粘贴，禁用拖拽导出与悬停预览）。</summary>
    [ObservableProperty]
    private bool _isMultiSelectMode;

    /// <summary>顶部动态操作提示（单行显示，完整说明见帮助对话框）。</summary>
    [ObservableProperty]
    private string _operationHint = IdleOperationHint;

    // 顶部提示为单行（超出省略），保留最常用 + 最不易发现的操作；完整快捷键见帮助对话框。
    private const string IdleOperationHint =
        "↑↓ 选择 · Enter 粘贴 · 空格预览 · Ctrl+Z 撤销";

    private const string ModeOnOperationHint =
        "Ctrl+V 按序出队 · ↑↓ 选择 · Enter 粘贴 · 空格预览";

    private const string UndoOperationHint =
        "可撤销上一步 · Ctrl+Z 撤销 · 空格预览";

    private const string EmptyOperationHint =
        "Ctrl+C 收集内容 · Alt+Z 调出 · 悬停图片可预览大图 · 点击查看说明";

    /// <summary>
    /// 灯泡浮层的常驻功能提示：动态状态行之外，补齐不易发现的全局快捷键、
    /// 鼠标操作与标签栏语义。完整列表仍以 HelpDialog 为准。
    /// </summary>
    public string FeatureHint { get; } =
        "• Alt+S 片段速取 · 悬停图片预览 · 单击粘贴 / 双击置顶保留\n" +

        "• 队列粘贴开启后 Ctrl+V 按序出队；MC 前台时 Ctrl+V 收编剪贴板\n" +
        "• 软件未运行时的复制：前台 Ctrl+V 或点工具栏收编按钮进队列\n" +
        "• 右键条目：编辑 / 置顶 / 移动到分组 / 按行拆分 / 存入片段库\n" +
        "• 点击分组标签 = 新复制归入该组 · 拖动标签排序 · 右键管理\n" +
        "• 拖动条目导出 · Del 删除 · Esc 清空搜索 / 隐藏窗口";

    /// <summary>当前是否在搜索状态（SearchText 非空白）。</summary>
    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>当前活动分组 Id（null=未分组/默认）。双向同步 AppState。</summary>
    public string? ActiveGroupId
    {
        get => _state.ActiveGroupId;
        set => _state.ActiveGroupId = value;
    }

    public MainViewModel(ClipboardQueue queue, PasteExecutor pasteExecutor, SnippetLibrary snippets)
    {
        _queue = queue;
        _pasteExecutor = pasteExecutor;
        _snippets = snippets;

        _modeOn = _state.ModeOn;
        _state.ModeChanged += OnAppStateModeChanged;
        _isMonitoring = _state.IsMonitoring;
        _state.MonitoringChanged += OnAppStateMonitoringChanged;
        _state.QueueCapacityChanged += OnQueueCapacityChanged;
        _state.PasteSettingsChanged += OnPasteSettingsChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        _queue.Changed += OnQueueChanged;
        RefreshPasteBadge();

        // 相对时间每 30 秒刷新一次：刚复制不显示时间，满 1 分钟后显示「N 分钟前」等近似实时时间
        _relativeTimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _relativeTimeTimer.Tick += (_, _) => UpdateRelativeTimes();
        _relativeTimeTimer.Start();

        RefreshAll(advanceIfMissing: false);
    }

    private void OnAppStateModeChanged(object? sender, bool modeOn) => ModeOn = modeOn;

    private void OnAppStateMonitoringChanged(object? sender, bool value) => IsMonitoring = value;

    /// <summary>队列容量上限变化时仅刷新容量指示（避免整表重建）。</summary>
    private void OnQueueCapacityChanged(object? sender, EventArgs e) => RefreshCapacity();

    /// <summary>粘贴前后缀/序号设置变化时刷新附加内容徽标。</summary>
    private void OnPasteSettingsChanged(object? sender, EventArgs e) => RefreshPasteBadge();

    /// <summary>刷新粘贴附加内容徽标：前缀/序号/后缀任一启用时在搜索框右侧显示，点击直达设置。</summary>
    private void RefreshPasteBadge()
    {
        var parts = new List<string>(3);
        if (_state.IsPastePrefixEnabled) parts.Add("前缀");
        // 序号仅在前缀启用时实际生效（BuildPasteText 规则），保持徽标与真实行为一致
        if (_state.IsPastePrefixEnabled && _state.IsPrefixSequenceEnabled) parts.Add("序号");
        if (_state.IsPasteSuffixEnabled) parts.Add("后缀");
        PasteBadgeText = string.Join("·", parts);
        HasPasteBadge = parts.Count > 0;
    }

    // ---------- 片段库 ----------
    private readonly SnippetLibrary _snippets;

    /// <summary>把队列/置顶中的文本条目存入片段库（条目右键菜单入口）。</summary>
    [RelayCommand]
    private void SaveToSnippets(ClipboardItem? item)
    {
        if (item is not TextClipboardItem text || string.IsNullOrEmpty(text.Text)) return;
        var result = SnippetEditDialog.Show(Application.Current.MainWindow, "存入片段库",
            content: text.Text);
        if (result == null) return;
        _snippets.Add(result.Name, result.Content, result.IsSecret);
    }

    /// <summary>刷新顶部容量指示 n/N（N 为可配置的队列容量上限）。</summary>
    private void RefreshCapacity()
    {
        int normalCount = _queue.NormalCount;
        CapacityText = $"{normalCount}/{_state.MaxQueueItems}";
        IsCapacityWarning = normalCount >= _state.MaxQueueItems;
    }

    /// <summary>主题变化时刷新溢出菜单中主题项的可视性。</summary>
    private void OnThemeChanged(object? sender, EventArgs e)
        => OnPropertyChanged(nameof(IsLightTheme));

    [RelayCommand]
    private void ToggleTheme()
    {
        ThemeService.Toggle();
        // 主题属于用户偏好，切换即持久化，避免每次启动回到暗色
        SettingsStorageService.Update(s => s.Theme = ThemeService.CurrentTheme);
    }

    // ObservableProperty 生成的 ModeOn setter 变化时同步回 AppState，并刷新提示文案
    partial void OnModeOnChanged(bool value)
    {
        _state.ModeOn = value;
        UpdateOperationHint();
    }

    // ObservableProperty 生成的 IsMonitoring setter 变化时同步回 AppState
    partial void OnIsMonitoringChanged(bool value) => _state.IsMonitoring = value;

    private void OnQueueChanged(object? sender, EventArgs e)
    {
        // 外部变更（新入队置顶、删组改置顶状态等）可能让已勾选条目不再满足普通项条件，先剪掉再刷新计数
        foreach (var item in _queue.EnumerateIndexedItems())
            if (item.IsCheckedForBatch && !CanBatchMove(item))
                item.IsCheckedForBatch = false;
        RefreshAll(advanceIfMissing: true);
        RefreshBatchSummary();
    }

    partial void OnSearchTextChanged(string? value)
        => RefreshFilterOnly();

    partial void OnSelectedEntryChanged(ClipboardListEntry? value)
        => OnPropertyChanged(nameof(SelectedItem));

    /// <summary>当前选中的条目（来自内容行；标题行选中时为 null）。</summary>
    public ClipboardItem? SelectedItem => (SelectedEntry as ClipboardItemRow)?.Item;

    /// <summary>
    /// 重建单一行列表：按当前标签的范围过滤内容行，仅「全部」保留置顶小节标题行。
    /// 队列变化、搜索、标签切换都走这里。
    /// advanceIfMissing=true 时，若原选中项已被移除，按原位置自动续选下一项。
    /// </summary>
    private ClipboardHeaderRow? _pinnedHeaderRow;

    public void RebuildRows(bool advanceIfMissing)
    {
        var previousItem = SelectedItem;
        // 一趟非 LINQ 扫描记录原选中项在内容行中的序号。行包装每次新建（不跨重建复用）：
        // ClipboardItemRow 未实现 INotifyPropertyChanged，CanPin/IsPinnedContext 等计算属性依赖 DataContext 引用变化来重绑。
        int previousItemIndex = -1;
        int contentIdx = 0;
        foreach (var r in Rows)
        {
            if (r is not ClipboardItemRow ir) continue;
            if (previousItemIndex < 0 && previousItem != null && ReferenceEquals(ir.Item, previousItem))
                previousItemIndex = contentIdx;
            contentIdx++;
        }

        string? keyword = IsSearching ? SearchText!.Trim() : null;
        var newRows = new List<ClipboardListEntry>(Rows.Count);

        ClipboardItemRow Wrap(ClipboardItem item, ClipboardSectionKind rowKind, ClipboardGroup? group)
            => new ClipboardItemRow(item, rowKind, group);

        void AppendFiltered(IEnumerable<(ClipboardItem Item, ClipboardGroup? Group)> source)
        {
            foreach (var (item, group) in source)
            {
                if (keyword != null && !ItemMatches(item, keyword)) continue;
                var rowKind = group != null ? ClipboardSectionKind.Group
                    : item.IsPinned ? ClipboardSectionKind.Pinned
                    : ClipboardSectionKind.Ungrouped;
                newRows.Add(Wrap(item, rowKind, group));
            }
        }

        var kind = SelectedTab?.Kind ?? ClipboardTabKind.All;
        // 分组标签指向已删除的分组（理论上是 RebuildTabs 之前的瞬间状态）：退回全部
        var tabGroup = SelectedTab?.Group;
        if (kind == ClipboardTabKind.Group && (tabGroup == null || _queue.FindGroup(tabGroup.Id) == null))
            kind = ClipboardTabKind.All;

        if (kind == ClipboardTabKind.Group)
        {
            foreach (var item in tabGroup!.Items)
            {
                if (keyword != null && !ItemMatches(item, keyword)) continue;
                newRows.Add(Wrap(item, ClipboardSectionKind.Group, tabGroup));
            }
        }
        else
        {
            // 「全部」：置顶区有可见项才显示标题；其余内容按展示顺序平铺。边过滤边写列表，省去中间 ToList。
            bool pinnedHeaderAdded = false;
            foreach (var (item, group) in EnumeratePinnedWithGroup())
            {
                if (keyword != null && !ItemMatches(item, keyword)) continue;
                if (!pinnedHeaderAdded)
                {
                    newRows.Add(_pinnedHeaderRow ??= new ClipboardHeaderRow(ClipboardSectionKind.Pinned, null, "置顶"));
                    pinnedHeaderAdded = true;
                }
                newRows.Add(Wrap(item, ClipboardSectionKind.Pinned, group));
            }
            AppendFiltered(EnumerateNormalWithGroup());
        }

        Rows.ReplaceAll(newRows);

        // 选择恢复（直接基于刚生成的 newRows，不依赖 Rows.Clear 触发的 TwoWay 绑定回写时序）
        if (previousItem == null) return;

        int itemRowCount = 0;
        ClipboardItemRow? same = null;
        foreach (var r in newRows)
        {
            if (r is not ClipboardItemRow ir) continue;
            itemRowCount++;
            if (ReferenceEquals(ir.Item, previousItem)) same ??= ir;
        }
        if (same != null)
        {
            SelectedEntry = same;
            return;
        }
        if (!advanceIfMissing || itemRowCount == 0)
        {
            SelectedEntry = null;
            return;
        }
        int fallbackIndex = Math.Clamp(previousItemIndex, 0, itemRowCount - 1);
        int seen = 0;
        foreach (var r in newRows)
        {
            if (r is not ClipboardItemRow ir) continue;
            if (seen++ == fallbackIndex)
            {
                SelectedEntry = ir;
                break;
            }
        }
    }

    /// <summary>
    /// 按展示顺序枚举普通项及其所属分组（未分组 → 各分组的未置顶项）。
    /// 组内置顶项不在此列：它们归置顶区，与 <see cref="ClipboardQueue.EnumeratePinnedItems"/> 合起来不重不漏。
    /// </summary>
    private IEnumerable<(ClipboardItem Item, ClipboardGroup? Group)> EnumerateNormalWithGroup()
    {
        foreach (var item in UngroupedItems) yield return (item, null);
        foreach (var g in Groups)
            foreach (var item in g.Items)
                if (!item.IsPinned) yield return (item, g);
    }

    /// <summary>
    /// 按展示顺序枚举全部置顶项及其所属分组：全局置顶（Group=null）→ 组内置顶（Group=所在分组）。
    /// 与 <see cref="ClipboardQueue.EnumeratePinnedItems"/> 同一顺序，只是多带了分组信息，
    /// 让汇总视图能标出组内置顶项"来自哪个分组"（取消置顶后它会回到那里）。
    /// </summary>
    private IEnumerable<(ClipboardItem Item, ClipboardGroup? Group)> EnumeratePinnedWithGroup()
    {
        foreach (var item in PinnedItems) yield return (item, null);
        foreach (var g in Groups)
            foreach (var item in g.Items)
                if (item.IsPinned) yield return (item, g);
    }

    /// <summary>
    /// 结构变化后的完整刷新（入队 / 出队 / 删除 / 置顶 / 分组增删改…）。
    /// 只有这条路需要重建标签栏、重算列表编号与相对时间——它们都只随结构变化。
    /// </summary>
    private void RefreshAll(bool advanceIfMissing)
    {
        // 先重建标签栏（选中项按 TabId 恢复），再按选中标签的范围重建行
        RebuildTabs();
        RefreshRowsAndStates(advanceIfMissing);

        RefreshCapacity();
        CanUndo = _queue.CanUndo;
        UpdateOperationHint();

        // 编号按展示顺序分配、相对时间按当前时刻格式化：两者都与过滤条件无关，
        // 只在结构变化时重算（每次都要遍历全部条目并触发逐项 PropertyChanged）
        RefreshDisplayIndexes();
        UpdateRelativeTimes();
    }

    /// <summary>
    /// 仅过滤条件变化后的轻量刷新（搜索关键字每次按键、切换标签）。
    /// 标签栏结构、列表编号、相对时间、容量与撤销态都不随过滤变化，
    /// 跳过它们可省掉每次按键对全部条目的两轮全表遍历与逐项通知。
    /// </summary>
    private void RefreshFilterOnly() => RefreshRowsAndStates(advanceIfMissing: false);

    /// <summary>重建行集合并刷新由行推导出的状态（空状态、搜索无结果、空状态文案）。</summary>
    private void RefreshRowsAndStates(bool advanceIfMissing)
    {
        RebuildRows(advanceIfMissing);

        bool hasContent = false, hasHeader = false;
        foreach (var r in Rows)
        {
            if (r is ClipboardItemRow) hasContent = true;
            else if (r is ClipboardHeaderRow) hasHeader = true;
            if (hasContent && hasHeader) break;
        }
        AllEmpty = !hasContent;
        ShowEmptyState = AllEmpty && !hasHeader;
        SearchNoResult = IsSearching && AllEmpty;
        OnPropertyChanged(nameof(IsSearching));

        var (emptyText, emptyHint) = BuildEmptyStateCopy();
        EmptyStateText = emptyText;
        EmptyStateHint = emptyHint;
        RefreshBatchSummary();
    }

    /// <summary>
    /// 生成顶部单行操作提示：按 队列空 / 可撤销 / 队列粘贴模式 选择最相关的一条。
    /// 空格预览与悬停预览在所有常用路径的文案中均可见。
    /// </summary>
    private void UpdateOperationHint()
    {
        if (IsMultiSelectMode)
        {
            OperationHint = "多选模式：单击勾选普通项（可先搜索分批勾），点上方「移动到分组」批量归类，Esc 退出";
            return;
        }
        OperationHint = _queue.IsEmpty
            ? EmptyOperationHint
            : CanUndo
                ? UndoOperationHint
                : (ModeOn ? ModeOnOperationHint : IdleOperationHint);
    }

    /// <summary>
    /// 重建标签栏：全部 → 各分组（Groups 顺序，置顶分组在前）。
    /// 未分组内容统一由「全部」承载（全局模式下新复制内容本就落入未分组集合）。
    /// 按 TabId 恢复选中；被删分组的选中回退到「全部」。
    /// </summary>
    private void RebuildTabs()
    {
        var previousId = SelectedTab?.TabId;
        // 复用未变动的标签实例：普通复制/粘贴入队只改 Rows，不再清空重建整个标签栏
        var oldById = new Dictionary<string, ClipboardTab>(Tabs.Count);
        foreach (var t in Tabs) oldById.TryAdd(t.TabId, t);

        var desired = new List<ClipboardTab>(Groups.Count + 1);
        if (oldById.TryGetValue(ClipboardTabKind.All.ToString(), out var allTab) && allTab.Kind == ClipboardTabKind.All)
            desired.Add(allTab);
        else
            desired.Add(new ClipboardTab(ClipboardTabKind.All, "全部"));

        foreach (var g in Groups)
        {
            string tabId = "group:" + g.Id;
            if (oldById.TryGetValue(tabId, out var t)
                && ReferenceEquals(t.Group, g)
                && t.SnapshotIsPinnedGroup == g.IsPinned) // IsPinnedGroup 不主动发通知：置顶态变化时必须换实例触发重绑
                desired.Add(t);
            else
                desired.Add(new ClipboardTab(g));
        }

        var selected = previousId == null
            ? desired[0]
            : desired.FirstOrDefault(t => t.TabId == previousId) ?? desired[0];
        foreach (var t in desired)
            t.IsSelected = ReferenceEquals(t, selected);
        Tabs.ReplaceAll(desired);
        SelectedTab = selected;
    }

    /// <summary>按当前标签生成空状态文案（搜索无结果时由 SearchNoResult 分支接管，不走此文案）。</summary>
    private (string Text, string Hint) BuildEmptyStateCopy() => (SelectedTab?.Kind ?? ClipboardTabKind.All) switch
    {
        ClipboardTabKind.Group => ("该分组暂无内容", "选中此分组标签后，新复制的内容会归入该组"),
        _ => ("暂无复制内容", "在任意应用按 Ctrl+C 收集；软件未运行时复制的内容，按 Ctrl+V 或点顶部收编按钮"),
    };

    /// <summary>
    /// 条目是否包含关键字（部分匹配，不区分大小写）。
    /// 文本项按 Text 过滤；图片项按元数据（SourceApp + Preview）过滤，不做 OCR。
    /// </summary>
    private static bool ItemMatches(ClipboardItem item, string keyword) => item switch
    {
        TextClipboardItem text => text.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase),
        ImageClipboardItem img => (img.SourceApp + " " + img.Preview).Contains(keyword, StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    // ---------- 显示辅助 ----------

    private IEnumerable<ClipboardItem> AllItems()
    {
        foreach (var item in PinnedItems) yield return item;
        foreach (var item in UngroupedItems) yield return item;
        foreach (var g in Groups)
            foreach (var item in g.Items)
                yield return item;
    }

    /// <summary>
    /// 按展示顺序为条目分配 1..N 的序号（置顶 → 未分组 → 各分组）。
    /// 编号不随搜索过滤或分组折叠变化。
    /// </summary>
    private void RefreshDisplayIndexes()
    {
        int index = 1;
        foreach (var item in _queue.EnumerateIndexedItems())
        {
            item.DisplayIndex = index++;
        }
    }

    /// <summary>刷新所有条目的相对时间文本。</summary>
    private void UpdateRelativeTimes()
    {
        var now = DateTime.Now;
        foreach (var item in AllItems())
            item.RelativeTime = FormatRelativeTime(item.CreatedAt, now);
    }

    /// <summary>把复制时间格式化为「空串（1 分钟内）/ N 分钟前 / N 小时前 / 昨天 / 日期」。</summary>
    private static string FormatRelativeTime(DateTime createdAt, DateTime now)
    {
        TimeSpan span = now - createdAt;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;

        // 刚复制的内容不显示时间（空串）：避免列表里整列重复“刚刚”形成噪点
        if (span.TotalSeconds < 60) return string.Empty;
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours} 小时前";
        if (createdAt.Date == now.Date.AddDays(-1)) return "昨天";
        if (createdAt.Year == now.Year) return $"{createdAt.Month}月{createdAt.Day}日";
        return $"{createdAt.Year}/{createdAt.Month}/{createdAt.Day}";
    }

    /// <summary>按方向移动选择（仅内容行，自动跳过标题行）。</summary>
    public void MoveSelection(int delta)
    {
        var itemRows = Rows.OfType<ClipboardItemRow>().ToList();
        if (itemRows.Count == 0)
        {
            SelectedEntry = null;
            return;
        }

        int current = SelectedEntry is ClipboardItemRow row ? itemRows.IndexOf(row) : -1;
        int next = current < 0
            ? (delta > 0 ? 0 : itemRows.Count - 1)
            : Math.Clamp(current + delta, 0, itemRows.Count - 1);
        SelectedEntry = itemRows[next];
    }

    /// <summary>选中指定条目对应的行（撤销恢复后使用）。</summary>
    private void SelectItem(ClipboardItem item)
    {
        var row = Rows.OfType<ClipboardItemRow>().FirstOrDefault(r => ReferenceEquals(r.Item, item));
        if (row != null) SelectedEntry = row;
    }

    /// <summary>
    /// 收编后的定位：让指定条目可见并选中（配合视图 ScrollIntoView 完成反馈）。
    /// 当前标签看不到它时，优先切到条目所在分组的标签：收编进活动分组的内容走这一条，
    /// 切过去活动分组不变，不会为「看一眼」改掉用户的采集目标。
    /// 未分组与全局置顶的条目只有「全部」能看到，退回「全部」（按其常规语义清空活动分组——
    /// 未分组条目本就对应空活动分组；仅"全局置顶项 + 活动分组非空"这一罕见组合会顺带清掉它）。
    /// 搜索中的先清空关键字，保证条目不被关键字过滤掉。
    /// </summary>
    public void RevealItem(ClipboardItem item)
    {
        if (IsSearching) SearchText = null; // 触发 RefreshFilterOnly

        var kind = SelectedTab?.Kind ?? ClipboardTabKind.All;
        bool visible = kind == ClipboardTabKind.All
            || (kind == ClipboardTabKind.Group && SelectedTab?.Group?.Items.Contains(item) == true);
        if (!visible)
        {
            var tab = Tabs.FirstOrDefault(t => t.Kind == ClipboardTabKind.Group && t.Group?.Items.Contains(item) == true)
                      ?? Tabs.FirstOrDefault(t => t.Kind == ClipboardTabKind.All);
            if (tab != null && !ReferenceEquals(tab, SelectedTab)) SelectTab(tab);
        }

        var row = Rows.OfType<ClipboardItemRow>().FirstOrDefault(r => ReferenceEquals(r.Item, item));
        if (row != null) SelectedEntry = row;
    }

    /// <summary>该条目粘贴后是否保留：全局置顶项与置顶分组内的项均保留。</summary>
    public bool IsKeepAfterPaste(ClipboardItem item)
        => item.IsPinned || _queue.Groups.Any(g => g.IsPinned && g.Items.Contains(item));

    /// <summary>刷新各分组的 IsActiveGroup 标记（UI 高亮用）。</summary>
    private void RefreshActiveGroupFlags()
    {
        var activeId = _state.ActiveGroupId;
        foreach (var g in _queue.Groups)
            g.IsActiveGroup = g.Id == activeId;
    }

    // ---------- 模式 / 置顶 / 删除 / 清空（原有） ----------

    [RelayCommand]
    private void ToggleMode() => ModeOn = !ModeOn;

    /// <summary>重置前缀序号到起始值。</summary>
    [RelayCommand]
    private void ResetSequence() => _state.ResetPrefixSequence();

    /// <summary>清空搜索框（清除按钮和 Esc 键调用）。</summary>
    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private void Pin(ClipboardItem? item)
    {
        if (IsMultiSelectMode) return;
        if (item != null) _queue.Pin(item);
    }

    [RelayCommand]
    private void Unpin(ClipboardItem? item)
    {
        if (IsMultiSelectMode) return;
        if (item != null) _queue.Unpin(item, _state.ActiveGroupId);
    }

    [RelayCommand]
    private void DeleteItem(ClipboardItem? item)
    {
        if (IsMultiSelectMode || item == null) return;
        if (item.IsPinned) _queue.RemovePinned(item);
        else _queue.RemoveNormal(item);
    }

    [RelayCommand]
    private void ClearNormal()
    {
        // 普通队列清空会连带清空撤销栈（防旧项倒灌），误触不可恢复，需二次确认
        if (IsMultiSelectMode || _queue.NormalCount == 0) return;
        if (!Views.ConfirmDialog.Show(System.Windows.Application.Current.MainWindow, "清空普通队列",
                $"确定要清空普通队列的全部 {_queue.NormalCount} 条内容吗？此操作不可撤销。", "清空", danger: true))
            return;
        _queue.ClearNormal();
    }

    [RelayCommand]
    private void ClearAll() => _queue.ClearAll();

    /// <summary>撤销最近一次粘贴出队或删除（最多回退 8 步），并选中被恢复的条目。</summary>
    [RelayCommand]
    private void UndoLastRemoval()
    {
        if (IsMultiSelectMode) return;
        var restored = _queue.UndoLastRemoval();
        if (restored != null)
            SelectItem(restored);
    }

    /// <summary>把文本条目按行拆分为多条（去掉空行与首尾空白，最多 100 行）。</summary>
    [RelayCommand(CanExecute = nameof(CanSplitLines))]
    private void SplitLines(ClipboardItem? item)
    {
        if (item is not TextClipboardItem textItem) return;

        var lines = textItem.Text
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();

        if (lines.Count <= 1) return;
        if (lines.Count > 100)
        {
            Views.ConfirmDialog.ShowInfo(Application.Current?.MainWindow, "按行拆分",
                "单条内容最多拆分为 100 行，请先手动精简。");
            return;
        }

        _queue.SplitIntoLines(textItem, lines);
    }

    private static bool CanSplitLines(ClipboardItem? item) => item is TextClipboardItem;

    /// <summary>
    /// 编辑文本条目（右键「编辑…」/ F2）：弹多行编辑框，确定后原地替换内容——
    /// 位置、置顶与分组都不动，队列里的顺序也不变（见 ClipboardQueue.EditText）。
    /// 取消或未改动时不做事。
    /// </summary>
    [RelayCommand]
    private void EditItem(ClipboardItem? item)
    {
        if (item is not TextClipboardItem text) return;
        var result = EditTextDialog.Show(Application.Current?.MainWindow, text.Text);
        if (result == null) return;
        _queue.EditText(text, result);
    }

    /// <summary>关闭首次使用引导，并持久化「已看过」标记。</summary>
    [RelayCommand]
    private void DismissOnboarding()
    {
        ShowOnboarding = false;
        SettingsStorageService.Update(s => s.HasSeenOnboarding = true);
    }

    // ---------- 分组命令 ----------

    [RelayCommand]
    private void CreateGroup()
    {
        var owner = Application.Current?.MainWindow;
        var name = GroupInputDialog.PromptForInput(owner, "新建分组", "输入分组名称：", $"分组{_queue.Groups.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;
        var g = _queue.AddGroup(name);
        // 新建分组自动设为活动分组（符合"新建后复制内容归入此组"场景）
        SetActiveGroup(g);
        // 并选中新分组的标签（RebuildTabs 已重建标签集合，按 Id 找到对应标签）
        var tab = Tabs.FirstOrDefault(t => t.Kind == ClipboardTabKind.Group && t.Group?.Id == g.Id);
        if (tab != null) SelectTab(tab);
    }

    [RelayCommand]
    private void RenameGroup(ClipboardGroup? g)
    {
        if (g == null) return;
        var owner = Application.Current?.MainWindow;
        var name = GroupInputDialog.PromptForInput(owner, "重命名分组", "输入新的分组名称：", g.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        _queue.RenameGroup(g, name);
    }

    [RelayCommand]
    private void DeleteGroup(ClipboardGroup? g)
    {
        if (g == null) return;
        var owner = Application.Current?.MainWindow;
        // 组内置顶项在删除分组后会改落到「置顶」（见 ClipboardQueue.RemoveGroup），提示语要说准去向
        int pinnedCount = g.Items.Count(it => it.IsPinned);
        var msg = pinnedCount == 0
            ? $"删除分组 \"{g.Name}\"？\n组内 {g.Items.Count} 项将移至未分组，不会被删除。"
            : $"删除分组 \"{g.Name}\"？\n组内 {g.Items.Count} 项不会被删除：{g.Items.Count - pinnedCount} 项移至未分组，{pinnedCount} 项已置顶的移至「置顶」。";
        if (!Views.ConfirmDialog.Show(owner, "确认删除分组", msg, "删除", danger: true))
            return;
        bool wasActive = g.Id == _state.ActiveGroupId;
        _queue.RemoveGroup(g, moveItemsToUngrouped: true);
        if (wasActive)
        {
            _state.ActiveGroupId = null;
            RefreshActiveGroupFlags();
        }
    }

    [RelayCommand]
    private void ClearGroup(ClipboardGroup? g)
    {
        if (g == null || g.Items.Count == 0) return;
        var owner = Application.Current?.MainWindow;
        var msg = $"确定要清空分组「{g.Name}」中的全部 {g.Items.Count} 项吗？此操作不可撤销。";
        if (!Views.ConfirmDialog.Show(owner, "清空组内项", msg, "清空", danger: true))
            return;
        _queue.ClearGroup(g);
    }

    /// <summary>
    /// 切换顶部标签（标签栏点击）。语义映射：
    /// - 分组标签 = 设为活动分组（置顶分组除外：仅查看，不改变采集目标）；
    /// - 全部 = 清空活动分组（回到全局采集 + 全局 FIFO）。
    /// 退出分组模式的通道 = 点「全部」。
    /// </summary>
    [RelayCommand]
    private void SelectTab(ClipboardTab? tab)
    {
        if (tab == null || ReferenceEquals(tab, SelectedTab)) return;

        SelectedTab = tab;
        foreach (var t in Tabs)
            t.IsSelected = ReferenceEquals(t, tab);

        // 多选模式里切标签只为看别的分组方便勾选，不改用户原本的采集目标（ActiveGroupId）
        if (!IsMultiSelectMode)
        {
            switch (tab.Kind)
            {
                case ClipboardTabKind.All:
                    _state.ActiveGroupId = null;
                    break;
                case ClipboardTabKind.Group when tab.Group is { IsPinned: false } g:
                    _state.ActiveGroupId = g.Id;
                    break;
            }
        }
        RefreshActiveGroupFlags();
        // 切换标签只改过滤范围，结构未变 → 走轻量路径
        RefreshFilterOnly();
    }

    /// <summary>把分组设为活动分组（新复制内容归入此组）。置顶分组不可设为活动分组。</summary>
    private void SetActiveGroup(ClipboardGroup g)
    {
        // 置顶分组不允许成为活动分组：组内项享有置顶语义、不参与自动出队，
        // 一旦设为活动，新复制内容会持续落入该组，而 NormalCount 排除置顶分组，
        // 既绕过 MaxQueueItems 上限无限增长，又让新内容 Ctrl+V 粘不出来（"消失"）。
        if (g.IsPinned) return;
        _state.ActiveGroupId = g.Id;
        RefreshActiveGroupFlags();
    }

    [RelayCommand]
    private void PinGroup(ClipboardGroup? g)
    {
        if (g == null) return;
        // 置顶分组不参与自动出队（Peek 跳过置顶分组）。若它当前是活动分组，
        // 必须先解除活动状态：否则用户新复制的内容会进入置顶分组但 Ctrl+V 粘不出来（"消失"），
        // 且置顶分组不占容量上限，会绕过 MaxQueueItems 检查无限增长。
        if (_state.ActiveGroupId == g.Id)
        {
            _state.ActiveGroupId = null;
            RefreshActiveGroupFlags();
        }
        _queue.PinGroup(g);
    }

    [RelayCommand]
    private void UnpinGroup(ClipboardGroup? g)
    {
        if (g != null) _queue.UnpinGroup(g);
    }

    // ---------- 点选粘贴（视图调用） ----------

    /// <summary>普通项单击：粘贴并移除。</summary>
    public void PasteNormalItem(ClipboardItem item) => _pasteExecutor.Execute(item, false, _queue);

    /// <summary>普通项右键"移动到分组"：移到目标分组（视图调用，因需动态构建子菜单）。</summary>
    public void MoveItem(ClipboardItem item, string? targetGroupId) => _queue.MoveItem(item, targetGroupId);

    // ---------- 多选批量移动到分组 ----------

    public bool IsNormalMode => !IsMultiSelectMode;

    public int CheckedBatchCount => _queue.EnumerateIndexedItems().Count(i => i.IsCheckedForBatch && CanBatchMove(i));

    private int VisibleCheckedBatchCount
        => Rows.OfType<ClipboardItemRow>().Count(r => r.Item.IsCheckedForBatch && CanBatchMove(r.Item));

    public string BatchCountText
    {
        get
        {
            int total = CheckedBatchCount;
            int visible = VisibleCheckedBatchCount;
            return visible != total ? $"已选 {total} 项（本页 {visible} 项）" : $"已选 {total} 项";
        }
    }
    public bool HasBatchChecked => CheckedBatchCount > 0;

    partial void OnIsMultiSelectModeChanged(bool value)
    {
        if (!value) ClearBatchCheckFlags();
        OnPropertyChanged(nameof(IsNormalMode));
        RefreshBatchSummary();
        UpdateOperationHint();
    }

    private void ClearBatchCheckFlags()
    {
        foreach (var item in _queue.EnumerateIndexedItems())
            item.IsCheckedForBatch = false;
    }

    private void RefreshBatchSummary()
    {
        OnPropertyChanged(nameof(CheckedBatchCount));
        OnPropertyChanged(nameof(BatchCountText));
        OnPropertyChanged(nameof(HasBatchChecked));
    }

    /// <summary>是否可被多选批量移动：仅未置顶且不在置顶分组内的普通项（与行上的 CanManage 一致）。</summary>
    public bool CanBatchMove(ClipboardItem item) => !IsKeepAfterPaste(item);

    [RelayCommand]
    private void EnterMultiSelect(ClipboardItem? item)
    {
        ClearBatchCheckFlags();
        IsMultiSelectMode = true;
        if (item != null && CanBatchMove(item))
            item.IsCheckedForBatch = true;
        RefreshBatchSummary();
    }

    [RelayCommand]
    private void ExitMultiSelect() => IsMultiSelectMode = false;

    /// <summary>切换条目勾选（仅多选模式且可移动项生效），返回勾选后的状态。</summary>
    public bool ToggleBatchItem(ClipboardItem? item)
    {
        if (!IsMultiSelectMode || item == null || !CanBatchMove(item)) return false;
        item.IsCheckedForBatch = !item.IsCheckedForBatch;
        RefreshBatchSummary();
        return item.IsCheckedForBatch;
    }

    /// <summary>全选当前列表可见范围内（含搜索过滤后）的全部可移动普通项。</summary>
    public void SelectAllVisibleBatch()
    {
        if (!IsMultiSelectMode) return;
        foreach (var item in Rows.OfType<ClipboardItemRow>().Select(r => r.Item).Distinct().ToList())
            if (CanBatchMove(item)) item.IsCheckedForBatch = true;
        RefreshBatchSummary();
    }

    /// <summary>把当前勾选的普通项批量移动到目标分组（null=未分组），完成后退出多选模式。返回实际移动条数。</summary>
    public int MoveCheckedBatchToGroup(string? targetGroupId)
    {
        var checkedItems = _queue.EnumerateIndexedItems().Where(i => i.IsCheckedForBatch).ToList();
        int moved = checkedItems.Count == 0 ? 0 : _queue.MoveItems(checkedItems, targetGroupId);
        ExitMultiSelect();
        return moved;
    }

    /// <summary>拖拽分组标签重排：source 移到 target 之前/之后（视图调用，约束由队列层保证）。</summary>
    public void MoveGroup(ClipboardGroup source, ClipboardGroup target, bool beforeTarget)
        => _queue.MoveGroup(source, target, beforeTarget);

    /// <summary>查询项当前所属分组 Id（null=未分组）。供视图构建移动子菜单时标记当前位置。</summary>
    public string? GetGroupIdOf(ClipboardItem item) => _queue.GetGroupIdOf(item);

    /// <summary>置顶项双击：粘贴并保留。</summary>
    public void PastePinnedItem(ClipboardItem item) => _pasteExecutor.Execute(item, true, _queue);
}
