using MultiCopy.Infrastructure;

namespace MultiCopy.State;

/// <summary>前缀序号格式。</summary>
public enum PrefixSequenceFormat
{
    /// <summary>纯数字：1, 2, 3</summary>
    Plain,
    /// <summary>补零两位：01, 02, 03</summary>
    ZeroPadded,
    /// <summary>带括号：(1), (2), (3)</summary>
    Parenthesized,
    /// <summary>带点：1., 2., 3.</summary>
    Dotted,
    /// <summary>带顿号：1、 2、 3、</summary>
    Dunhao,
}

/// <summary>前缀序号与前缀内容的位置关系。</summary>
public enum PrefixSequencePosition
{
    /// <summary>序号在前缀内容之后：前缀+序号+正文</summary>
    AfterPrefix,
    /// <summary>序号在前缀内容之前：序号+前缀+正文</summary>
    BeforePrefix,
}

/// <summary>
/// 全局可变状态（单例）。跨服务共享的标志位与模式开关。
/// 所有字段均由 UI 线程访问（钩子回调/剪贴板消息/UI 事件同线程），volatile 足够。
/// </summary>
public sealed class AppState
{
    public static AppState Instance { get; } = new();

    /// <summary>普通队列容量上限默认值。可在设置对话框修改（允许范围见 Min/MaxQueueItems）。</summary>
    public const int DefaultMaxQueueItems = 30;
    /// <summary>队列容量允许的下限。</summary>
    public const int MinQueueItems = 5;
    /// <summary>队列容量允许的上限。</summary>
    public const int MaxQueueItemsLimit = 200;

    /// <summary>
    /// 图片内存预算的默认值：所有在内存中的图片（含置顶 / 分组）的像素字节总量上限，512MB。
    /// 图片以全尺寸像素常驻内存，只按条数限不住体积——默认 30 条若都是 4K 截图就是约 1GB。
    /// 粗算：2560×1600 的全屏截图约 12–16MB，512MB 够放三十多张；把队列容量调大时它才是真正的护栏。
    /// </summary>
    public const long DefaultImageMemoryBudgetBytes = 512L * 1024 * 1024;

    /// <summary>
    /// 粘贴回音抑制窗口（毫秒）。队列粘贴后，目标应用可能把刚粘贴的内容
    /// 写回剪贴板（典型：资源管理器新建文件夹的重命名编辑框），窗口内相同文本不采集。
    /// 5 秒覆盖"粘贴→重命名提交"的连续操作，又不至于误伤后续真正的同文本复制。
    /// </summary>
    public const int PasteEchoWindowMs = 5000;

    /// <summary>单条采集文本上限（防超大文本拖慢）。监听截断与回音记录共用同一标准。</summary>
    public const int MaxItemLength = 100_000;

    private volatile bool _modeOn;
    private volatile bool _isMonitoring = true; // 默认开启监控
    private bool _keepMonitoringWhileHidden;    // "后台采集"一次性例外（不持久化）
    private string? _activeGroupId;
    private int _maxQueueItems = DefaultMaxQueueItems; // 普通队列容量上限
    private string _pastePrefix = string.Empty; // 粘贴前缀内容（空=无前缀）
    private string _pasteSuffix = string.Empty; // 粘贴后缀内容（空=无后缀）
    private bool _isPastePrefixEnabled;         // true=启用前缀
    private bool _isPasteSuffixEnabled;         // true=启用后缀
    private int _prefixSequenceStart = 1;       // 序号起始值
    private int _prefixSequenceCurrent = 1;     // 当前序号（每次粘贴后递增）
    private bool _isPrefixSequenceEnabled;      // true=启用序号自增
    private PrefixSequenceFormat _prefixSequenceFormat = PrefixSequenceFormat.Plain;
    private PrefixSequencePosition _prefixSequencePosition = PrefixSequencePosition.AfterPrefix;

    /// <summary>队列粘贴模式开关：开启时 Ctrl+V 自动出队；关闭时 Ctrl+V 普通粘贴。</summary>
    public bool ModeOn
    {
        get => _modeOn;
        set
        {
            if (_modeOn == value) return;
            _modeOn = value;
            ModeChanged?.Invoke(this, value);
        }
    }

    /// <summary>
    /// 剪贴板监控开关：关闭时不采集剪贴板、不拦截 Ctrl+V（完全静默待机）。
    /// 由 ViewModel 设置，ClipboardListenerService 和 KeyboardHookService 读取。
    /// </summary>
    public bool IsMonitoring
    {
        get => _isMonitoring;
        set
        {
            if (_isMonitoring == value) return;
            _isMonitoring = value;
            MonitoringChanged?.Invoke(this, value);
        }
    }

