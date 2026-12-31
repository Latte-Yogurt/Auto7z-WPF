using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Auto7z_WPF
{
    public partial class MainWindow
    {
        private static readonly string[] _themePresets = { Appearance.DefaultColor, "#2EC27E", "#A58ADD", "#B58330" };
        private static readonly string[] _themeLabels = { "ThemeBlue", "ThemeMint", "ThemePurple", "ThemeBrown", "ThemeCustom" };
        private ThemeColorPicker _themePicker;
        private bool _systemNight;
        private bool _appearanceClosed;
        private string _draftColor;
        private readonly Swatch[] _swatches = new Swatch[_themeLabels.Length];

        private void InitializeAppearance()
        {
            _vm.RequestCustomColor += OpenThemePicker;
            _vm.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(_vm.ThemeMode)) UpdateSystemAppearance();
                else if (e.PropertyName == nameof(_vm.ThemeColor)) RefreshAppearance();
            };
            for (int i = 0; i < _swatches.Length; i++)
            {
                int index = i;
                var chip = new Swatch(ThemeSwatches, _themeLabels[index]);
                _swatches[i] = chip;
                chip.Button.Command = _vm.SelectThemeColorCommand;
                chip.Button.CommandParameter = index == _themePresets.Length ? null : _themePresets[index];
            }
            WindowTheme.WatchSystem(this, UpdateSystemAppearance);
            Closed += (s, e) => _appearanceClosed = true;
            UpdateSystemAppearance();
        }

        private void UpdateSystemAppearance()
        {
            if (_vm.ThemeMode == "Auto") _systemNight = Appearance.ReadSystemDark();
            RefreshAppearance();
        }

        private void RefreshAppearance()
        {
            string mode = _vm.ThemeMode;
            string color = _draftColor ?? _vm.ThemeColor;
            bool dark = Appearance.IsDark(mode, _systemNight);
            bool high = SystemParameters.HighContrast;
            if (_draftColor == null) WindowTheme.Publish(mode, color, dark);
            Appearance.Apply(this, color, dark, high);
            if (_themePicker != null) Appearance.Apply(_themePicker, color, dark, high);
            MarkMode(ThemeLight, mode == "Light");
            MarkMode(ThemeDark, mode == "Dark");
            MarkMode(ThemeAuto, mode == "Auto");
            if (high) ThemeStatus.SetResourceReference(TextBlock.TextProperty, "ThemeHighContrast");
            else if (mode == "Auto") ThemeStatus.SetResourceReference(TextBlock.TextProperty, dark ? "ThemeFollowDark" : "ThemeFollowLight");
            else ThemeStatus.Text = string.Empty;
            ThemeCurrent.Text = color;
            int selected = Array.IndexOf(_themePresets, color);
            if (selected < 0 || _draftColor != null) selected = _themePresets.Length;
            for (int i = 0; i < _swatches.Length; i++)
                _swatches[i].Update(i == selected, high, i == _themePresets.Length ? color : _themePresets[i]);
        }

        private static void MarkMode(Button button, bool active)
        {
            button.SetResourceReference(Control.BackgroundProperty, active ? "Raised" : "Quiet");
            button.SetResourceReference(Control.ForegroundProperty, active ? "OnRaised" : "Ink");
            button.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
            button.BorderThickness = new Thickness(active ? 1 : 0);
            button.SetResourceReference(Control.BorderBrushProperty, "Edge");
            if (active) button.SetResourceReference(AutomationProperties.ItemStatusProperty, "ThemeSelected");
            else button.ClearValue(AutomationProperties.ItemStatusProperty);
        }

        private void OpenThemePicker()
        {
            if (_themePicker != null || _appearanceClosed) return;
            // 草稿只在主窗和取色器中预览，不全局发布；确认且主窗未关闭才写回模型，避免保存未确认颜色。
            try
            {
                _themePicker = new ThemeColorPicker(_vm.ThemeColor, hex =>
                {
                    _draftColor = hex;
                    RefreshAppearance();
                }) { Owner = this };
                RefreshAppearance();
                if (_themePicker.ShowDialog() == true && !_appearanceClosed)
                    _vm.ThemeColor = _themePicker.Current;
            }
            finally
            {
                _themePicker = null;
                _draftColor = null;
                if (!_appearanceClosed && !Dispatcher.HasShutdownStarted)
                {
                    RefreshAppearance();
                    ScheduleQueueProcessing();
                }
            }
        }

        private sealed class Swatch
        {
            internal readonly Button Button;
            private readonly Ellipse _ring = new Ellipse();
            private readonly Ellipse _dot = new Ellipse();
            private readonly Path _check = new Path();
            private readonly TextBlock _label = new TextBlock { MinHeight = 28, Height = double.NaN };
            private readonly bool _custom;
            private static readonly Brush _wheel = CreateWheel();

            internal Swatch(Panel group, string label)
            {
                _custom = label == "ThemeCustom";
                _ring.SetResourceReference(FrameworkElement.StyleProperty, "ThemeSwatchRing");
                _dot.SetResourceReference(FrameworkElement.StyleProperty, "ThemeSwatchDot");
                _check.SetResourceReference(FrameworkElement.StyleProperty, "ThemeSwatchCheck");
                _label.SetResourceReference(FrameworkElement.StyleProperty, "ThemeSwatchLabel");
                var face = new Grid { Width = 32, Height = 32 };
                face.Children.Add(_ring);
                face.Children.Add(_dot);
                face.Children.Add(_check);
                _label.SetResourceReference(TextBlock.TextProperty, label);
                var content = new StackPanel();
                content.Children.Add(face);
                content.Children.Add(_label);
                Button = new Button { MinHeight = 28, Height = double.NaN, Content = content };
                Button.SetResourceReference(FrameworkElement.StyleProperty, "ThemeSwatchButton");
                // 色块可能只滚入了半行；悬停时让滚动区露出完整描边，不移动键盘焦点。
                Button.MouseEnter += (s, e) => Button.BringIntoView();
                Button.SetResourceReference(AutomationProperties.NameProperty, label);
                Button.SetResourceReference(FrameworkElement.ToolTipProperty, label);
                group.Children.Add(Button);
            }

            internal void Update(bool selected, bool high, string hex)
            {
                var color = Appearance.Brush(hex);
                _dot.Fill = _custom && !selected ? _wheel : color;
                _dot.Stroke = high ? SystemColors.WindowTextBrush : Brushes.Transparent;
                _ring.SetResourceReference(Shape.StrokeProperty, high ? "Ink" : "Link");
                _check.Stroke = Appearance.TextOn(color.Color);
                _ring.Visibility = _check.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
                // 英文 Custom 加粗会在某些 DPI 下少一像素；选中状态已有勾、外环和对比色。
                _label.FontWeight = selected && !_custom ? FontWeights.Bold : FontWeights.Normal;
                _label.SetResourceReference(TextBlock.ForegroundProperty, selected ? (high ? "Ink" : "Link") : "Hint");
                if (selected) Button.SetResourceReference(AutomationProperties.ItemStatusProperty, "ThemeSelected");
                else Button.ClearValue(AutomationProperties.ItemStatusProperty);
                AutomationProperties.SetHelpText(Button, selected ? hex : string.Empty);
            }

            // 矢量色环只作为「自定义」入口图标，随 DPI 缩放，不引入新的位图依赖。
            private static Brush CreateWheel()
            {
                var drawing = new DrawingGroup();
                var colors = new[] { Colors.Red, Colors.Yellow, Colors.Lime, Colors.Cyan, Colors.Blue, Colors.Magenta, Colors.Red };
                using (var context = drawing.Open())
                {
                    for (int i = 0; i < 6; i++)
                    {
                        double angle = Math.PI * i / 3;
                        Point start = new Point(Math.Cos(angle), Math.Sin(angle));
                        Point end = new Point(Math.Cos(angle + Math.PI / 3), Math.Sin(angle + Math.PI / 3));
                        var slice = new StreamGeometry();
                        using (var path = slice.Open())
                        {
                            path.BeginFigure(new Point(), true, true);
                            path.LineTo(start, true, false);
                            path.ArcTo(end, new Size(1, 1), 0, false, SweepDirection.Clockwise, true, false);
                        }
                        var fill = new LinearGradientBrush(colors[i], colors[i + 1], start, end) { MappingMode = BrushMappingMode.Absolute };
                        context.DrawGeometry(fill, null, slice);
                    }
                    context.DrawEllipse(new RadialGradientBrush(Colors.White, Colors.Transparent), null, new Point(), 1, 1);
                }
                var brush = new DrawingBrush(drawing);
                brush.Freeze();
                return brush;
            }
        }
    }
}
