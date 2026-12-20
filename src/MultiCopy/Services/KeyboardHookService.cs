using System.Runtime.InteropServices;
using MultiCopy.Models;
using MultiCopy.Native;
using MultiCopy.State;

namespace MultiCopy.Services;

/// <summary>
/// 全局低级键盘钩子（WH_KEYBOARD_LL）。
/// 队列粘贴模式开启时，拦截 Ctrl+V：把队首写入剪贴板后放行原按键，
/// 目标应用读到的就是队首文本。Shift 按下=逃生口（不拦截，普通粘贴）。
/// 出队范围由 AppState.ActiveGroupId 决定：选中分组=仅该分组；未选中=全局 FIFO。
///
/// 回调运行在系统输入路径上，有两条硬约束：绝不外泄异常（这次按键会丢），
/// 绝不做耗时操作（受 LowLevelHooksTimeout 约束，超时会被系统静默摘钩）。
/// 被摘钩后 Ctrl+V 队列粘贴会全部失效且毫无提示，因此另有自检，见 <see cref="EnsureAlive"/>。
/// </summary>
public sealed class KeyboardHookService : IDisposable
{
    private readonly ClipboardQueue _queue;
    private readonly ClipboardService _clipboard;
    private readonly ImageEncodeCache _imageCache;
    private readonly AppState _state = AppState.Instance;
    private IntPtr _hook = IntPtr.Zero;
    private IntPtr _mcHwnd; // 主窗口句柄：MC 前台时 Ctrl+V 语义切换为「收编」
    private LowLevelKeyboardProc? _proc; // 必须保持委托引用，防止 GC 回收导致钩子失效

    /// <summary>钩子最近一次收到按键事件的时间（Tick64），0=安装后从未收到。钩子自检的心跳依据。</summary>
    private long _lastKeyTicks;

    /// <summary>上一次重装钩子的时间。重装失败后据此节流，不至于之后每次按键都重试并刷日志。</summary>
    private long _lastReinstallTicks;

    /// <summary>
    /// 自检判定的静默上限。调用方保证在"用户确实刚按了键"的时刻调用自检，所以钩子若还活着，
    /// 心跳必然就是刚刚；超过这个值仍无心跳即视为失效。阈值放宽到秒级是为了容忍界面线程繁忙
    /// 导致消息积压——误判的代价只是多装一次钩子，无害。
    /// </summary>
    internal const long HookSilenceLimitMs = 2000;

    private const long ReinstallRetryIntervalMs = 30_000;

    /// <summary>
    /// 主窗口前台时按下 Ctrl+V（无 Shift）触发。钩子回调内只吞键不干活，
    /// 实际收编由订阅方（App → MainWindow.AdoptClipboardFromUser）在 UI 线程执行。
    /// </summary>
    internal event EventHandler? AdoptRequested;

    internal KeyboardHookService(ClipboardQueue queue, ClipboardService clipboard, ImageEncodeCache imageCache)
    {
        _queue = queue;
        _clipboard = clipboard;
        _imageCache = imageCache;
    }

    public void Start(IntPtr hwnd)
    {
        _mcHwnd = hwnd;
        if (_hook != IntPtr.Zero) return;
        Install();
    }

