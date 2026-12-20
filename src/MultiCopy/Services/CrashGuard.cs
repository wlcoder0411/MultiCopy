using System.Windows;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace MultiCopy.Services;

/// <summary>
/// 全局异常兜底。目的不是"吞掉所有异常"，而是两件事：故障可诊断（日志里一定有一笔）、
/// 常驻进程在非致命错误后继续活着（内存里的队列不丢）。
///
/// 分阶段策略——常驻工具最糟的失败是"悄悄消失"或"活着但看不见"，两种都要避开：
/// - 启动阶段（OnStartup 尚未跑完）：记录 + 弹窗说明，然后**不拦**。此时窗口与托盘都没建好，
///   硬撑着活下来只会留下一个占着单实例互斥、用户却看不见摸不着的僵尸进程；退出反而能让用户察觉并重试。
/// - 运行阶段、UI 线程：记录后标记已处理，进程继续；托盘气泡告知（节流）。
/// - 异常风暴：短时间内大量未处理异常说明状态已经坏了，继续拦截只会让进程卡在异常循环里"假活"，
///   这时停止拦截，让它退出。
/// - 内存耗尽（OutOfMemoryException）：同样不再拦截——后续操作只会连锁失败。
/// - 非 UI 线程：Task 的未观察异常记录并标记已观察（不至于在终结器线程上终止进程）；
///   其余非 UI 线程的未处理异常拦不住，至少先把日志写下来，再让进程结束。
///
/// 必须在 Application 构造函数里安装：OnStartup 本身是经 Dispatcher 调度的，
/// 装得晚会漏掉启动阶段最需要诊断的那批异常。
/// </summary>
internal static class CrashGuard
{
    /// <summary>异常风暴的判定窗口与阈值。</summary>
    internal const int StormWindowMs = 60_000;
    internal const int StormThreshold = 20;

    /// <summary>"已自动恢复"气泡的最小间隔，避免连续出错时刷屏。</summary>
    internal const long TipThrottleMs = 10 * 60 * 1000;

    private static readonly OccurrenceWindow Occurrences = new();
    private static long _lastTipTicks;
    private static bool _installed;

    public static void Install(Dispatcher dispatcher)
    {
        if (_installed) return;
        _installed = true;

        dispatcher.UnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppLog.Error("非 UI 线程未处理异常，进程即将结束", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("后台任务出现未观察异常（已标记为已观察）", e.Exception);
            e.SetObserved();
        };
    }

    // ---------- 以下两个类型独立出来，是为了能脱离真实的 Dispatcher / Application 做测试 ----------

    /// <summary>
    /// 一次 UI 线程未处理异常之后，进程是否继续运行。
    /// </summary>
    /// <param name="startupCompleted">启动流程是否已走完。</param>
    /// <param name="exception">未处理的异常。</param>
    /// <param name="unhandledInWindow">风暴窗口内累计的未处理异常次数（含本次）。</param>
    internal static bool ShouldKeepRunning(bool startupCompleted, Exception exception, int unhandledInWindow)
    {
        if (!startupCompleted) return false;
        if (exception is OutOfMemoryException) return false;
        return unhandledInWindow < StormThreshold;
    }

    /// <summary>异常风暴窗口：记录发生时刻，返回窗口内的累计次数。</summary>
    internal sealed class OccurrenceWindow
    {
        private readonly Queue<long> _ticks = new();

        internal int Record(long nowTicks)
        {
            while (_ticks.Count > 0 && nowTicks - _ticks.Peek() > StormWindowMs)
                _ticks.Dequeue();
            _ticks.Enqueue(nowTicks);
            return _ticks.Count;
        }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        bool startupCompleted = (Application.Current as App)?.StartupCompleted == true;
        int count = Occurrences.Record(Environment.TickCount64);
        bool keepRunning = ShouldKeepRunning(startupCompleted, e.Exception, count);

        string what = startupCompleted ? "UI 线程未处理异常" : "启动阶段未处理异常";
        string outcome = keepRunning ? "已恢复，进程继续运行" : "进程将退出";
        AppLog.Error($"{what}（{outcome}）", e.Exception);

        if (!keepRunning)
        {
            // 启动失败原本是"点了没反应"就没了：至少让用户知道发生了什么、日志在哪
            if (!startupCompleted) ShowStartupFailure(e.Exception);
            return;
        }

        e.Handled = true;
        NotifyRecovered();
    }

    private static void ShowStartupFailure(Exception ex)
    {
        try
        {
            MessageBox.Show(
                $"MultiCopy 启动失败：\n\n{ex.Message}\n\n" +
                $"详细信息已写入日志：\n{AppLog.CurrentFile}",
                "MultiCopy", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // 弹窗本身失败也不拦：异常照常外泄，进程退出
        }
    }

    /// <summary>"已自动恢复"告知：进程仍在，但用户应当知道刚刚出了错。</summary>
    private static void NotifyRecovered()
    {
        long now = Environment.TickCount64;
        if (now - _lastTipTicks < TipThrottleMs) return;
        _lastTipTicks = now;
        try
        {
            (Application.Current as App)?.Tray?.ShowTip(
                "MultiCopy 刚遇到一个内部错误，已自动恢复。若出现异常，详情见日志目录：" + AppPaths.LogsDir,
                BalloonIcon.Warning);
        }
        catch
        {
            // 通知失败无所谓，日志已经记下
        }
    }
}
