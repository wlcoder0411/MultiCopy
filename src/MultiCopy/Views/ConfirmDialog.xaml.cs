using System.Windows;

namespace MultiCopy.Views;

/// <summary>
/// 通用确认 / 提示对话框：跟随明暗主题的二次确认与信息提示弹窗。
/// 用于不可恢复的危险操作（如清空普通队列——撤销栈会一并清空，无法 Ctrl+Z 找回），
/// 也用于替代原生 MessageBox 的提示框（见 <see cref="ShowInfo"/>），避免暗色主题下闪出浅色系统框。
/// </summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog(string title, string message, string confirmText, bool showCancel, bool danger)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        if (danger && TryFindResource("DangerButton") is Style dangerStyle)
        {
            // 不可恢复的破坏性操作：确认按钮改用危险色（红），与普通「确定」区分
            ConfirmButton.Style = dangerStyle;
        }
        if (!showCancel)
        {
            // 纯提示模式：只保留一个确认按钮，Esc 由确认按钮接管关闭；同时去掉其右侧预留间距
            CancelButton.Visibility = Visibility.Collapsed;
            CancelButton.IsCancel = false;
            ConfirmButton.Margin = new Thickness(0);
            ConfirmButton.IsCancel = true;
        }
    }

    private static void Position(ConfirmDialog dlg, Window? owner)
    {
        if (owner != null && owner.IsVisible)
        {
            dlg.Owner = owner;
        }
        else
        {
            // owner 隐藏时（如从托盘触发）CenterOwner 会定位异常，退化为 CenterScreen
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    /// <summary>弹出确认对话框。返回 true=用户点击确认按钮。danger=true 时确认按钮使用危险色（清空 / 删除）。</summary>
    public static bool Show(Window? owner, string title, string message, string confirmText = "确定", bool danger = false)
    {
        var dlg = new ConfirmDialog(title, message, confirmText, showCancel: true, danger: danger);
        Position(dlg, owner);
        return dlg.ShowDialog() == true;
    }

    /// <summary>
    /// 弹出主题化信息提示框（替代原生 MessageBox 的确定提示）。
    /// 仅一个确认按钮，Esc 可关闭；模态显示、无返回值。
    /// </summary>
    public static void ShowInfo(Window? owner, string title, string message, string confirmText = "确定")
    {
        var dlg = new ConfirmDialog(title, message, confirmText, showCancel: false, danger: false);
        Position(dlg, owner);
        dlg.ShowDialog();
    }

    /// <summary>确认按钮：关闭对话框并返回 true（Enter 由 IsDefault 触发同一处理器）。</summary>
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }
}
