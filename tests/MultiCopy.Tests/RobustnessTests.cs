using System.IO;
using System.Windows;
using System.Windows.Threading;
using MultiCopy.Models;
using MultiCopy.Services;
using MultiCopy.Views;
using Xunit;

namespace MultiCopy.Tests;

// =====================================================================
// 日志
// =====================================================================

/// <summary>文件日志：写得出、写对、失败不外泄、过期清理只清自己的旧文件。</summary>
public sealed class AppLogTests : IDisposable
{
    private readonly TempDataDir _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Write_AppendsLineWithLevelAndMessage()
    {
        AppLog.Warn("hello 世界");

        string text = File.ReadAllText(AppLog.CurrentFile);
        Assert.Contains("WARN ", text);
        Assert.Contains("hello 世界", text);
    }

    [Fact]
    public void Error_IncludesExceptionTypeMessageAndStack()
    {
        AppLog.Error("出错了", new InvalidOperationException("boom"));

        string text = File.ReadAllText(AppLog.CurrentFile);
        Assert.Contains("ERROR", text);
        Assert.Contains("出错了", text);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("boom", text);
    }

    /// <summary>日志不能成为新的崩溃源：目录建不出来时必须静默。</summary>
    [Fact]
    public void NeverThrows_WhenLogDirectoryCannotBeCreated()
    {
        string blocker = _temp.File("blocker");
        File.WriteAllText(blocker, "x"); // 用一个文件占住"目录"的位置
        AppPaths.OverrideDataDir(blocker);

        AppLog.Info("must not throw");
        AppLog.Error("must not throw either", new Exception("x"));
        AppLog.Warn("nor this", new Exception("y"));
    }

    [Theory]
    [InlineData("app-20200101.log", true)] // 14 天前
    [InlineData("app-20991231.log", false)] // 未来的
    [InlineData("app-20261206.log", false)] // 刚好 14 天（未过期的边界）
    [InlineData("app-20261205.log", true)] // 15 天前
    [InlineData("other-20200101.log", false)] // 不是本程序的日志
    [InlineData("app-2020011.log", false)] // 位数不对
    [InlineData("app-abcdefgh.log", false)] // 不是日期
    public void IsExpiredLogFileName_OnlyForOldDatedAppLogs(string fileName, bool expected)
    {
        Assert.Equal(expected, AppLog.IsExpiredLogFileName(fileName, new DateTime(2026, 12, 20)));
    }

    [Fact]
    public void SweepOldLogs_DeletesOnlyExpiredLogFiles()
    {
        string logs = Path.Combine(_temp.Dir, "logs");
        Directory.CreateDirectory(logs);
        string old = Path.Combine(logs, "app-20200101.log");
        string keep = Path.Combine(logs, $"app-{DateTime.Now:yyyyMMdd}.log");
        string other = Path.Combine(logs, "notes.txt");
        File.WriteAllText(old, "x");
        File.WriteAllText(keep, "x");
        File.WriteAllText(other, "x");

        AppLog.SweepOldLogs(logs);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(keep));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public void StripControlChars_KeepsNewlinesAndTabs()
    {
        const string input = "a\tb\r\nc\u0001d\u001b[0m";
        Assert.Equal("a\tb\r\nc d [0m", AppLog.StripControlChars(input));
    }
}

// =====================================================================
// 崩溃兜底
// =====================================================================

/// <summary>崩溃兜底的决策规则，以及在真实 Dispatcher 上的端到端行为。</summary>
public sealed class CrashGuardTests
{
    [Theory]
    [InlineData(true, false, 1, true)] // 运行期、普通异常 → 拦住，进程继续
    [InlineData(false, false, 1, false)] // 启动期 → 不拦（硬撑着只会留下看不见的僵尸进程）
    [InlineData(true, false, CrashGuard.StormThreshold - 1, true)]
    [InlineData(true, false, CrashGuard.StormThreshold, false)] // 达到风暴阈值 → 停止拦截
    [InlineData(true, true, 1, false)] // 内存耗尽 → 不拦
    public void ShouldKeepRunning_Table(bool startupCompleted, bool outOfMemory, int unhandledInWindow, bool expected)
    {
        Exception exception = outOfMemory ? new OutOfMemoryException() : new InvalidOperationException();
        Assert.Equal(expected, CrashGuard.ShouldKeepRunning(startupCompleted, exception, unhandledInWindow));
    }

    [Fact]
    public void OccurrenceWindow_CountsOnlyOccurrencesInsideWindow()
    {
        var window = new CrashGuard.OccurrenceWindow();

        Assert.Equal(1, window.Record(0));
        Assert.Equal(2, window.Record(1000));
        Assert.Equal(3, window.Record(2000));
        Assert.Equal(1, window.Record(2000 + CrashGuard.StormWindowMs + 1)); // 前三次都已出窗
        Assert.Equal(2, window.Record(2000 + CrashGuard.StormWindowMs + 2));
    }