    public void Stop()
    {
        if (_hook == IntPtr.Zero) return;
        Win32.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private bool Install()
    {
        _proc = HookCallback;
        IntPtr hMod = Win32.GetModuleHandle(null);
        _hook = Win32.SetWindowsHookEx(Constants.WH_KEYBOARD_LL, _proc, hMod, 0);
        _lastKeyTicks = 0;
        if (_hook == IntPtr.Zero)
        {
            // 以前这里失败了是静默的：队列粘贴不生效，却没有任何线索
            AppLog.Error($"键盘钩子安装失败（Win32 错误码 {Marshal.GetLastWin32Error()}）：队列粘贴将不生效");
            return false;
        }
        return true;
    }

    // ---------- 钩子自检 ----------

    /// <summary>
    /// 钩子是否需要重装。低级钩子回调一旦超时（LowLevelHooksTimeout，默认 300ms），系统会把它
    /// **静默摘除**——此后 Ctrl+V 全部失效、没有任何提示，直到重启程序。
    /// 判定依据：调用时刻是"用户确实刚按了键"（全局热键触发、本窗口收到按键），
    /// 钩子若还活着，这些按键必然已经先经过了 HookCallback、刷新了心跳；近期却一个事件都没收到，
    /// 就说明它已经不在了。独立成纯函数便于测试。
    /// </summary>
    /// <param name="installed">钩子句柄是否有效。</param>
    /// <param name="lastKeyTicks">最近一次心跳时间，0=从未收到。</param>
    /// <param name="nowTicks">当前时间。</param>
    internal static bool NeedsReinstall(bool installed, long lastKeyTicks, long nowTicks)
        => !installed || lastKeyTicks == 0 || nowTicks - lastKeyTicks > HookSilenceLimitMs;

    /// <summary>
    /// 钩子自检：失效则重装，返回当前是否可用。只在"用户确实刚按了键"的时刻调用才有意义
    /// （否则一次都没收到按键是正常的，会被误判）——调用点：全局热键触发、各窗口收到按键。
    /// 误判的代价只是多重装一次钩子。
    /// </summary>
    internal bool EnsureAlive()
    {
        long now = Environment.TickCount64;
        if (!NeedsReinstall(_hook != IntPtr.Zero, _lastKeyTicks, now)) return true;

        // 刚装失败不久：别每次按键都重试、反复写同一条日志
        if (_hook == IntPtr.Zero && now - _lastReinstallTicks < ReinstallRetryIntervalMs) return false;

        _lastReinstallTicks = now;
        bool wasInstalled = _hook != IntPtr.Zero;
        Stop();
        bool ok = Install();
        if (ok) AppLog.Warn(wasInstalled
            ? "键盘钩子已失效（应收到按键时却无心跳），已重新安装"
            : "键盘钩子此前安装失败，已重新安装成功");
        else AppLog.Error($"键盘钩子失效，且重新安装失败（Win32 错误码 {Marshal.GetLastWin32Error()}）");
        return ok;
    }

    // ---------- 回调 ----------

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0
            || (wParam != (IntPtr)Constants.WM_KEYDOWN && wParam != (IntPtr)Constants.WM_SYSKEYDOWN))
        {
            return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // 心跳：必须先于任何提前返回记录，它是自检判断"钩子还活着"的唯一依据
        _lastKeyTicks = Environment.TickCount64;

        try
        {
            return HandleKeyDown(lParam) ?? Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            // 这里绝不能让异常外泄：这是系统输入路径，外泄会让这次按键丢失，
            // 回调也会以失败告终、白白消耗钩子的时间预算
            AppLog.Error("键盘钩子处理按键时出错（按键已放行）", ex);
            return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
        }
    }

