using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MultiCopy.Models;
using MultiCopy.Services;

namespace MultiCopy.Views;

/// <summary>
/// 悬停/空格预览窗的公共基类（图像预览与文本阅读卡共用）。
/// 统一「不抢焦点」约定：ShowActivated=False + WS_EX_NOACTIVATE，且窗口与内部控件 Focusable=false，
/// 鼠标点击或滚动绝不把键盘焦点从目标应用（或主窗搜索框）夺走。
/// 另统一鼠标离开回调与侧边槽位贴靠逻辑——预览窗不覆盖主窗口，避免遮挡列表与行内按钮或造成悬停抖动。
/// </summary>
public abstract class PreviewWindowBase : Window
{
    protected const double SideGap = 12;

    protected PreviewWindowBase()
    {
        Focusable = false;
    }

    /// <summary>是否处于悬停预览模式（该模式下鼠标离开预览窗会通知主窗口延迟关闭）。</summary>
    public bool IsHoverPreview { get; set; }

    /// <summary>悬停预览模式下鼠标离开预览窗，供主窗口决定是否延迟关闭。</summary>
    public event EventHandler? HoverExited;

    /// <summary>本预览窗是否能展示指定条目（图像预览与文本阅读卡各自只接自己的类型）。</summary>
    public abstract bool Supports(ClipboardItem item);

    /// <summary>把条目内容写入预览窗；若内容与当前不同则重置滚动位置，相同则保持原滚动位置。</summary>
    public abstract void SetContent(ClipboardItem item);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            WindowFocus.ApplyNoActivate(new WindowInteropHelper(this).Handle);
        }
        catch
        {
            // 句柄不可用则退化为普通窗口，预览展示不受影响
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (IsHoverPreview) HoverExited?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 贴靠主窗口左右更宽的槽位放置：先由子类按槽宽计算合适的 Width / Height（<see cref="FitSize"/>），
    /// 再按垂直锚点（悬停=指针处，空格=null 落主窗顶部）对齐中线并收敛进虚拟屏。
    /// 极端情况（主窗几乎占满屏幕，两侧槽宽都不够最小宽度）夹回虚拟屏内，不越界即可。
    /// </summary>
    public void PlaceNear(Window owner, double? anchorTop = null)
    {
        double virtualLeft = SystemParameters.VirtualScreenLeft;
        double virtualTop = SystemParameters.VirtualScreenTop;
        double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        double ownerW = owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width;
        double rightSlotW = virtualRight - (owner.Left + ownerW + SideGap);
        double leftSlotW = (owner.Left - SideGap) - virtualLeft;
        bool useRight = rightSlotW >= leftSlotW;
        double slotWidth = Math.Max(rightSlotW, leftSlotW);

        FitSize(slotWidth);

        double left = useRight
            ? owner.Left + ownerW + SideGap
            : owner.Left - Width - SideGap;
        left = Math.Clamp(left, virtualLeft + 4, Math.Max(virtualLeft + 4, virtualRight - Width - 4));

        double anchor = anchorTop ?? owner.Top;
        double top = Math.Clamp(anchor - Height / 2,
            virtualTop + 4, Math.Max(virtualTop + 4, virtualBottom - Height - 4));

        Left = left;
        Top = top;
    }

    /// <summary>按可用槽宽设置预览窗的 Width 与 Height。</summary>
    protected abstract void FitSize(double slotWidth);

    protected void Caption_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    protected void Close_Click(object sender, RoutedEventArgs e) => Close();
}