    /// <summary>
    /// 端到端（每个 AppDomain 只允许一个 Application，所以两件事合在一个用例里）：
    /// 1. 界面冒烟——加载真实的 App.xaml 资源字典后，每个窗口都能在运行时完整实例化
    ///    （StaticResource、绑定路径、转换器都是这时候才真正解析，编译期查不全）；
    /// 2. 崩溃兜底——在真实的 UI 调度器上抛出未处理异常，运行阶段必须被兜住：
    ///    调度循环继续运行直到正常关闭，并且日志里留下这笔记录。
    /// 不显示任何窗口，不碰桌面。
    /// </summary>
    [Fact]
    public void OnRealApplication_AllWindowsInstantiate_AndRunningPhaseExceptionIsSurvived()
    {
        using var temp = new TempDataDir(); // 日志、设置读写都落到临时目录
        Exception? constructionError = null;
        Exception? escaped = null;

        var thread = new Thread(() =>
        {
            try
            {
                // 不显示任何窗口。生成的 InitializeComponent 用的是带程序集名的 pack URI
                // （/MultiCopy;component/…），不依赖进程的入口程序集，测试进程里可以直接加载
                var app = new App(); // 构造函数里安装崩溃兜底
                app.InitializeComponent(); // 加载 App.xaml 的主题 / 图标 / 样式字典

                var paste = new PasteExecutor(new ClipboardService(), new ImageEncodeCache());
                var snippets = new SnippetLibrary(new List<Snippet>());
                new MainWindow();
                new HelpDialog();
                new ImagePreviewWindow();
                new TextPreviewWindow();
                var managerWin = new SnippetManagerWindow(snippets, paste);
                var palette = new SnippetPaletteWindow(snippets, paste);
                // 片段列表已开启虚拟化：长片段库每次搜索按键只实例化可见行容器
                if (managerWin.FindName("SnipList") is not System.Windows.Controls.ListBox mgrList
                    || !System.Windows.Controls.VirtualizingPanel.GetIsVirtualizing(mgrList))
                    throw new InvalidOperationException("片段管理窗列表未开启虚拟化");
                if (palette.FindName("SnipList") is not System.Windows.Controls.ListBox palListForVirt
                    || !System.Windows.Controls.VirtualizingPanel.GetIsVirtualizing(palListForVirt))
                    throw new InvalidOperationException("速取框列表未开启虚拟化");
                // 速取框右键菜单必须包含「编辑…」「删除」，且菜单项默认可见（不显示窗口，只展开行模板检查）
                if (palette.FindName("SnipList") is not System.Windows.Controls.ListBox palList)
                    throw new InvalidOperationException("速取框缺少 SnipList");
                if (palList.ItemTemplate.LoadContent() is not System.Windows.Controls.Border rowBorder
                    || rowBorder.ContextMenu == null
                    || rowBorder.ContextMenu.Items.Count != 2)
                    throw new InvalidOperationException("速取框右键菜单结构不正确（应含编辑与删除两项）");
            }
            catch (Exception ex)
            {
                constructionError = ex;
                return;
            }

            // 上面那个 app：进入"运行阶段"，在调度器上抛未处理异常
            var running = (App)Application.Current;
            running.StartupCompleted = true;
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("boom-from-test")));
            dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background)));
            try
            {
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            running.Shutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "界面线程没有结束：调度循环应当在 Shutdown 后返回");
        Assert.Null(constructionError); // 某个窗口的 XAML 在运行时解析失败时，这里会带上具体的异常
        Assert.Null(escaped); // 异常没有冲出 Dispatcher.Run
        Assert.Contains("boom-from-test", File.ReadAllText(AppLog.CurrentFile));
    }
}

// =====================================================================
// 键盘钩子自检
// =====================================================================

public sealed class KeyboardHookSelfCheckTests
{
    private const long Limit = KeyboardHookService.HookSilenceLimitMs;

    [Theory]
    [InlineData(true, 1000, 1000 + Limit - 1, false)] // 刚有心跳 → 正常
    [InlineData(true, 1000, 1000 + Limit + 1, true)] // 静默超过上限 → 需要重装
    [InlineData(true, 0, 5000, true)] // 安装后从未收到按键 → 需要重装
    [InlineData(false, 1000, 1001, true)] // 根本没装上 → 需要重装
    public void NeedsReinstall_Table(bool installed, long lastKeyTicks, long now, bool expected)
    {
        Assert.Equal(expected, KeyboardHookService.NeedsReinstall(installed, lastKeyTicks, now));
    }
}