    /// <summary>处理一次按键按下。返回非 null 表示吞掉该按键（返回值即钩子结果）；null 表示放行。</summary>
    private IntPtr? HandleKeyDown(IntPtr lParam)
    {
        var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        int vk = kb.VkCode;
        bool ctrl = (Win32.GetKeyState(Constants.VK_CONTROL) & 0x8000) != 0;
        bool shift = (Win32.GetKeyState(Constants.VK_SHIFT) & 0x8000) != 0;

        // 全局记录复制键：监听器据此区分"用户有意重复复制同一内容"与
        // "应用伪影重播"（Word 回车后重广播等，无键盘信号）——见 CaptureText。
        // 终端里 Ctrl+C 是中断不是复制：记录了也无妨，时间戳只在
        // "同内容剪贴板更新紧随其后"时才被消费。
        // LLKHF_INJECTED 把「用户实按」与「划词助手注入」分开：注入键不算复制意图，
        // 反而要开启一段采集抑制窗口（见 AppState.RecordCopyKey）。
        if (ctrl && (vk == Constants.VK_C || vk == Constants.VK_INSERT))
        {
            bool injected = (kb.Flags & Constants.LLKHF_INJECTED) != 0;
            _state.RecordCopyKey(injected);
            System.Diagnostics.Debug.WriteLine($"[Hook] 复制键 vk=0x{vk:X2} injected={injected}");
        }

        // 自己用 SendInput 模拟的 Ctrl+V，放行不拦截（防重入）
        if (_state.IsSimulatingPaste)
        {
            return null;
        }

        // MC 自己是前台：Ctrl+V 不出队（修掉在搜索框打字时按 Ctrl+V 误消耗队首的暗坑），
        // 语义改为「收编剪贴板当前内容」，与 ⋯ / 托盘 / 工具栏入口汇入同一管线。
        // 与队列粘贴模式、监控开关无关：用户在本窗口按键是显式意图。
        // 回调内只做一次前台比较，收编动作 BeginInvoke 到钩子返回后执行（不占超时预算）；
        // 返回 1 吞掉按键，避免搜索框再收到一次普通粘贴。
        // Shift+Ctrl+V 不进此分支：保持普通粘贴（往搜索框粘贴过滤词）。
        if (vk == Constants.VK_V && ctrl && !shift)
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg == _mcHwnd)
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    () => AdoptRequested?.Invoke(this, EventArgs.Empty),
                    System.Windows.Threading.DispatcherPriority.Send);
                return (IntPtr)1;
            }
        }

        if (vk == Constants.VK_V && ctrl && _state.ModeOn && _state.IsMonitoring && !shift)
        {
            // 范围由活动分组决定：选中分组=仅该分组出队；未选中=全局 FIFO。
            // Peek 返回 null（活动分组空 或 全队列空）时不写剪贴板，放行原按键
            // → 目标应用粘贴当前剪贴板内容（降级为普通粘贴，不消耗其他分组）。
            var head = _queue.Peek(_state.ActiveGroupId);
            if (head != null)
            {
                bool writeOk;
                switch (head)
                {
                    case TextClipboardItem textItem:
                        // 追加前后缀内容和序号（通过 AppState.BuildPasteText 统一拼接，图片项不追加）
                        string textToPaste = _state.BuildPasteText(textItem.Text);
                        // 缩窄锁等待预算：本回调运行在低级键盘钩子里，整体耗时受
                        // LowLevelHooksTimeout（默认 300ms）约束，超时会导致系统输入卡顿
                        // 甚至钩子被摘除。150ms 远超正常争用耗时，又给最坏情况留出余量。
                        writeOk = _clipboard.SetClipboardTextSync(textToPaste, 150);
                        // 记录粘贴文本：目标应用可能把刚粘贴的内容写回剪贴板
                        // （资源管理器重命名框），监听器据此识别回音不采集
                        if (writeOk) _state.RecordPastedText(textToPaste);
                        break;
                    case ImageClipboardItem imgItem:
                        // 图片路径绝不能在钩子回调里做 O(W×H) 编码：LowLevelHooksTimeout 默认
                        // 300ms，超时会拖慢全系统输入并可能被系统静默摘钩（此后 Ctrl+V 失效）。
                        // 正常情况队首图片已在入队/出队时完成后台预编码，此处只剩 memcpy 级写入。
                        writeOk = WriteImageForHook(imgItem);
                        // 图片写失败：清空剪贴板（避免粘出上一条文本）
                        if (!writeOk) _clipboard.ClearClipboard();
                        break;
                    default:
                        writeOk = false;
                        break;
                }
                if (writeOk)
                {
                    // 写剪贴板成功（IsWritingClipboard 已在内部置位）→ 乐观出队
                    _queue.Dequeue(_state.ActiveGroupId);
                }
            }
            // 无论成功失败都放行原按键：
            //  成功 → 目标应用粘贴队首；失败 → 目标应用粘贴当前剪贴板（文本降级）或空（图片清空）
        }
        return null;
    }

    /// <summary>
    /// 在钩子回调的时间预算内把图片写入剪贴板。
    ///
    /// 分层策略（按代价从低到高）：
    /// 1. 缓存命中（正常路径）：PNG 与 CF_DIB 都已算好，写入只剩两次 GlobalAlloc + memcpy。
    /// 2. 缓存未命中（刚采集就立刻 Ctrl+V，窗口约 1 秒）：只同步生成 CF_DIB——纯内存拷贝
    ///    （实测 4096² 约 40ms），PNG 压缩才是耗时大头（约 160ms）；同时排队后台补全缓存。
    ///    DIB 已被 Office / 画图 / 资源管理器 / 浏览器等绝大多数目标支持，降级影响可控。
    /// 3. 编码失败：返回 false，由调用方清空剪贴板并**不出队**（条目保留可重试）。
    /// </summary>
    private bool WriteImageForHook(ImageClipboardItem item)
    {
        if (_imageCache.TryGet(item, out var encoded))
            return _clipboard.SetClipboardImageEncodedSync(encoded, 150);

        _imageCache.Prefetch(item); // 后台补全，下次粘贴走缓存
        var dib = ImageEncoding.EncodeDib(item.Image);
        if (dib == null) return false;
        return _clipboard.SetClipboardImageEncodedSync(new EncodedImage { Dib = dib }, 150);
    }

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
