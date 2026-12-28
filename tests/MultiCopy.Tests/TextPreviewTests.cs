using System.Threading;
using System.Windows;
using MultiCopy.Models;
using MultiCopy.Views;
using Xunit;

namespace MultiCopy.Tests;

/// <summary>
/// 文本侧边阅读卡测试：长无换行文本必须限宽换行、高度受限且贴靠主窗侧面不遮挡主窗。
/// WPF 窗口创建与排版须在 STA 线程执行；资源字典直接合并到窗口 Resources，
/// 绝不 new Application（否则会占用进程唯一的 Application.Current 干扰后续 CrashGuard 测试）。
/// </summary>
public sealed class TextPreviewTests
{
    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA 预览测试线程未在预期时间内结束");
        Assert.Null(error);
    }

    private static TextPreviewWindow CreateTextPreview()
    {
        var win = new TextPreviewWindow();
        foreach (string name in new[] { "Dark", "Icons", "Styles" })
        {
            win.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/MultiCopy;component/Themes/{name}.xaml"),
            });
        }
        return win;
    }

    [Fact]
    public void BuildInfo_ContainsSourceCharCountAndLineCount()
    {
        Assert.Equal("Word · 5 字 · 2 行", TextPreviewWindow.BuildInfo(new TextClipboardItem("ab\ncd", "Word")));
        Assert.Equal("未知来源 · 4 字 · 2 行", TextPreviewWindow.BuildInfo(new TextClipboardItem("ab\rc", "")));
    }

    [Fact]
    public void LongUnbrokenLine_WrapsWithinWidthAndStaysBesideOwner()
        => RunSta(() =>
        {
            var owner = new Window
            {
                Left = 120, Top = 120, Width = 380, Height = 460,
            };

            var preview = CreateTextPreview();
            try
            {
                preview.SetItem(new TextClipboardItem("很短的一句话", "记事本"));
                preview.PlaceNear(owner, owner.Top + 60);
                double shortHeight = preview.Height;

                preview.SetItem(new TextClipboardItem(new string('字', 5000), "Word"));
                preview.PlaceNear(owner, owner.Top + 60);

                Assert.InRange(preview.Width, preview.MinWidth, 420);
                Assert.True(preview.Height > shortHeight + 100, $"长文高度应明显大于短文：短 {shortHeight}、长 {preview.Height}");
                Assert.True(preview.Height <= SystemParameters.VirtualScreenHeight * 0.65 + 1,
                    $"长文高度不能超过上限，实际 {preview.Height}");

                bool rightOfOwner = preview.Left >= owner.Left + owner.Width - 1;
                bool leftOfOwner = preview.Left + preview.Width <= owner.Left + 1;
                Assert.True(rightOfOwner || leftOfOwner,
                    $"预览不应覆盖主窗：owner=[{owner.Left},{owner.Left + owner.Width}] preview=[{preview.Left},{preview.Left + preview.Width}]");
            }
            finally
            {
                preview.Close();
                owner.Close();
            }
        });

    [Fact]
    public void NarrowWiderSlot_ShrinksPreviewWidthWithoutCoveringOwner()
        => RunSta(() =>
        {
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            const double gap = 12;
            // 左侧槽宽 = 200，右侧槽宽 = 100 → 预览应选左侧宽槽并收缩到约 200 宽，而不是被最小宽度撑大盖住主窗
            double ownerLeft = virtualLeft + gap + 200;
            double ownerWidth = virtualRight - (gap + 100) - ownerLeft;
            Assert.True(ownerWidth > 200, "测试屏幕过窄，无法构造目标槽位");

            var owner = new Window
            {
                Left = ownerLeft, Top = 100, Width = ownerWidth, Height = 400,
            };

            var preview = CreateTextPreview();
            try
            {
                preview.SetItem(new TextClipboardItem(new string('a', 3000), "notepad"));
                preview.PlaceNear(owner, owner.Top + 50);

                Assert.InRange(preview.Width, 180, 205);
                Assert.True(preview.Left + preview.Width <= owner.Left + 1,
                    $"窄槽位下预览不应覆盖主窗：preview.Right={preview.Left + preview.Width}, owner.Left={owner.Left}");
            }
            finally
            {
                preview.Close();
                owner.Close();
            }
        });
}
