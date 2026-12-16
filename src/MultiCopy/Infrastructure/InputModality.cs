using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace MultiCopy.Infrastructure;

/// <summary>
/// 全局输入模态跟踪：区分“键盘操作”与“鼠标点击”。
/// 鼠标点击按钮时按钮同样会获得键盘焦点；若焦点环只判断 IsKeyboardFocused，
/// 点击后按钮周围会残留一圈光圈。按钮焦点样式改为同时要求本标记为 true，
/// 这样只有键盘导航（Tab / 快捷键）时才显示焦点环。
/// </summary>
public sealed class InputModality : INotifyPropertyChanged
{
    /// <summary>全局单例，供 XAML 通过 x:Static 绑定到 IsKeyboardMode。</summary>
    public static InputModality Current { get; } = new();

    private static bool _initialized;
    private bool _isKeyboardMode;

    public bool IsKeyboardMode
    {
        get => _isKeyboardMode;
        private set
        {
            if (_isKeyboardMode == value) return;
            _isKeyboardMode = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsKeyboardMode)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private InputModality() { }

    /// <summary>
    /// 应用启动、创建任何窗口之前调用一次。
    /// 用 InputManager.PreProcessInput 在输入预处理阶段统一跟踪，覆盖主窗口、对话框以及 Popup 内容。
    /// </summary>
    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        InputManager.Current.PreProcessInput += OnPreProcessInput;
    }

    private static void OnPreProcessInput(object? sender, PreProcessInputEventArgs e)
    {
        switch (e.StagingItem?.Input)
        {
            case KeyEventArgs:
                Current.IsKeyboardMode = true;
                break;
            case MouseButtonEventArgs:
            case TouchEventArgs:
                Current.IsKeyboardMode = false;
                break;
        }
    }
}
