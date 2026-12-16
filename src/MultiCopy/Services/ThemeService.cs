using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using MultiCopy.Native;

namespace MultiCopy.Services;

/// <summary>
/// 主题切换服务。通过替换 Application.Resources.MergedDictionaries 中的色板字典实现运行时切换。
/// 所有引用语义 Token 的 XAML 用 DynamicResource，切换时自动刷新。
/// 同时负责让窗口标题栏跟随主题（DWM 暗色标题栏 + Win11 标题栏配色）。
/// </summary>
public enum AppTheme { Dark, Light }

public static class ThemeService
{
    public static AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public static event EventHandler? ThemeChanged;

    private static bool _windowThemingRegistered;

    /// <summary>
    /// 注册窗口主题钩子：任意 Window 首次 Loaded 时自动应用标题栏主题。
    /// 用类处理器统一覆盖主窗口与所有对话框，无需逐个窗口改代码。
    /// 必须在创建任何窗口之前调用（App.OnStartup 早期）。
    /// </summary>
    public static void InitializeWindowTheming()
    {
        if (_windowThemingRegistered) return;
        _windowThemingRegistered = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window)
            ApplyWindowTheme(window);
    }

    /// <summary>
    /// 给单个窗口设置标题栏主题（DWM）：
    /// - Win10 2004+ / Win11：DWMWA_USE_IMMERSIVE_DARK_MODE（旧版 Win10 1809–1909 回退到编号 19）
    /// - Win11 22000+：精确指定标题栏背景、标题文字与边框颜色（Win10 忽略，不影响使用）
    /// 失败时静默降级为系统默认标题栏，不影响窗口功能。
    /// </summary>
    public static void ApplyWindowTheme(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            bool dark = CurrentTheme == AppTheme.Dark;
            int useDark = dark ? 1 : 0;
            if (Win32.DwmSetWindowAttribute(hwnd, Constants.DWMWA_USE_IMMERSIVE_DARK_MODE,
                    ref useDark, sizeof(int)) != 0)
            {
                Win32.DwmSetWindowAttribute(hwnd, Constants.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1,
                    ref useDark, sizeof(int));
            }

            // 标题栏配色直接取当前主题的语义 token（BackgroundColor / ForegroundColor），
            // 与 XAML 保持同一来源，避免以后调整主题色时两处漂移。
            // 兜底色与 Dark.xaml / Light.xaml 的 BackgroundColor 保持一致
            Color bg = FindThemeColor("BackgroundColor")
                       ?? (dark ? Color.FromRgb(0x1E, 0x1E, 0x1E) : Color.FromRgb(0xF8, 0xF8, 0xFA));
            Color fg = FindThemeColor("ForegroundColor")
                       ?? (dark ? Color.FromRgb(0xE6, 0xE6, 0xE6) : Color.FromRgb(0x18, 0x18, 0x1B));
            int caption = ToColorRef(bg);
            int text = ToColorRef(fg);
            int border = caption;
            Win32.DwmSetWindowAttribute(hwnd, Constants.DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            Win32.DwmSetWindowAttribute(hwnd, Constants.DWMWA_TEXT_COLOR, ref text, sizeof(int));
            Win32.DwmSetWindowAttribute(hwnd, Constants.DWMWA_BORDER_COLOR, ref border, sizeof(int));

            // 通知非客户区重绘：Win10 切换暗色属性后标题栏不一定立即刷新（只改外观，不动位置/尺寸/Z 序）
            Win32.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Constants.SWP_NOMOVE | Constants.SWP_NOSIZE | Constants.SWP_NOZORDER
                | Constants.SWP_NOACTIVATE | Constants.SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Theme] 应用窗口标题栏主题失败: {ex.Message}");
        }
    }

    /// <summary>读取当前主题色板里的 Color token；找不到时返回 null 由调用方兜底。</summary>
    private static Color? FindThemeColor(string key)
        => Application.Current?.TryFindResource(key) is Color c ? c : null;

    /// <summary>把 WPF Color 转成 Win32 COLORREF（0x00BBGGRR 字节序）。</summary>
    private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static void Toggle() => Set(CurrentTheme == AppTheme.Dark ? AppTheme.Light : AppTheme.Dark);

    public static void Set(AppTheme mode)
    {
        if (mode == CurrentTheme) return;
        CurrentTheme = mode;

        var md = Application.Current.Resources.MergedDictionaries;
        var newSource = new Uri($"pack://application:,,,/Themes/{mode}.xaml", UriKind.Absolute);

        for (int i = 0; i < md.Count; i++)
        {
            var src = md[i].Source?.OriginalString ?? "";
            if (src.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                src.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                md[i] = new ResourceDictionary { Source = newSource };
                break;
            }
        }

        // 已打开的窗口同步刷新标题栏（新创建的窗口由 Loaded 类处理器应用）
        if (Application.Current != null)
        {
            foreach (Window w in Application.Current.Windows)
                ApplyWindowTheme(w);
        }

        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