    /// <summary>
    /// 隐藏窗口时是否保留监控（"后台采集"一次性动作置位）。
    ///
    /// 背景：窗口隐藏即停采是为了避免日常复制粘贴被拦截，但这个默认规则会挡住
    /// "边截图边收集、界面不入镜"的场景（窗口可见就会被截进画面）。
    /// 该标记只被 MainWindow.IsVisibleChanged 的**隐藏**分支读取；窗口重新显示时立即复位，
    /// 因此它表达的是"本次收起窗口别关监控"，而不是一个会忘记关闭的常驻模式。
    ///
    /// 刻意不持久化：重启回到"隐藏即停采"的安全默认。
    /// </summary>
    public bool KeepMonitoringWhileHidden
    {
        get => _keepMonitoringWhileHidden;
        set
        {
            if (_keepMonitoringWhileHidden == value) return;
            _keepMonitoringWhileHidden = value;
            KeepMonitoringWhileHiddenChanged?.Invoke(this, value);
        }
    }

    /// <summary>
    /// 当前活动分组 Id（null=未分组/默认）。新复制内容归入此分组。
    /// 由 ViewModel 设置，ClipboardListenerService 读取。
    /// </summary>
    public string? ActiveGroupId
    {
        get => _activeGroupId;
        set
        {
            if (_activeGroupId == value) return;
            _activeGroupId = value;
            ActiveGroupChanged?.Invoke(this, value);
        }
    }

