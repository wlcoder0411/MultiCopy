using System.Windows;
using MultiCopy.Models;

namespace MultiCopy.Views;

/// <summary>
/// 图像大图预览窗（PasteNow 式空格预览）。
/// ShowActivated=False + WS_EX_NOACTIVATE：弹出与交互均不抢目标应用焦点，
/// 键盘焦点留在 MultiCopy 主窗口（空格/Esc 由主窗口统一处理），点选粘贴链路不受影响。
/// </summary>
public partial class ImagePreviewWindow : PreviewWindowBase
{
    public ImagePreviewWindow()
    {
        InitializeComponent();
    }

    /// <summary>当前预览的条目（尺寸适配要用图片宽高比）。</summary>
    private ImageClipboardItem? _currentItem;

    public override bool Supports(ClipboardItem item) => item is ImageClipboardItem;

    public override void SetContent(ClipboardItem item)
    {
        if (item is ImageClipboardItem img) SetItem(img);
    }

    /// <summary>设置预览内容（尺寸与位置由紧随其后的 PlaceNear 统一计算）。</summary>
    public void SetItem(ImageClipboardItem item)
    {
        _currentItem = item;
        PreviewImage.Source = item.Image;
        InfoText.Text = BuildInfo(item);
    }

    /// <summary>
    /// 按图片像素尺寸（≈96dpi 下的 DIP）适配窗口：不放大，仅缩小。
    /// 槽宽是硬约束（保证不覆盖主窗），虚拟屏 70% 是上限。
    /// </summary>
    protected override void FitSize(double slotWidth)
    {
        if (_currentItem == null) return;
        const double chromeW = 26; // 左右 Margin 24 + 边框 2
        const double chromeH = 66; // 标题行 + 信息行 + 边框
        double maxW = Math.Max(MinWidth - chromeW, Math.Min(slotWidth - chromeW, SystemParameters.VirtualScreenWidth * 0.7));
        double maxH = SystemParameters.VirtualScreenHeight * 0.7;

        double scale = Math.Min(1.0,
            Math.Min(maxW / Math.Max(1, _currentItem.Width), maxH / Math.Max(1, _currentItem.Height)));
        Width = Math.Max(MinWidth, Math.Round(_currentItem.Width * scale) + chromeW);
        Height = Math.Max(MinHeight, Math.Round(_currentItem.Height * scale) + chromeH);
    }

    private static string BuildInfo(ImageClipboardItem item)
    {
        string source = string.IsNullOrEmpty(item.SourceApp) ? "未知来源" : item.SourceApp;
        return $"{source} · 复制于 {item.CreatedAt:yyyy/M/d HH:mm} · {item.Width} × {item.Height} 像素";
    }
}
