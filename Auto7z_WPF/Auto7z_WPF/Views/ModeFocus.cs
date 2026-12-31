using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Auto7z_WPF
{
    public partial class MainWindow
    {
        // 仅从标题打开时定位当前模式；后台可见性变化不能抢走设置区的焦点。
        private void ModeOption_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var option = (RadioButton)sender;
            if (!(bool)e.NewValue || !IsActive || option.IsChecked != true) return;
            if (Auto7zTitle.IsKeyboardFocused || (Auto7zTitle.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed))
                option.Focus();
        }

        // 方向键只移动候选焦点；回车、空格和鼠标继续由原按钮提交模式并收起面板。
        private void ModePanel_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.None || Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin) ||
                !(Keyboard.FocusedElement is RadioButton current)) return;

            int step;
            if (e.Key == Key.Down || e.Key == Key.Right) step = 1;
            else if (e.Key == Key.Up || e.Key == Key.Left) step = -1;
            else return;

            var options = ModePanel.Children.OfType<RadioButton>()
                .Where(option => option.IsVisible && option.IsEnabled && option.Focusable).ToArray();
            int index = Array.IndexOf(options, current);
            if (index < 0 || options.Length < 2) return;

            var next = options[(index + step + options.Length) % options.Length];
            if (!next.Focus()) return;
            TabFocus.Show(next);
            e.Handled = true;
        }
    }
}
