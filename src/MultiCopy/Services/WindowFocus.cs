using System.Diagnostics;
using MultiCopy.Native;

namespace MultiCopy.Services;

/// <summary>
/// 「不抢焦点」窗口族的焦点操作集中实现。
///
/// 背景：主窗口、片段库管理窗、片段速取窗、图像预览窗都遵循同一套约定——
/// 常态挂 <c>WS_EX_NOACTIVATE</c>（收鼠标点击但不激活，目标应用保有焦点），
/// 需要键盘输入时临时摘掉并跨进程强制激活。
/// 这套「焦点舞」此前在四个窗口里各写一遍，累计 4 处 AttachThreadInput 强制激活 + 3 处
/// 扩展样式改写，也是提交历史里返工最频繁的区域（主窗口代码被改过 20 次）。
/// 集中后行为只有一份，焦点类缺陷只需修一处。
///
/// 线程：全部方法只能在 UI 线程调用（与钩子、剪贴板消息同线程）。
/// </summary>
internal static class WindowFocus
{
    /// <summary>追加 WS_EX_NOACTIVATE：窗口接收鼠标点击但不被激活，目标应用保有焦点。</summary>
    public static void ApplyNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            IntPtr ex = Win32.GetWindowLongCompat(hwnd, Constants.GWL_EXSTYLE);
            int style = ex.ToInt32() | Constants.WS_EX_NOACTIVATE;
            Win32.SetWindowLongCompat(hwnd, Constants.GWL_EXSTYLE, new IntPtr(style));
        }
        catch (Exception ex)
        {
            // 失败则退化为普通置顶窗口（点选粘贴焦点处理可能不稳，但不崩溃）
            Debug.WriteLine($"[WindowFocus] 追加 NOACTIVATE 失败: {ex.Message}");
        }
    }

    /// <summary>移除 WS_EX_NOACTIVATE：窗口才能被激活、控件才能接收键盘输入。</summary>
    public static void RemoveNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            IntPtr ex = Win32.GetWindowLongCompat(hwnd, Constants.GWL_EXSTYLE);
            int style = ex.ToInt32() & ~Constants.WS_EX_NOACTIVATE;
            Win32.SetWindowLongCompat(hwnd, Constants.GWL_EXSTYLE, new IntPtr(style));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WindowFocus] 移除 NOACTIVATE 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 记录「当前前台窗口」作为后续的粘贴目标；前台就是自己时返回 Zero。
    /// 必须在任何 SetForegroundWindow 之前调用，否则记录到的会是自己。
    /// </summary>
    public static IntPtr RecordForegroundExcluding(IntPtr self)
    {
        IntPtr fg = Win32.GetForegroundWindow();
        return fg == self ? IntPtr.Zero : fg;
    }

    /// <summary>
    /// 跨进程强制把目标窗口推到前台。
    /// 做法：把当前前台线程的输入状态附加到本线程，再 SetForegroundWindow——
    /// Windows 的前台锁会拒绝跨进程的普通激活请求，AttachThreadInput 是经典绕过。
    /// 注意附加的是**当前前台**线程（而非目标线程），这才是绕过前台锁的关键。
    /// </summary>
    public static bool ForceForeground(IntPtr target)
    {
        if (target == IntPtr.Zero) return false;
        try
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == target) return true;

            uint ourThread = Win32.GetCurrentThreadId();
            if (fg == IntPtr.Zero)
                return Win32.SetForegroundWindow(target);

            uint fgThread = Win32.GetWindowThreadProcessId(fg, out _);
            if (fgThread == 0 || fgThread == ourThread)
                return Win32.SetForegroundWindow(target);

            Win32.AttachThreadInput(fgThread, ourThread, true);
            try
            {
                return Win32.SetForegroundWindow(target);
            }
            finally
            {
                Win32.AttachThreadInput(fgThread, ourThread, false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WindowFocus] 强制激活失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把焦点切给已记录的目标窗口，并**轮询确认切换真正完成**。
    /// 与 <see cref="ForceForeground"/> 的区别：这里附加的是目标线程，且失败时如实返回 false——
    /// SetForegroundWindow 在前台锁下可能静默失败，调用方必须能据此放弃粘贴、保留队列项，
    /// 否则会出现「项已出队却没粘上」的静默丢失。
    /// </summary>
    public static bool SwitchToTargetAndVerify(IntPtr target, int timeoutMs = 200)
    {
        if (target == IntPtr.Zero) return false;
        if (Win32.GetForegroundWindow() == target) return true;

        try
        {
            uint targetThread = Win32.GetWindowThreadProcessId(target, out _);
            uint ourThread = Win32.GetCurrentThreadId();
            if (targetThread == 0 || targetThread == ourThread)
            {
                Win32.SetForegroundWindow(target);
            }
            else
            {
                Win32.AttachThreadInput(ourThread, targetThread, true);
                try
                {
                    Win32.SetForegroundWindow(target);
                }
                finally
                {
                    Win32.AttachThreadInput(ourThread, targetThread, false);
                }
            }

            // 轮询等待前台切换真正完成（上限 timeoutMs，成功即提前退出）。
            // 固定 Sleep 不验证结果的话，切换失败时注入的 Ctrl+V 会发给切换前的窗口。
            var sw = Stopwatch.StartNew();
            while (Win32.GetForegroundWindow() != target && sw.ElapsedMilliseconds < timeoutMs)
            {
                System.Threading.Thread.Sleep(5);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WindowFocus] 切换到目标失败: {ex.Message}");
        }

        return Win32.GetForegroundWindow() == target;
    }
}
