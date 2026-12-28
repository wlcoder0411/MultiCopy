using System.Windows;
using System.Windows.Threading;
using MultiCopy.Models;

namespace MultiCopy.Views;

/// <summary>
/// 文本侧边阅读卡：与图像预览共用 <see cref="PreviewWindowBase"/> 的不抢焦点与侧边贴靠机制。
/// 固定偏宽（约 420 DIP）自动换行，高度随内容自适应、上限为虚拟屏高度的 65%，超出部分在卡片内滚轮滚动。
/// 纯展示（不可选中、不抢键盘焦点），避免与剪贴板采集和全局快捷键管线冲突。
/// </summary>
public partial class TextPreviewWindow : PreviewWindowBase
{
    private const double PreferredWidth = 420;
    private const double MaxScreenHeightRatio = 0.65;
    // 预估文本高度时预留滚动条宽度：实际出现滚动条时正文宽度不再变窄、行数与预估一致
    private static double ScrollbarReserveW => SystemParameters.VerticalScrollBarWidth;

    private TextClipboardItem? _currentItem;

    public TextPreviewWindow()
    {
        InitializeComponent();
    }

    public override bool Supports(ClipboardItem item) => item is TextClipboardItem;

    public override void SetContent(ClipboardItem item)
    {
        if (item is TextClipboardItem text) SetItem(text);
    }

    /// <summary>设置预览内容（窗口宽高与位置由紧随其后的 PlaceNear 统一计算）。仅条目或文本真正变化时回到顶部。</summary>
    public void SetItem(TextClipboardItem item)
    {
        bool textChanged = !ReferenceEquals(_currentItem, item) || ContentText.Text != item.Text;
        _currentItem = item;
        if (textChanged)
        {
            ContentText.Text = item.Text;
            Dispatcher.BeginInvoke(() => BodyScroll.ScrollToVerticalOffset(0), DispatcherPriority.Loaded);
        }
        InfoText.Text = BuildInfo(item);
    }

    /// <summary>
    /// 按槽宽确定窗口宽度（尽量不覆盖主窗；槽宽小于 MinWidth 的极端情况夹回屏幕，与图像预览同一兜底），
    /// 再按真实 TextBlock 的换行高度加上顶栏/底栏高度得到窗口高度，夹在 [MinHeight, 虚拟屏 65%] 之间。
    /// 全程不依赖窗口已 Show。注意 FrameworkElement 的 DesiredSize 本身已包含 Margin，不可重复累加。
    /// </summary>
    protected override void FitSize(double slotWidth)
    {
        Width = Math.Max(MinWidth, Math.Min(PreferredWidth, slotWidth - 2));

        // 正文 ScrollViewer 的左右 Margin 共 24，根 Border 左右各 1px
        double innerW = Math.Max(80, Width - 24 - 2);
        ContentText.Measure(new Size(innerW - ScrollbarReserveW, double.PositiveInfinity));

        double headerH = MeasureChromeHeight(HeaderPanel, innerW);
        double footerH = MeasureChromeHeight(InfoText, innerW);
        double chromeH = headerH + footerH + BodyScroll.Margin.Top + BodyScroll.Margin.Bottom + 2 /* 上下边框 */;

        double desiredH = chromeH + ContentText.DesiredSize.Height + 2;
        double maxH = Math.Max(MinHeight, SystemParameters.VirtualScreenHeight * MaxScreenHeightRatio);
        Height = Math.Clamp(Math.Ceiling(desiredH), MinHeight, maxH);
    }

    private static double MeasureChromeHeight(FrameworkElement element, double width)
    {
        element.Measure(new Size(Math.Max(100, width), double.PositiveInfinity));
        return element.DesiredSize.Height; // FrameworkElement.DesiredSize 已含 Margin
    }

    internal static string BuildInfo(TextClipboardItem item)
    {
        string source = string.IsNullOrEmpty(item.SourceApp) ? "未知来源" : item.SourceApp;
        string normalized = item.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        int lines = 1;
        foreach (char c in normalized)
            if (c == '\n') lines++;
        return $"{source} · {item.Text.Length:N0} 字 · {lines} 行";
    }
}
