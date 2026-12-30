using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using MultiCopy.Infrastructure;using MultiCopy.Models;
using MultiCopy.Native;
using MultiCopy.Services;
using MultiCopy.State;
using MultiCopy.ViewModels;

using MultiCopy.Views;

namespace MultiCopy;

/// <summary>
/// 主窗口。置顶 + WS_EX_NOACTIVATE（点击列表项不抢目标应用焦点）。
/// 普通项单击=粘贴并移除；置顶项双击=粘贴并保留。
/// </summary>
public partial class MainWindow : Window
{
    private MainViewModel? _vm;
    private bool _searchActive; // 搜索框是否持有激活状态（避免重复切换 WS_EX_NOACTIVATE）
    private IntPtr _targetHwndBeforeSearch = IntPtr.Zero; // 搜索框获焦前的目标应用窗口（粘贴时还原焦点用）

    // 窗口状态写盘去重：避免每次隐藏到托盘都重写 settings.json
    private Rect _lastSavedBounds;
    private bool _lastSavedTopmost;
    private bool _hasSavedWindowState;

    // 拖拽导出状态
    private Point _dragStart;
    private ClipboardItem? _dragItem;
    private bool _suppressNextClick;
    private long _normalClickCooldownUntil;

    // 条目预览窗（图像大图 / 文本阅读卡；ShowActivated=False + WS_EX_NOACTIVATE，不抢目标应用焦点）
    private PreviewWindowBase? _preview;

