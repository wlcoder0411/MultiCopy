using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MultiCopy.Infrastructure;
using MultiCopy.State;

namespace MultiCopy.Views;

/// <summary>
/// 编辑队列条目内容的多行对话框（右键「编辑…」/ F2）。确定返回新文本；取消或关闭返回 null。
/// 编辑区 Enter 换行、Ctrl+Enter 确定；「快捷整理」把最常见的整理动作一键应用到全文，
/// 经由选区替换写入（进入 TextBox 撤销栈，Ctrl+Z 可还原）。内容为空或超过单条上限时不允许确定。
/// </summary>
public partial class EditTextDialog : Window
{
    private EditTextDialog(string text)
    {
        InitializeComponent();
        ContentTextBox.Text = text;
        // 光标放到末尾：最常见的修正是去掉末尾多余的东西
        ContentTextBox.CaretIndex = ContentTextBox.Text.Length;
        UpdateStatus();
    }

    /// <summary>显示编辑对话框。返回编辑后的文本；取消或关闭窗口返回 null。</summary>
    public static string? Show(Window? owner, string text)
    {
        var dlg = new EditTextDialog(text);
        if (owner != null && owner.IsVisible)
        {
            dlg.Owner = owner;
        }
        else
        {
            // owner 隐藏时 CenterOwner 会定位异常，退化为 CenterScreen
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        return dlg.ShowDialog() == true ? dlg.ContentTextBox.Text ?? string.Empty : null;
    }

    private void ContentTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateStatus();

    /// <summary>Ctrl+Enter 确定（Enter 本身是换行，被编辑区消费、不会触发默认按钮）。</summary>
    private void ContentTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            TryConfirm();
        }
    }

    /// <summary>刷新状态行（字符数 / 行数 / 校验提示），并按合法性启停「确定」。</summary>
    private void UpdateStatus()
    {
        if (StatusText == null || OkButton == null) return; // XAML 解析期间控件尚未就绪

        string text = ContentTextBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusText.Text = "内容不能为空（想移除这条请直接删除条目）";
            OkButton.IsEnabled = false;
        }
        else if (text.Length > AppState.MaxItemLength)
        {
            StatusText.Text = $"超过单条上限 {AppState.MaxItemLength:N0} 字符，请精简后再保存";
            OkButton.IsEnabled = false;
        }
        else
        {
            StatusText.Text = $"{text.Length:N0} 字符 · {CountLines(text)} 行 · Ctrl+Enter 确定";
            OkButton.IsEnabled = true;
        }
    }

    /// <summary>行数 = 换行符数 + 1（末尾带换行的文本算作多一个空行，与编辑区所见一致）。</summary>
    private static int CountLines(string text)
    {
        int lines = 1;
        foreach (char c in text)
            if (c == '\n') lines++;
        return lines;
    }

    /// <summary>
    /// 快捷整理：把对应整理作用于全文。经选区替换写入而不是直接赋 Text——
    /// 直接赋值会清空 TextBox 的撤销栈，选区替换则进入撤销栈，Ctrl+Z 可一键还原。
    /// 整理后焦点交还编辑区，用户可以接着改。
    /// </summary>
    private void CleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        Func<string, string>? transform = name switch
        {
            "TrimEnds" => TextCleanup.TrimEnds,
            "RemoveBlankLines" => TextCleanup.RemoveBlankLines,
            "TrimEachLine" => TextCleanup.TrimEachLine,
            "JoinLines" => TextCleanup.JoinLines,
            _ => null,
        };
        if (transform == null) return;

        string before = ContentTextBox.Text ?? string.Empty;
        string after = transform(before);
        if (after != before)
        {
            ContentTextBox.SelectAll();
            ContentTextBox.SelectedText = after;
        }
        // 点按钮会让焦点落到按钮上（之后打字就丢了），交还编辑区
        ContentTextBox.Focus();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => TryConfirm();

    private void TryConfirm()
    {
        if (!OkButton.IsEnabled) return;
        DialogResult = true;
    }
}