    /// <summary>
    /// 普通队列容量上限（含未分组+所有分组）。超出后不再采集，并提示用户清理。
    /// 由启动加载与设置对话框设置；Setter 夹取到 [MinQueueItems, MaxQueueItemsLimit]。
    /// 注意：调小容量不清理已超量的存量条目，仅暂停采集，待用户删到上限以内自动恢复。
    /// </summary>
    public int MaxQueueItems
    {
        get => _maxQueueItems;
        set
        {
            int v = Math.Clamp(value, MinQueueItems, MaxQueueItemsLimit);
            if (_maxQueueItems == v) return;
            _maxQueueItems = v;
            QueueCapacityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 图片内存预算：所有在内存中的图片的像素字节总量达到它之后，不再采集新图片并气泡提示
    /// （见 ClipboardListenerService.CaptureImage）。置顶 / 分组里的图片同样计入——它们一样占内存。
    /// 不静默淘汰已复制的内容：悄悄弄丢用户刚复制的东西，比明说"放不下了"更糟。
    /// </summary>
    public long MaxImageMemoryBytes { get; set; } = DefaultImageMemoryBudgetBytes;

    /// <summary>
    /// 粘贴前缀内容（空字符串=无前缀）。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。
    /// 文本粘贴时仅当 IsPastePrefixEnabled 为 true 才追加到开头；图片粘贴不追加。
    /// </summary>
    public string PastePrefix
    {
        get => _pastePrefix;
        set
        {
            var v = value ?? string.Empty;
            if (_pastePrefix == v) return;
            _pastePrefix = v;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 粘贴后缀内容（空字符串=无后缀）。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。
    /// 文本粘贴时仅当 IsPasteSuffixEnabled 为 true 才追加到末尾；图片粘贴不追加。
    /// </summary>
    public string PasteSuffix
    {
        get => _pasteSuffix;
        set
        {
            var v = value ?? string.Empty;
            if (_pasteSuffix == v) return;
            _pasteSuffix = v;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>是否启用粘贴前缀。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。</summary>
    public bool IsPastePrefixEnabled
    {
        get => _isPastePrefixEnabled;
        set
        {
            if (_isPastePrefixEnabled == value) return;
            _isPastePrefixEnabled = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>是否启用粘贴后缀。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。</summary>
    public bool IsPasteSuffixEnabled
    {
        get => _isPasteSuffixEnabled;
        set
        {
            if (_isPasteSuffixEnabled == value) return;
            _isPasteSuffixEnabled = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>序号起始值（默认 1）。由设置对话框设置，重置序号时回到此值。</summary>
    public int PrefixSequenceStart
    {
        get => _prefixSequenceStart;
        set
        {
            if (_prefixSequenceStart == value) return;
            _prefixSequenceStart = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>当前序号值。每次粘贴后递增，不触发 PasteSettingsChanged（运行时变化不刷新 UI）。</summary>
    public int PrefixSequenceCurrent
    {
        get => _prefixSequenceCurrent;
        set => _prefixSequenceCurrent = value;
    }

    /// <summary>是否启用前缀序号自增。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。</summary>
    public bool IsPrefixSequenceEnabled
    {
        get => _isPrefixSequenceEnabled;
        set
        {
            if (_isPrefixSequenceEnabled == value) return;
            _isPrefixSequenceEnabled = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>序号格式。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。</summary>
    public PrefixSequenceFormat PrefixSequenceFormat
    {
        get => _prefixSequenceFormat;
        set
        {
            if (_prefixSequenceFormat == value) return;
            _prefixSequenceFormat = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>序号与前缀内容的位置关系。由设置对话框设置，PasteExecutor 和 KeyboardHookService 读取。</summary>
    public PrefixSequencePosition PrefixSequencePosition
    {
        get => _prefixSequencePosition;
        set
        {
            if (_prefixSequencePosition == value) return;
            _prefixSequencePosition = value;
            PasteSettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>递增当前序号（每次粘贴后调用）。</summary>
    public void IncrementPrefixSequence() => _prefixSequenceCurrent++;

    /// <summary>重置当前序号到起始值。</summary>
    public void ResetPrefixSequence() => _prefixSequenceCurrent = _prefixSequenceStart;

    /// <summary>
    /// 构建粘贴文本：按启用状态拼接前缀+序号+正文+后缀。
    /// 序号仅在前缀启用且序号自增启用时生效；每次调用后递增序号。
    /// 供 PasteExecutor 和 KeyboardHookService 共用，避免重复逻辑。
    /// </summary>
    public string BuildPasteText(string text)
    {
        string prefix = _isPastePrefixEnabled ? _pastePrefix : string.Empty;
        string suffix = _isPasteSuffixEnabled ? _pasteSuffix : string.Empty;

        if (!_isPastePrefixEnabled || !_isPrefixSequenceEnabled)
            return prefix + text + suffix;

        string seq = SequenceFormatter.Format(_prefixSequenceCurrent, _prefixSequenceFormat);
        string fullPrefix = _prefixSequencePosition == PrefixSequencePosition.BeforePrefix
            ? seq + prefix
            : prefix + seq;
        IncrementPrefixSequence();
        return fullPrefix + text + suffix;
    }

    /// <summary>
    /// 防自身复制回环：我们主动写剪贴板前置位，WM_CLIPBOARDUPDATE 处理后清位。
    /// </summary>
    public volatile bool IsWritingClipboard;

    /// <summary>
    /// 最近一次全局复制键（Ctrl+C / Ctrl+Insert）的 TickCount64，0=从未。
    /// 由键盘钩子写入、监听器读取：同内容重复入队时，以此区分"用户有意重复复制"
    /// （放行）与"应用伪影重播"（如 Word 回车后重广播，继续去重，见 ClipboardListenerService）。
    /// 写读双方同在 UI 线程（钩子回调与剪贴板消息同线程调度），无需 volatile/锁。
    /// </summary>
    public long LastCopyHotkeyTicks;

    /// <summary>
    /// 最近一次「程序注入」的复制键（Ctrl+C / Ctrl+Insert）的 TickCount64，0=从未。
    ///
    /// 划词助手（豆包 / 夸克 / 千问等）读不到选区时会降级走剪贴板：备份原剪贴板 → 注入一次
    /// Ctrl+C → 读取 → 还原。用户在 Word 里只是「选中」文字，这两步写入就会把选中的内容
    /// 送进队列——用户从未复制过任何东西。
    ///
    /// 判定依据是按键来源而非内容：注入的 Ctrl+C 带 <c>LLKHF_INJECTED</c>，物理按键不带。
    /// 写读双方同在 UI 线程（钩子回调与剪贴板消息同线程调度），无需 volatile/锁。
    /// </summary>
    public long LastInjectedCopyKeyTicks;

    /// <summary>
    /// 注入式复制键之后的采集抑制窗口（毫秒）。
    /// 需覆盖划词助手的完整「注入复制 → 读取 → 还原」时序（实测百毫秒量级），
    /// 取 1200ms 留足余量；真实按键会立即解除窗口，不会吞掉紧随其后的正常复制。
    /// </summary>
    public const int InjectedCopySuppressWindowMs = 1200;

    /// <summary>
    /// 是否过滤程序注入的复制键（默认开启）。
    /// 关闭场景：远程桌面（RDP / TeamViewer 等）的输入本身即被系统标记为注入，
    /// 开启后这些环境下用户实按的 Ctrl+C 会被误判为划词助手而漏采集。
    /// </summary>
    public bool IgnoreInjectedCopy { get; set; } = true;

    /// <summary>
    /// 记录一次复制键按下。injected=true 表示该按键由程序注入而非用户实按。
    /// 注入键不构成「用户有意复制」的证据（v8.3 的重复入队放行不再对它生效），
    /// 并开启一段采集抑制窗口。
    /// </summary>
    public void RecordCopyKey(bool injected)
    {
        long now = Environment.TickCount64;
        if (injected)
        {
            LastInjectedCopyKeyTicks = now;
            return;
        }
        LastCopyHotkeyTicks = now;
        // 真实按键立即解除抑制：用户紧接着的正常复制不该被上一段划词残留的窗口吞掉
        LastInjectedCopyKeyTicks = 0;
    }

    /// <summary>当前是否处于「程序注入的复制」抑制窗口内（该窗口内的剪贴板变化不应采集）。</summary>
    public bool IsInInjectedCopyWindow(long now)
        => IgnoreInjectedCopy
           && LastInjectedCopyKeyTicks != 0
           && now - LastInjectedCopyKeyTicks < InjectedCopySuppressWindowMs;

    /// <summary>
    /// 防钩子重入：PasteExecutor 用 SendInput 模拟 Ctrl+V 时置位，钩子检测到则放行不拦截。
    /// </summary>
    public volatile bool IsSimulatingPaste;

    /// <summary>
    /// 最近若干次队列粘贴写入剪贴板的文本（含前后缀拼接结果，按 MaxItemLength 截断）。
    /// 由 KeyboardHookService（Ctrl+V 路径）和 PasteExecutor（点选路径）在写剪贴板成功后记录，
    /// ClipboardListenerService 用于识别"粘贴回音"（目标应用把刚粘贴的内容写回剪贴板）。
    /// 用小集合而非单槽位：交错粘贴（重命名框悬置未提交 + 中途另一次队列粘贴）时，
    /// 单槽位会被覆盖导致早先的回音漏抑制。仅 UI 线程读写，无需锁。
    /// </summary>
    private readonly List<(string Text, long Ticks)> _recentPastes = new(8);

    /// <summary>记录一次队列粘贴写入剪贴板的文本（供回音抑制判定）。</summary>
    public void RecordPastedText(string text)
    {
        // 与监听侧截断标准一致，保证回音比对逐字节匹配
        if (text.Length > MaxItemLength) text = text.Substring(0, MaxItemLength);
        long now = Environment.TickCount64;
        // 清理过期记录
        _recentPastes.RemoveAll(p => now - p.Ticks >= PasteEchoWindowMs);
        _recentPastes.Add((text, now));
        // 容量上限：只保留最近 8 条，防无界增长
        if (_recentPastes.Count > 8) _recentPastes.RemoveRange(0, _recentPastes.Count - 8);
    }

    /// <summary>判定剪贴板文本是否为粘贴回音（与最近一次队列粘贴内容相同且在窗口内）。</summary>
    public bool IsPasteEcho(string text)
    {
        long now = Environment.TickCount64;
        foreach (var p in _recentPastes)
        {
            if (p.Text == text && now - p.Ticks < PasteEchoWindowMs) return true;
        }
        return false;
    }

    /// <summary>模式变化通知（oldValue→newValue）。</summary>
    public event EventHandler<bool>? ModeChanged;

    /// <summary>监控开关变化通知（newValue）。</summary>
    public event EventHandler<bool>? MonitoringChanged;

    /// <summary>"后台采集"例外开关变化通知（newValue），供托盘刷新提示文案。</summary>
    public event EventHandler<bool>? KeepMonitoringWhileHiddenChanged;

    /// <summary>活动分组变化通知（newGroupId，null=切回未分组）。</summary>
    public event EventHandler<string?>? ActiveGroupChanged;

    /// <summary>粘贴前后缀设置变化通知（任意相关字段变化时触发）。</summary>
    public event EventHandler? PasteSettingsChanged;

    /// <summary>队列已满通知（ClipboardListenerService 触发，TrayIconService 订阅显示气泡）。</summary>
    public event EventHandler? QueueFullNotification;

    /// <summary>队列容量上限变化通知（设置对话框确定后触发，主界面刷新 n/N 显示）。</summary>
    public event EventHandler? QueueCapacityChanged;

    /// <summary>图片内存达到预算通知（ClipboardListenerService 触发，TrayIconService 订阅显示气泡）。</summary>
    public event EventHandler? ImageMemoryFullNotification;

    /// <summary>触发队列已满通知。</summary>
    public void NotifyQueueFull() => QueueFullNotification?.Invoke(this, EventArgs.Empty);

    /// <summary>触发图片内存达到预算通知。</summary>
    public void NotifyImageMemoryFull() => ImageMemoryFullNotification?.Invoke(this, EventArgs.Empty);
}