    public MainWindow()
    {
        InitializeComponent();
        // 拦截最小化：WS_EX_NOACTIVATE + ShowInTaskbar=False 窗口最小化会缩到屏幕左下角
        // （没有任务栏按钮接收最小化状态）。改为隐藏到托盘，与关闭按钮行为一致；
        // Hide()/Show() 自动保留原位置和大小，托盘双击或右键"显示/隐藏窗口"即可恢复。
        StateChanged += MainWindow_StateChanged;
        // Esc 键清空搜索框
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        // 点击窗口其它位置时关闭提示浮层
        PreviewMouseDown += MainWindow_PreviewMouseDown;
        // 窗口失活（用户切到其他窗口）时恢复 NOACTIVATE 并更新目标窗口。
        // 解决 SearchBox_LostFocus 在窗口失活时不触发的问题：调出 MultiCopy 后移除了 NOACTIVATE，
        // 若用户切换到其他窗口而 LostFocus 未触发，NOACTIVATE 不会恢复，点击列表项时 MultiCopy
        // 会抢占前台，导致 GetForegroundWindow() 返回自身、无法识别用户实际切换的目标窗口。
        Deactivated += (_, _) =>
        {
            // 切到其他窗口（含打开模态对话框）时关掉预览，避免置顶预览浮层残留在其他应用上方
            ClosePreview();
            if (_searchActive)
            {
                // Deactivated 触发时新前台窗口已就绪，记录为粘贴目标
                IntPtr newFg = Win32.GetForegroundWindow();
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (newFg != IntPtr.Zero && newFg != hwnd)
                {
                    _targetHwndBeforeSearch = newFg;
                }
                _searchActive = false;
                ApplyNoActivate();
            }
        };
        // 窗口可见性联动监控开关：隐藏至托盘→关监控，恢复显示→开监控
        // 覆盖所有入口（最小化按钮/关闭按钮/托盘菜单/快捷键），无需逐处替换 Hide()
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                // 恢复显示时自动开启监控（联动：最小化至托盘关、恢复显示开）
                AppState.Instance.IsMonitoring = true;
                // 重新断言置顶：显示/隐藏循环后 HWND 的 Z 序可能被系统或其它程序改动
                EnsureTopmost();
            }
            else
            {
                // 隐藏至托盘时自动关闭监控（避免日常复制粘贴被拦截）
                AppState.Instance.IsMonitoring = false;
                _vm?.ExitMultiSelectCommand.Execute(null); // 收起窗口即退出多选，下次叫回不残留勾选态
                if (_searchActive)
                {
                    _searchActive = false;
                    ApplyNoActivate();
                }
                ClosePreview(); // 预览窗不独立存活，随主窗口隐藏一并关闭
                HintPopup.IsOpen = false;
                SaveWindowState();
                // 收起窗口是「用户离开」的自然检查点：把前缀序号当前值回写一次
                (Application.Current as App)?.CheckpointPrefixSequence();
            }
            _targetHwndBeforeSearch = IntPtr.Zero;
        };
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        // 用户确实在按键：顺带确认全局键盘钩子还活着（被系统摘钩后 Ctrl+V 会静默失效，见 EnsureAlive）
        (Application.Current as App)?.KeyboardHook?.EnsureAlive();

        // Esc：先关提示浮层 / 预览窗，再清空搜索，最后隐藏窗口
        if (e.Key == Key.Escape)
        {
            if (HintPopup.IsOpen)
            {
                HintPopup.IsOpen = false;
            }
            else if (_preview != null)
            {
                ClosePreview();
            }
            else if (_vm.IsMultiSelectMode)
            {
                _vm.ExitMultiSelectCommand.Execute(null);
            }
            else if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Text = string.Empty;
                SearchBox.Focus();
            }
            else
            {
                Hide();
            }
            e.Handled = true;
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        // Ctrl+Shift+V：收编手势的逃生口（全局钩子对 Shift 组合放行）。TextBox 的
        // 粘贴命令手势只认 Ctrl+V，Shift 组合不会被系统当成粘贴——这里显式执行
        // Paste，让「往搜索框粘贴过滤词」真正可用（与帮助文档承诺一致）。
        if (e.Key == Key.V && ctrl && shift && SearchBox.IsKeyboardFocusWithin)
        {
            SearchBox.Paste();
            e.Handled = true;
            return;
        }

        // 上下方向键：驱动列表选择。保持搜索框焦点，保证继续输入筛选不中断。
        if (e.Key == Key.Down || e.Key == Key.Up)
        {
            _vm.MoveSelection(e.Key == Key.Down ? 1 : -1);
            if (_vm.SelectedEntry != null)
                ResultsList.ScrollIntoView(_vm.SelectedEntry);
            e.Handled = true;
            return;
        }

        // 多选模式：拦截会导致粘贴出队 / 删条目 / 弹编辑框的按键，但不吞掉搜索框内正常打字的空格、Delete、Ctrl+A
        if (_vm.IsMultiSelectMode)
        {
            bool inSearch = SearchBox.IsKeyboardFocusWithin;
            bool focusOnButton = Keyboard.FocusedElement is ButtonBase;
            if (!inSearch && !focusOnButton && e.Key == Key.Space)
            {
                _vm.ToggleBatchItem(_vm.SelectedItem);
                e.Handled = true;
                return;
            }
            if (!inSearch && ctrl && e.Key == Key.A)
            {
                _vm.SelectAllVisibleBatch();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F2
                || (e.Key == Key.Delete && !inSearch)
                || (ctrl && e.Key == Key.Z)
                || (e.Key == Key.Enter && !focusOnButton))
            {
                e.Handled = true;
                return;
            }
        }

        bool searchFocused = SearchBox.IsKeyboardFocusWithin;
        bool searchHasText = !string.IsNullOrEmpty(SearchBox.Text);

        // Ctrl+Z：搜索框有内容时保留 TextBox 自带的文本撤销
        if (ctrl && e.Key == Key.Z && (!searchFocused || !searchHasText))
        {
            _vm.UndoLastRemovalCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // 空格：预览选中项（图像出大图、文本出阅读卡）。
        // 焦点在搜索框时通常是输入字符，但 Alt+Z 调出窗口后焦点必然落在搜索框——
        // 若一律放行，空格预览在最常用路径下永远无法触发。故搜索框为空时也拦截：
        // 空搜索以空格开头无意义（搜索会 Trim），有内容时仍是正常输入。
        // 焦点在按钮上时是激活按钮，不拦截。
        if (e.Key == Key.Space
            && (!searchFocused || !searchHasText)
            && Keyboard.FocusedElement is not ButtonBase
            && _vm.SelectedItem is { } previewTarget)
        {
            TogglePreview(previewTarget);
            e.Handled = true;
            return;
        }

        // 焦点在工具栏按钮上时不劫持 Enter/Delete，避免误触发粘贴或删除
        if (Keyboard.FocusedElement is ButtonBase) return;

        // F2：编辑选中的文本条目（资源管理器"重命名"的键位，作为右键「编辑…」的键盘入口）
        if (e.Key == Key.F2 && _vm.SelectedItem is TextClipboardItem)
        {
            ClosePreview(); // 避免置顶预览压在编辑对话框上
            _vm.EditItemCommand.Execute(_vm.SelectedItem);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            ActivateSelectedItem();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _vm.SelectedItem != null)
        {
            // 搜索框有文本时 Delete 用于删除字符，不删除条目
            if (searchFocused && searchHasText) return;
            _vm.DeleteItemCommand.Execute(_vm.SelectedItem);
            e.Handled = true;
        }
    }

    /// <summary>粘贴当前键盘选中项：置顶项粘贴后保留，普通项出队。</summary>
    private void ActivateSelectedItem()
    {
        if (_vm?.SelectedItem is not { } item) return;

        if (!RestoreTargetFocusBeforePaste())
        {
            (Application.Current as App)?.Tray?.ShowPasteBlockedTip();
            return;
        }

        if (_vm.IsKeepAfterPaste(item))
            _vm.PastePinnedItem(item);
        else
            _vm.PasteNormalItem(item);
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal; // 先复位，避免下次 Show 仍是最小化态
            Hide();                           // 隐藏到托盘
        }
    }

    public void SetViewModel(MainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        // 队列变化会重建所有行容器（Rows.Clear + 重填）；鼠标静止时不会收到新的 MouseMove，
        // 这里在重建后主动按当前指针位置恢复悬停状态，否则复制几次后悬停预览会"失灵"。
        vm.Rows.CollectionChanged += OnRowsCollectionChanged;
        try { Icon = IconFactory.CreateAppIcon(); }
        catch { /* 图标生成失败不影响运行 */ }
    }

    /// <summary>行集合重建后（容器被回收/重建）重新按指针位置识别悬停目标。</summary>
    private bool _hoverRefreshQueued;

    private void OnRowsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 容器重建发生在布局阶段之后，用 Input 优先级排到其后；同一轮内多次变更只排一次回调
        if (_hoverRefreshQueued) return;
        _hoverRefreshQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _hoverRefreshQueued = false;
            RefreshHoverFromPointer();
        }), DispatcherPriority.Input);
    }

    /// <summary>选择变化（自动续选/撤销恢复）时把对应行滚动到可见区域；预览打开时同步换图。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsMultiSelectMode))
        {
            if (_vm?.IsMultiSelectMode == true) ClosePreview();
            return;
        }
        if (e.PropertyName != nameof(MainViewModel.SelectedEntry)) return;

        if (_vm?.SelectedEntry != null)
            ResultsList.ScrollIntoView(_vm.SelectedEntry);

        // 预览窗跟随键盘选择（仅非悬停预览；悬停预览完全由鼠标驱动，不随选中变化跳动）。
        // 延迟到 DataBind 优先级合并读取最终选中项：RebuildRows 的 Rows.Clear 会让 SelectedEntry
        // 瞬时经过 null，同步响应会把空格预览误关掉。
        if (_preview == null || _previewOpenedByHover) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_preview == null || _previewOpenedByHover) return;
            if (_vm?.SelectedItem is { } selectedItem)
                OpenPreview(selectedItem, openedByHover: false, anchorTop: _preview.Top + _preview.Height / 2);
            else
                ClosePreview();
        }, DispatcherPriority.DataBind);
    }

    // ---------- 支持作者：溢出菜单触发弹窗 ----------
    private void SupportAuthorMenu_Click(object sender, RoutedEventArgs e)
    {
        SupportDialog.Show(this);
    }

    /// <summary>「⋯」按钮：打开溢出菜单（低频操作收纳于此）。</summary>
    private void Overflow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu == null) return;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    // ---------- 快捷键说明 ----------
    // 提示浮层自管理关闭：主窗口是 WS_EX_NOACTIVATE，Popup.StaysOpen=False 依赖的
    // 外部点击检测在该窗口样式下不可靠（点击外部应用时不会关闭），故用 StaysOpen=True
    // 并显式处理：再点灯泡、点窗口其它位置、Esc、10 秒自动、窗口隐藏。
    private DispatcherTimer? _hintAutoCloseTimer;

    /// <summary>灯泡按钮：切换操作提示浮层的显示。</summary>
    private void Hint_Click(object sender, RoutedEventArgs e)
    {
        if (HintPopup.IsOpen)
        {
            HintPopup.IsOpen = false;
            return;
        }
        HintPopup.IsOpen = true;
        _hintAutoCloseTimer ??= CreateHintAutoCloseTimer();
        _hintAutoCloseTimer.Stop();
        _hintAutoCloseTimer.Start();
    }

    private void HintPopup_Closed(object? sender, EventArgs e) => _hintAutoCloseTimer?.Stop();

    /// <summary>提示浮层自动关闭（避免一直遮挡，用户也可点灯泡或 Esc 立即关闭）。</summary>
    private DispatcherTimer CreateHintAutoCloseTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            HintPopup.IsOpen = false;
        };
        return timer;
    }

    /// <summary>
    /// 点击窗口内其它位置时关闭提示浮层。两类点击要排除：
    /// - 灯泡按钮自身：交给其 Click 切换；
    /// - 弹层内容（如「查看全部快捷键」）：Popup 虽有独立 HWND，但逻辑树连接主窗口，
    ///   其鼠标事件仍会隧道经过本处理器；若在这里抢先关掉弹层，弹层 HWND 随之消失，
    ///   按钮收不到 MouseUp，Click 永远不触发——表现就是"点了没反应"。
    /// 判据：沿可视化树上溯能到达主窗口自身 = 主窗口内容；到不了（PopupRoot）= 弹层内容。
    /// </summary>
    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!HintPopup.IsOpen) return;
        if (e.OriginalSource is not DependencyObject d) return;
        if (ReferenceEquals(FindAncestor<Button>(d), HintButton)) return;
        if (!IsInOwnVisualTree(d)) return;
        HintPopup.IsOpen = false;
    }

    /// <summary>从 d 沿可视化树向上查找主窗口自身。</summary>
    private bool IsInOwnVisualTree(DependencyObject d)
    {
        while (d != null)
        {
            if (ReferenceEquals(d, this)) return true;
            d = VisualTreeHelper.GetParent(d);
        }
        return false;
    }

    private void OpenHelp_Click(object sender, RoutedEventArgs e)
    {
        HintPopup.IsOpen = false;
        HelpDialog.Open(this);
    }

    // ---------- 设置：点击齿轮按钮弹出设置对话框 ----------
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ClosePreview(); // 预览卡置顶，先关掉避免压在设置对话框上
        var app = Application.Current as App;
        if (app?.HotkeyService != null)
            SettingsDialog.Show(this, app.HotkeyService);
    }

    // ---------- 片段库窗口 ----------
    private void SnippetButton_Click(object sender, RoutedEventArgs e) => OpenSnippetManager();

    /// <summary>
    /// 打开片段库管理窗（独立 Topmost 工具窗，可拖动/调整大小；已打开则关闭 = toggle）。
    /// </summary>
    public void OpenSnippetManager()
    {
        var app = Application.Current as App;
        if (app?.Snippets == null || app.PasteExecutor == null) return;
        var existing = Application.Current.Windows.OfType<SnippetManagerWindow>().FirstOrDefault();
        if (existing != null)
        {
            existing.Close();
            return;
        }
        new SnippetManagerWindow(app.Snippets, app.PasteExecutor).Show();
    }

    /// <summary>
    /// 打开片段速取窗（托盘菜单 / 全局热键入口）。
    /// 已打开时关闭（toggle 语义）。粘贴目标为打开时的前台窗口（速取窗自行记录）。
    /// </summary>
    public void OpenSnippetPalette()
    {
        var app = Application.Current as App;
        if (app?.Snippets == null || app.PasteExecutor == null) return;
        var existing = Application.Current.Windows.OfType<SnippetPaletteWindow>().FirstOrDefault();
        if (existing != null)
        {
            // 速取框正在展示编辑/删除对话框：不能 Close 宿主（会连带关闭子模态框但 ShowDialog 模态帧不退出），
            // 改为把弹窗激活到前台
            if (existing.IsModalDialogOpen)
            {
                existing.ActivateModalDialogOrSelf();
                return;
            }
            // 延迟关闭：速取窗可能正持有输入法焦点（用户刚打过字），同步 Close
            // 会在焦点/IME 分离流程中竞争造成死锁
            existing.Dispatcher.BeginInvoke(
                existing.Close, System.Windows.Threading.DispatcherPriority.Background);
            return;
        }
        var palette = new SnippetPaletteWindow(app.Snippets, app.PasteExecutor);
        palette.Show();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 句柄已创建但窗口尚未绘制：尽早应用标题栏主题，避免首次显示时闪一下浅色标题栏
        ThemeService.ApplyWindowTheme(this);
        ApplyNoActivate();
        EnsureTopmost();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        (Application.Current as App)?.StartBackendServices(hwnd);
    }

    /// <summary>
    /// 从托盘/全局快捷键调出窗口：显示 + 强制激活 + 聚焦搜索框。
    /// 复用 SearchBox_GotFocus 的激活机制（移除 NOACTIVATE + AttachThreadInput），
    /// 但在激活前先记录当前前台窗口为目标应用（供后续点列表项粘贴还原焦点）。
    /// 必须在 SetForegroundWindow 之前记录目标，否则 _targetHwndBeforeSearch 会被清零。
    /// </summary>
    public void BringUpAndFocusSearch()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;

            // 1. 先记录当前前台窗口（用户所在应用）—— 必须在 SetForegroundWindow 之前
            if (!_searchActive)
            {
                _targetHwndBeforeSearch = WindowFocus.RecordForegroundExcluding(hwnd);
                _searchActive = true; // 置位，使后续 SearchBox_GotFocus 跳过重复记录
            }

            // 2. 摘掉 WS_EX_NOACTIVATE（窗口才能被激活、搜索框才能接收键盘输入）
            WindowFocus.RemoveNoActivate(hwnd);

            // 3. 跨进程强制激活
            WindowFocus.ForceForeground(hwnd);

            // 4. 聚焦搜索框（_searchActive 已 true，GotFocus 不会重复记录目标）
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);

            // 5. 重新断言置顶：激活/焦点切换不应改变 Z 序
            EnsureTopmost();
        }
        catch
        {
            // 失败不影响其他功能（与 SearchBox_GotFocus 容错策略一致）
        }
    }

    // ---------- 收编剪贴板 ----------

    /// <summary>工具栏按钮入口（托盘菜单与前台 Ctrl+V 手势也汇入同一编排）。</summary>
    private void AdoptClipboard_Click(object sender, RoutedEventArgs e)
        => AdoptClipboardFromUser();

    /// <summary>
    /// 收编当前剪贴板内容到队列。各入口（工具栏 / 托盘菜单 / 主窗前台 Ctrl+V）
    /// 汇合于此，采集本身在 <see cref="ClipboardListenerService.AdoptCurrentClipboard"/>
    /// 与监听路径共用同一管线（容量、去重、指纹、入队目标）。
    ///
    /// 反馈策略：窗口可见 → 定位并高亮新条目（或已存在的相同条目）；
    /// 窗口隐藏 → 托盘气泡告知结果；空剪贴板 / 图片过大 → 节流气泡说明原因；
    /// 队列已满 → 管线内已弹过气泡，不重复提示。
    /// </summary>
    public void AdoptClipboardFromUser()
    {
        if (_vm == null) return;
        var app = Application.Current as App;
        var listener = app?.Listener;
        if (listener == null) return;

        var outcome = listener.AdoptCurrentClipboard();
        switch (outcome.Status)
        {
            case CaptureStatus.Captured:
            case CaptureStatus.AlreadyInQueue:
                if (IsVisible && outcome.Item != null)
                {
                    _vm.RevealItem(outcome.Item);
                    if (_vm.SelectedEntry != null)
                        ResultsList.ScrollIntoView(_vm.SelectedEntry);
                }
                else if (!IsVisible)
                {
                    string msg = outcome.Status == CaptureStatus.AlreadyInQueue
                        ? "剪贴板内容已在队列中"
                        : "已收编剪贴板内容到队列";
                    app!.Tray?.ShowTip(msg, BalloonIcon.Info);
                }
                break;

            case CaptureStatus.Empty:
                ShowAdoptTipThrottled("剪贴板为空，没有可收编的内容", BalloonIcon.Info);
                break;

            case CaptureStatus.TooLarge:
                ShowAdoptTipThrottled("图片超过 4096×4096 上限，未收编", BalloonIcon.Warning);
                break;

            case CaptureStatus.QueueFull:
            case CaptureStatus.ImageMemoryFull:
            case CaptureStatus.Suppressed:
                break; // 「队列已满」「图片内存已达上限」气泡管线内已弹；去重抑制属正常行为，不打扰
        }
    }

    /// <summary>收编气泡的 5 秒节流：按住 Ctrl+V 自动重复触发时不刷屏。</summary>
    private long _lastAdoptTipTicks;

    private void ShowAdoptTipThrottled(string text, BalloonIcon icon)
    {
        long now = Environment.TickCount64;
        if (now - _lastAdoptTipTicks < 5000) return;
        _lastAdoptTipTicks = now;
        (Application.Current as App)?.Tray?.ShowTip(text, icon);
    }

    /// <summary>
    /// 重新断言窗口置顶。
    /// WPF 的 Topmost 属性只在下发变化时设置一次 HWND_TOPMOST；之后若调用
    /// SetWindowLong 改写扩展样式，或被系统/其它程序调整过 Z 序，实际状态可能
    /// 与属性脱节——表现为"调出时在上面，点一下别的应用就被盖住"。
    /// 这里按当前 Topmost 偏好强制同步真实 HWND（不移动、不改尺寸、不激活）。
    /// </summary>
    private void EnsureTopmost()
    {
        if (!Topmost) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            Win32.SetWindowPos(hwnd, Constants.HWND_TOPMOST, 0, 0, 0, 0,
                Constants.SWP_NOMOVE | Constants.SWP_NOSIZE | Constants.SWP_NOACTIVATE);
        }
        catch
        {
            // 置顶失败不影响其它功能
        }
    }

    /// <summary>追加 WS_EX_NOACTIVATE：窗口接收鼠标点击但不被激活，目标应用保有焦点。</summary>
    private void ApplyNoActivate()
    {
        try
        {
            WindowFocus.ApplyNoActivate(new WindowInteropHelper(this).Handle);
            // SetWindowLong 改写扩展样式后重新断言置顶，避免实际 Z 序掉队
            EnsureTopmost();
        }
        catch
        {
            // 取句柄本身可能抛（窗口尚未 SourceInitialized）：不影响其它功能
        }
    }

    /// <summary>移除 WS_EX_NOACTIVATE 并强制激活窗口，让搜索框能接收键盘输入。</summary>
    private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (!_searchActive)
        {
            // 首次获焦：记录当前前台窗口（目标应用），后续点列表项粘贴时把焦点还给它
            _targetHwndBeforeSearch = WindowFocus.RecordForegroundExcluding(hwnd);
            _searchActive = true;
        }
        try
        {
            // 1. 摘掉 WS_EX_NOACTIVATE；改写扩展样式后重新断言置顶，防止实际 Z 序掉队
            WindowFocus.RemoveNoActivate(hwnd);
            EnsureTopmost();

            // 2. 跨进程强制激活窗口（集中实现在 WindowFocus）
            WindowFocus.ForceForeground(hwnd);
        }
        catch
        {
            // 失败不影响其他功能
        }
    }

    /// <summary>搜索框失焦后恢复 WS_EX_NOACTIVATE（点选粘贴不抢焦点的核心机制）。</summary>
    private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_searchActive) return;
        _searchActive = false;
        ApplyNoActivate(); // 加回 WS_EX_NOACTIVATE
        // 不在这里还原目标应用焦点：下一步可能是点列表项粘贴（由 RestoreTargetFocusBeforePaste 处理）
        // 若是其他场景（点主题按钮/Esc 等），目标应用焦点自然会在用户下次点击时切换
    }

    /// <summary>
    /// 点列表项粘贴前调用：把焦点交给目标应用，让 SendInput Ctrl+V 到达目标。
    /// 目标窗口选择优先级：当前前台窗口（用户调出 MultiCopy 后可能切换了目标）> _targetHwndBeforeSearch（调出时记录的）。
    /// 这样用户在调出 MultiCopy 后切换到网页粘贴时，不会误把焦点切回复制源软件。
    /// 调用后强制重置 _searchActive，确保下次搜索框 GotFocus 重新记录目标。
    /// 返回粘贴是否可执行：true=前台已就绪为预期目标；false=前台仍是 MultiCopy 自身
    /// （Ctrl+V 会发给自己，粘贴必然失败），调用方应跳过粘贴并保留该项待用户重试。
    /// </summary>
    private bool RestoreTargetFocusBeforePaste()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        // 优先使用当前前台窗口：用户调出 MultiCopy 后可能切换了粘贴目标（如切到网页对话框）。
        // 若仍用 _targetHwndBeforeSearch（记录的是调出 MultiCopy 时的前台窗口），会把焦点误切回复制源软件。
        IntPtr currentFg = Win32.GetForegroundWindow();
        if (currentFg != IntPtr.Zero && currentFg != hwnd)
        {
            _targetHwndBeforeSearch = currentFg;
        }

        IntPtr target = _targetHwndBeforeSearch;
        _searchActive = false; // 强制下次 GotFocus 重新记录目标应用
        ApplyNoActivate();     // 恢复 NOACTIVATE（粘贴后窗口回到不抢焦点状态）

        // 目标无效或已销毁（窗口被关闭后句柄悬空）：清零丢弃，
        // 仅当前台非自身时粘贴才可能送达
        if (target == IntPtr.Zero || target == hwnd || !Win32.IsWindow(target))
        {
            _targetHwndBeforeSearch = IntPtr.Zero;
            return Win32.GetForegroundWindow() != hwnd;
        }

        // 目标已是前台：完全跳过切换。AttachThreadInput 会短暂合并/重置两线程的
        // 输入状态，对已就绪的焦点是无谓扰动——曾导致紧随的 Ctrl+V 偶发无法
        // 到达目标（项已出队却没粘上，内容静默丢失）。
        if (Win32.GetForegroundWindow() == target)
        {
            _targetHwndBeforeSearch = IntPtr.Zero; // 粘贴目标已就绪，消费掉记录
            return true;
        }

        // 切换并轮询确认（上限 200ms）。失败时如实返回 false，让调用方保留该项待重试。
        bool ok = WindowFocus.SwitchToTargetAndVerify(target, 200);
        // 仅成功时消费记录；失败时保留 _targetHwndBeforeSearch，下次点击列表项
        // 自动重试切换——避免"一次失败后 target 被清零、前台仍是自身、后续点击
        // 恒返回 false"的软死循环（用户反复点击无反应）。
        if (ok) _targetHwndBeforeSearch = IntPtr.Zero;
        return ok;
    }

    // ---------- 条目：单击粘贴（普通项出队）/ 双击粘贴（置顶项保留） ----------
    private void Item_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;
        if (e.ChangedButton != MouseButton.Left) return;

        // 多选模式：单击只切换勾选，绝不触发粘贴出队
        if (_vm.IsMultiSelectMode)
        {
            _suppressNextClick = false;
            _dragItem = null;
            if (e.OriginalSource is DependencyObject d0 && FindAncestor<Button>(d0) != null) return;
            if (sender is FrameworkElement fe0 && fe0.DataContext is ClipboardItemRow row0)
                _vm.ToggleBatchItem(row0.Item);
            ClosePreview();
            e.Handled = true;
            return;
        }

        // 拖拽结束后的鼠标抬起不再触发粘贴
        if (_suppressNextClick)
        {
            _suppressNextClick = false;
            return;
        }

        // 点击落在图钉/删除按钮上时不处理
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null) return;
        if (sender is not FrameworkElement fe || fe.DataContext is not ClipboardItemRow row) return;

        var item = row.Item;
        // 置顶项的双击在 PreviewMouseLeftButtonDown 中处理，MouseUp 不再参与
        if (_vm.IsKeepAfterPaste(item)) return;

        // 普通项仅单击；双击的第二次抬起若穿透到下一行，用冷却窗口拦截
        if (e.ClickCount != 1) return;
        if (Environment.TickCount64 < _normalClickCooldownUntil) return;

        // 搜索框曾获焦时把焦点还给目标应用；前台未就绪时跳过粘贴并保留该项待重试
        if (!RestoreTargetFocusBeforePaste())
        {
            (Application.Current as App)?.Tray?.ShowPasteBlockedTip();
            return;
        }

        _normalClickCooldownUntil = Environment.TickCount64 + 300;
        ClosePreview(); // 鼠标粘贴即完成"看完再粘"，预览随条目出队关闭（键盘路径保留跟随下一项）
        _vm.PasteNormalItem(item);
    }

    // ---------- 拖拽导出：把条目拖到目标窗口或文件夹 ----------
    private void ItemDragStart(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.IsMultiSelectMode == true)
        {
            _dragItem = null; // 多选模式下不发起拖拽导出、也不响应置顶双击粘贴
            _suppressNextClick = false;
            return;
        }
        _suppressNextClick = false;
        _hoverPreviewTimer?.Stop(); // 按下即取消待触发的悬停预览

        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) != null)
        {
            _dragItem = null;
            return;
        }

        if (sender is FrameworkElement fe && fe.DataContext is ClipboardItemRow row)
        {
            // 置顶项：第二次按下（双击）直接粘贴并保留。
            // 用 PreviewMouseLeftButtonDown 的 ClickCount，避免第二次 MouseUp 被列表容器接管。
            if (e.ClickCount == 2 && _vm != null && _vm.IsKeepAfterPaste(row.Item))
            {
                _dragItem = null;
                e.Handled = true;
                if (!RestoreTargetFocusBeforePaste())
                {
                    (Application.Current as App)?.Tray?.ShowPasteBlockedTip();
                    return;
                }
                ClosePreview();
                _vm.PastePinnedItem(row.Item);
                return;
            }

            _dragStart = e.GetPosition(this);
            _dragItem = row.Item;
        }
        else
        {
            _dragItem = null;
        }
    }

    private void ItemDragMove(object sender, MouseEventArgs e)
    {
        if (_dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;

        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _dragItem;
        _dragItem = null;

        var data = BuildDragData(item);
        if (data == null) return;

        _suppressNextClick = true;
        DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Copy);
    }

    private static DataObject? BuildDragData(ClipboardItem item)
    {
        var data = new DataObject();
        switch (item)
        {
            case TextClipboardItem text:
                data.SetData(DataFormats.UnicodeText, text.Text);
                data.SetData(DataFormats.Text, text.Text);
                data.SetData(DataFormats.StringFormat, text.Text);
                // 附带 CF_HTML：部分 Web/Electron 输入框优先接受 text/html
                data.SetData(DataFormats.Html, BuildHtmlClipboard(text.Text));
                break;
            case ImageClipboardItem img:
                data.SetData(DataFormats.Bitmap, img.Image);
                string? path = SaveTempPng(img);
                if (path != null) data.SetData(DataFormats.FileDrop, new[] { path });
                break;
            default:
                return null;
        }
        return data;
    }

    /// <summary>
    /// 构造 CF_HTML 剪贴板字符串（含标准头部与 UTF-8 字节偏移）。
    /// 部分 Web/Electron 输入框优先接受 text/html 拖拽数据。
    /// </summary>
    private static string BuildHtmlClipboard(string text)
    {
        string escaped = System.Net.WebUtility.HtmlEncode(text)
            .Replace("\r\n", "<br>")
            .Replace("\n", "<br>")
            .Replace("\r", "<br>");

        string html = "<html><body><!--StartFragment--><div>" + escaped
                    + "</div><!--EndFragment--></body></html>";

        const string headerFormat =
            "Version:1.0\r\n" +
            "StartHTML:{0:D10}\r\n" +
            "EndHTML:{1:D10}\r\n" +
            "StartFragment:{2:D10}\r\n" +
            "EndFragment:{3:D10}\r\n";

        // 偏移量为 10 位定宽，头部长度恒定为 startHtml
        string probe = string.Format(headerFormat, 0, 0, 0, 0);
        int startHtml = Encoding.UTF8.GetByteCount(probe);
        int startFragment = startHtml + Encoding.UTF8.GetByteCount("<html><body><!--StartFragment-->");
        int endFragment = startFragment + Encoding.UTF8.GetByteCount("<div>" + escaped + "</div>");
        int endHtml = startHtml + Encoding.UTF8.GetByteCount(html);

        string header = string.Format(headerFormat, startHtml, endHtml, startFragment, endFragment);
        return header + html;
    }

    /// <summary>把图片写入临时 PNG，供拖到资源管理器等场景作为文件接收。</summary>
    private static string? SaveTempPng(ImageClipboardItem item)
    {
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MultiCopy", "drag");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, item.Id + ".png");
            if (!System.IO.File.Exists(path))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(item.Image));
                using var stream = System.IO.File.Create(path);
                encoder.Save(stream);
            }
            return path;
        }
        catch
        {
            return null;
        }
    }

    // ---------- 标签栏：滚轮横向滚动（溢出时） ----------
    private void TabScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 无横向溢出时不吞事件，让滚轮继续走默认路径
        if (TabScroll.ScrollableWidth <= 0) return;
        TabScroll.ScrollToHorizontalOffset(TabScroll.HorizontalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    /// <summary>新建分组后把标签栏滚到最右，让新分组标签出现在固定「＋」按钮左侧可见。</summary>
    private void AddGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        int before = _vm.Tabs.Count;
        _vm.CreateGroupCommand.Execute(null);
        // 取消/未新增分组时不滚动；新增后等布局更新完成再滚到最右
        if (_vm.Tabs.Count > before)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => TabScroll.ScrollToRightEnd()));
        }
    }

    // ---------- 标签栏：拖拽重排普通分组 ----------
    // 规则（与用户约定一致）：「全部」「置顶」等固定标签与置顶分组不可拖动也不可落放；
    // 仅普通分组标签可在普通分组区间内拖动重排。模式复用条目拖拽：
    // 按下记录起点 → 位移超系统阈值才发起 DoDragDrop → 置位抑制标记防止拖后误触发选中。
    private ClipboardTab? _tabDragItem;
    private Point _tabDragStart;
    private bool _suppressTabClick;

    private const string TabDragFormat = "MultiCopyTab";

    /// <summary>当前标签是否为可拖动/可落放的普通分组标签。</summary>
    private static bool IsMovableGroupTab(object? sender) =>
        sender is FrameworkElement fe
        && fe.DataContext is ClipboardTab { Kind: ClipboardTabKind.Group, Group.IsPinned: false };

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (_suppressTabClick)
        {
            // 拖拽结束后的鼠标抬起不再触发选中（下次按下时在 TabDragStart 复位）
            return;
        }
        if (sender is FrameworkElement fe && fe.DataContext is ClipboardTab tab)
            _vm.SelectTabCommand.Execute(tab);
    }

    private void TabDragStart(object sender, MouseButtonEventArgs e)
    {
        _tabDragItem = null;
        _suppressTabClick = false; // 每次按下先复位，防止上一次拖拽的残留标记吞掉本次点击

        if (_vm == null) return;
        if (sender is FrameworkElement fe && IsMovableGroupTab(fe))
        {
            _tabDragStart = e.GetPosition(this);
            _tabDragItem = (ClipboardTab)fe.DataContext;
        }
    }

    private void TabDragMove(object sender, MouseEventArgs e)
    {
        if (_tabDragItem == null || e.LeftButton != MouseButtonState.Pressed) return;

        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _tabDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _tabDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var tab = _tabDragItem;
        _tabDragItem = null;
        _suppressTabClick = true;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(TabDragFormat, tab), DragDropEffects.Move);
    }

    private void Tab_DragOver(object sender, DragEventArgs e)
    {
        // 只有普通分组标签接受落放：固定标签/置顶分组不改变顺序
        e.Effects = IsMovableGroupTab(sender) && e.Data.GetDataPresent(TabDragFormat)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Tab_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_vm == null) return;
        if (!IsMovableGroupTab(sender)) return;
        if (e.Data.GetData(TabDragFormat) is not ClipboardTab sourceTab) return;
        if (sender is not FrameworkElement fe || fe.DataContext is not ClipboardTab targetTab) return;

        // 光标落在目标左半侧=插到目标之前，右半侧=插到目标之后
        Point pos = e.GetPosition(fe);
        bool before = pos.X < fe.ActualWidth / 2;
        _vm.MoveGroup(sourceTab.Group!, targetTab.Group!, before);
    }

    // ---------- 条目预览：空格 / 悬停 两条路径共用（图像走大图预览窗，文本走侧边阅读卡） ----------
    /// <summary>开/关选中项预览（空格键路径）。预览窗不抢焦点，目标应用的键盘焦点不受影响。</summary>
    private void TogglePreview(ClipboardItem item)
    {
        if (_preview != null)
        {
            ClosePreview();
            return;
        }
        OpenPreview(item, openedByHover: false);
    }

    private static PreviewWindowBase CreatePreviewWindow(ClipboardItem item) => item switch
    {
        ImageClipboardItem => new ImagePreviewWindow(),
        _ => new TextPreviewWindow(),
    };

    /// <summary>
    /// 打开或更新预览窗。openedByHover=true 时预览跟随鼠标（移开内容行即延迟关闭，允许移入预览窗）；
    /// false 时空格/Esc 关闭，选择变化时跟随切换。
    /// anchorTop：垂直锚点（悬停=指针处，让预览贴着正在看的那一行；空格=null 落主窗顶部）。
    /// 每次都重新按槽位放置：图片尺寸、文本行数随条目变化，都不能挤进主窗口覆盖按钮。
    /// </summary>
    private void OpenPreview(ClipboardItem item, bool openedByHover, double? anchorTop = null)
    {
        // 鼠标在图像行与文本行之间切换时，关旧预览窗只关窗口本身，不能走 ClosePreview()
        // 把 _hoverItem 与悬停标记一并清掉——否则新窗会以“非悬停态”残留，移开鼠标也不关。
        if (_preview != null && !_preview.Supports(item))
            ClosePreviewWindowOnly();

        _previewOpenedByHover = openedByHover;

        if (_preview == null)
        {
            var win = CreatePreviewWindow(item);
            win.IsHoverPreview = openedByHover;
            win.SetContent(item);
            // 悬停模式：鼠标移入预览窗可细看；离开预览窗且不在内容行上时延迟关闭
            win.HoverExited += (_, _) => ScheduleHoverPreviewClose();
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_preview, win))
                {
                    _preview = null;
                    // 用户直接点预览卡右上角 X 关闭：复位悬停模式标记，避免后续误判
                    _previewOpenedByHover = false;
                }
            };
            _preview = win;
            win.PlaceNear(this, anchorTop);
            win.Show();
        }
        else
        {
            _preview.IsHoverPreview = openedByHover;
            _preview.SetContent(item);
            _preview.PlaceNear(this, anchorTop);
        }
    }

    /// <summary>
    /// 鼠标当前所在的屏幕 Y 坐标（DIP），作预览窗垂直锚点。
    /// PointToScreen 返回物理像素，进程为 PerMonitorV2，必须经 TransformFromDevice 转回 DIP。
    /// </summary>
    private double? GetMouseScreenTop()
    {
        try
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null) return null;
            var dip = source.CompositionTarget.TransformFromDevice.Transform(PointToScreen(Mouse.GetPosition(this)));
            return dip.Y;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>仅关闭当前预览窗口实例，不改动悬停状态与计时器（供跨类型换窗内部调用）。</summary>
    private void ClosePreviewWindowOnly()
    {
        var win = _preview;
        _preview = null;
        win?.Close();
    }

    /// <summary>关闭预览窗并复位悬停状态（Esc/空格、鼠标移开、粘贴、主窗口隐藏或关闭时调用）。</summary>
    private void ClosePreview()
    {
        _hoverPreviewTimer?.Stop();
        _hoverCloseTimer?.Stop();
        _hoverItem = null;
        _previewOpenedByHover = false;
        ClosePreviewWindowOnly();
    }

    // ---------- 条目行悬停预览（鼠标主路径，无需选中/焦点/键盘） ----------
    // 关键：不在行模板上挂 MouseEnter/Leave。队列每次变化都会 RebuildRows（Rows.Clear + 重填），
    // ListBox 的行容器（虚拟化 Recycling）被回收重建；鼠标静止时 WPF 不会给新容器补发
    // MouseEnter，且旧容器已脱离可视化树（IsMouseOver=false），计时器 Tick 的兜底校验
    // 会直接丢弃——表现为"复制几次后悬停预览失灵，要移开再移回才行"。
    // 改为在 ListBox 层按指针位置做命中测试：容器怎么重建都能重新识别到目标行。
    private DispatcherTimer? _hoverPreviewTimer;
    private DispatcherTimer? _hoverCloseTimer;
    private ClipboardItem? _hoverItem;
    private bool _previewOpenedByHover;
    private const int HoverPreviewDelayMs = 500;
    private const int HoverCloseDelayMs = 220;

    private void ResultsList_MouseMove(object sender, MouseEventArgs e)
    {
        // 按住鼠标（点选粘贴/拖拽导出）期间不预览；松开后由 MouseButtonUp 重新识别
        if (e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed)
        {
            ClearHoverTarget();
            return;
        }
        RefreshHoverFromPointer();
    }

    private void ResultsList_MouseLeave(object sender, MouseEventArgs e) => ClearHoverTarget();

    /// <summary>鼠标松开后重新识别悬停目标，覆盖"按下期间被抑制"的场景（点选/拖拽结束时）。</summary>
    private void ResultsList_PreviewMouseButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        Dispatcher.BeginInvoke(new Action(RefreshHoverFromPointer), DispatcherPriority.Input);
    }

    /// <summary>
    /// 按鼠标当前位置命中测试，更新悬停预览目标。鼠标不在内容行上时清空并延迟关闭悬停预览。
    /// </summary>
    private void RefreshHoverFromPointer()
    {
        if (_vm == null) return;
        if (!ResultsList.IsMouseOver)
        {
            ClearHoverTarget();
            return;
        }

        var item = HitTestPreviewItem(Mouse.GetPosition(ResultsList));
        if (item == null)
        {
            ClearHoverTarget();
            return;
        }

        _hoverCloseTimer?.Stop();
        if (ReferenceEquals(_hoverItem, item))
        {
            // 同一行：预览已打开则保持；未打开则确保计时器在跑（容器重建后恢复的关键）
            if (_preview != null) return;
            if (_hoverPreviewTimer?.IsEnabled != true) StartHoverTimer();
            return;
        }

        _hoverItem = item;
        if (_preview != null)
        {
            OpenPreview(item, openedByHover: true, anchorTop: GetMouseScreenTop()); // 预览已开：立即切换内容
            return;
        }
        StartHoverTimer();
    }

    /// <summary>
    /// 命中测试：指针下的元素向上找到内容行，返回其条目（文本或图片）。
    /// 行内交互控件（删除/置顶按钮等）不算预览目标：指针落在按钮上是"要操作"，
    /// 不是"要偷看"——若照样触发预览，预览窗会与按钮争抢指针（遮挡删除按钮）。
    /// </summary>
    private ClipboardItem? HitTestPreviewItem(Point p)
    {
        if (_vm?.IsMultiSelectMode == true) return null; // 多选勾选期间不弹悬停预览
        if (p.X < 0 || p.Y < 0 || p.X > ResultsList.ActualWidth || p.Y > ResultsList.ActualHeight)
            return null;

        var hit = ResultsList.InputHitTest(p) as DependencyObject;
        while (hit != null)
        {
            if (hit is ButtonBase) return null;
            if (hit is FrameworkElement fe && fe.DataContext is ClipboardItemRow row)
                return row.Item;
            hit = VisualTreeHelper.GetParent(hit);
        }
        return null;
    }

    private void StartHoverTimer()
    {
        _hoverPreviewTimer ??= CreateHoverPreviewTimer();
        _hoverPreviewTimer.Stop();
        _hoverPreviewTimer.Start();
    }

    private void ClearHoverTarget()
    {
        _hoverPreviewTimer?.Stop();
        _hoverItem = null;
        if (_previewOpenedByHover) ScheduleHoverPreviewClose();
    }

    private DispatcherTimer CreateHoverPreviewTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverPreviewDelayMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_hoverItem is not { } item) return;
            if (Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed) return;
            // 停留期间列表可能已重建 / 指针已移走：以当前命中结果为准，不依赖旧容器
            if (!ResultsList.IsMouseOver
                || !ReferenceEquals(HitTestPreviewItem(Mouse.GetPosition(ResultsList)), item)) return;
            OpenPreview(item, openedByHover: true, anchorTop: GetMouseScreenTop());
        };
        return timer;
    }

    /// <summary>
    /// 延迟关闭悬停预览：留给鼠标移入预览窗的时间，避免预览窗贴近主窗口时
    /// "移出内容行→立即关闭→指针落回内容行→重开"的闪烁。
    /// </summary>
    private void ScheduleHoverPreviewClose()
    {
        if (_preview == null || !_previewOpenedByHover) return;
        _hoverCloseTimer ??= CreateHoverCloseTimer();
        _hoverCloseTimer.Stop();
        _hoverCloseTimer.Start();
    }

    private DispatcherTimer CreateHoverCloseTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoverCloseDelayMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_preview == null || !_previewOpenedByHover) return;
            if (_preview.IsMouseOver) return; // 鼠标已移入预览窗：保持打开
            if (ResultsList.IsMouseOver
                && HitTestPreviewItem(Mouse.GetPosition(ResultsList)) != null) return; // 又回到内容行
            ClosePreview();
        };
        return timer;
    }

    // ---------- 多选批量操作菜单 / 普通项右键菜单 ----------

    private void RowContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 多选模式下屏蔽单项的删除/置顶等右键菜单，避免把批量操作和单项误操作混在一起
        if (_vm?.IsMultiSelectMode == true) e.Handled = true;
    }

    private void SelectAllVisibleBatch_Click(object sender, RoutedEventArgs e)
        => _vm?.SelectAllVisibleBatch();

    private void MoveBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || sender is not Button button) return;
        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
        };
        if (Application.Current != null)
            menu.Style = (Style)Application.Current.FindResource(typeof(ContextMenu));

        void AddTarget(string header, string? groupId)
        {
            var mi = new MenuItem { Header = header };
            // 延迟到菜单关闭后再移动并退出多选：避免点击瞬间折叠操作条上的 PlacementTarget，
            // 导致 ContextMenu 关闭时的焦点恢复落到已隐藏元素上
            mi.Click += (_, _) => Dispatcher.BeginInvoke(
                () => _vm.MoveCheckedBatchToGroup(groupId),
                System.Windows.Threading.DispatcherPriority.Background);
            menu.Items.Add(mi);
        }

        AddTarget("未分组（默认）", null);
        var normalGroups = _vm.Groups.Where(g => !g.IsPinned).ToList();
        if (normalGroups.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var g in normalGroups) AddTarget(g.Name, g.Id);
        }
        menu.IsOpen = true;
    }

    // 在 ContextMenu.Opened 时重建子菜单，实时反映当前分组列表。
    // 右键不触发 MouseLeftButtonDown，故不会触发粘贴——天然防误触。
    private void ItemContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is not ContextMenu ctxMenu) return;

        // 被右键的列表项（PlacementTarget.DataContext = ClipboardItemRow）
        if (ctxMenu.PlacementTarget is not FrameworkElement fe || fe.DataContext is not ClipboardItemRow row)
            return;

        var item = row.Item;

        // 找到"移动到分组…"MenuItem（第一个）
        MenuItem? moveMenu = null;
        foreach (var mi in ctxMenu.Items)
        {
            if (mi is MenuItem m && m.Header is string s && s.StartsWith("移动到分组"))
            {
                moveMenu = m;
                break;
            }
        }
        if (moveMenu == null) return;

        // 查询项当前所在分组（用于标记当前位置 + 禁用移到自身）
        string? currentGroupId = _vm.GetGroupIdOf(item);

        moveMenu.Items.Clear();

        // "未分组（默认）"选项
        var ungroupedItem = new MenuItem { Header = "未分组（默认）" };
        if (currentGroupId == null)
        {
            ungroupedItem.IsChecked = true;
            ungroupedItem.IsEnabled = false; // 已在未分组，无需移动
        }
        else
        {
            var capturedItem = item;
            ungroupedItem.Click += (_, _) => _vm.MoveItem(capturedItem, null);
        }
        moveMenu.Items.Add(ungroupedItem);

        // 普通分组（置顶分组不作为普通项移动目标：组内普通项不参与 Ctrl+V 出队且无法再通过菜单移出）
        var normalGroups = _vm.Groups.Where(g => !g.IsPinned).ToList();
        if (normalGroups.Count > 0)
        {
            moveMenu.Items.Add(new Separator());
            foreach (var g in normalGroups)
            {
                var groupItem = new MenuItem { Header = g.Name };
                if (g.Id == currentGroupId)
                {
                    groupItem.IsChecked = true;
                    groupItem.IsEnabled = false; // 已在此分组，无需移动
                }
                else
                {
                    var capturedItem = item;
                    var capturedGroupId = g.Id;
                    groupItem.Click += (_, _) => _vm.MoveItem(capturedItem, capturedGroupId);
                }
                moveMenu.Items.Add(groupItem);
            }
        }

        // 无任何分组时，子菜单只有"未分组"，整个菜单可禁用提示先建分组
        if (normalGroups.Count == 0)
        {
            moveMenu.ToolTip = "暂无可移入的普通分组（置顶分组不接收普通项），请先新建分组";
        }
        else
        {
            moveMenu.ToolTip = null;
        }
    }

    // ---------- 窗口状态持久化 ----------

    /// <summary>应用持久化的窗口位置/尺寸/置顶状态（在 Show 之前调用）。</summary>
    public void ApplyPersistedWindowState(SettingsStorageService.SettingsDto settings)
    {
        Topmost = settings.IsTopmost;

        if (settings.WindowLeft is not double left || settings.WindowTop is not double top)
            return;

        double width = settings.WindowWidth ?? Width;
        double height = settings.WindowHeight ?? Height;

        // 虚拟屏范围内收敛：从大屏保存的几何回到小屏时，保证标题栏仍可抓取
        double virtualLeft = SystemParameters.VirtualScreenLeft;
        double virtualTop = SystemParameters.VirtualScreenTop;
        double virtualWidth = SystemParameters.VirtualScreenWidth;
        double virtualHeight = SystemParameters.VirtualScreenHeight;
        double virtualRight = virtualLeft + virtualWidth;
        double virtualBottom = virtualTop + virtualHeight;

        // 虚拟屏范围内收敛：从大屏保存的几何回到小屏时，保证标题栏仍可抓取。
        // 预留边距，避免底部提示栏或右侧控件落到屏幕外。
        width = Math.Clamp(width, MinWidth, Math.Max(MinWidth, virtualWidth - 16));
        height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, virtualHeight - 48));
        left = Math.Clamp(left, virtualLeft, Math.Max(virtualLeft, virtualRight - width - 8));
        top = Math.Clamp(top, virtualTop, Math.Max(virtualTop, virtualBottom - height - 8));

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    /// <summary>保存窗口几何与置顶状态（最大化/最小化时保存还原边界）。</summary>
    private void SaveWindowState()
    {
        // 从未显示过（如 --minimized 静默启动后直接退出）时不写盘，避免覆盖有效位置
        if (!IsLoaded) return;

        Rect bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        // 未变化时不写盘：隐藏/显示到托盘是高频操作
        if (_hasSavedWindowState && bounds == _lastSavedBounds && Topmost == _lastSavedTopmost)
            return;

        _lastSavedBounds = bounds;
        _lastSavedTopmost = Topmost;
        _hasSavedWindowState = true;

        SettingsStorageService.Update(s =>
        {
            s.WindowLeft = bounds.Left;
            s.WindowTop = bounds.Top;
            s.WindowWidth = bounds.Width;
            s.WindowHeight = bounds.Height;
            s.IsTopmost = Topmost;
        });
    }

    /// <summary>托盘菜单切换窗口置顶并持久化。</summary>
    public void SetTopmost(bool value)
    {
        Topmost = value;
        // WPF 属性变更会下发一次 HWND_TOPMOST/HWND_NOTOPMOST；再断言一次确保真实 Z 序同步
        ApplyTopmostState(value);
        SettingsStorageService.Update(s => s.IsTopmost = value);
    }

    /// <summary>用户切换置顶后同步真实 HWND（开启时断言置顶，关闭时落回普通层）。</summary>
    private void ApplyTopmostState(bool value)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            Win32.SetWindowPos(hwnd,
                value ? Constants.HWND_TOPMOST : Constants.HWND_NOTOPMOST,
                0, 0, 0, 0,
                Constants.SWP_NOMOVE | Constants.SWP_NOSIZE | Constants.SWP_NOACTIVATE);
        }
        catch
        {
            // 忽略：不影响窗口基本功能
        }
    }

    // ---------- 关闭→最小化到托盘（除非强制退出） ----------
    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        var app = Application.Current as App;
        if (app != null && !app.ForceExit)
        {
            e.Cancel = true;
            ClosePreview();
            Hide(); // 最小化到托盘（Hide 内部会保存窗口状态）
        }
        else
        {
            ClosePreview();
            SaveWindowState();
        }
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        while (d != null && d is not T)
            d = VisualTreeHelper.GetParent(d);
        return d as T;
    }
}
