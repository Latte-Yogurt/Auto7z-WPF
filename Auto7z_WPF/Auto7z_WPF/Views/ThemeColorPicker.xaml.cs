using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Auto7z_WPF
{
    internal partial class ThemeColorPicker : Window
    {
        private readonly ThemeColorPickerViewModel _vm;

        internal string Current => _vm.Current;

        internal ThemeColorPicker(string initial, Action<string> preview)
        {
            InitializeComponent();
            _vm = new ThemeColorPickerViewModel(initial, preview);
            DataContext = _vm;
            _vm.RequestClose += confirmed =>
            {
                // 只有确认返回 true。取消、Esc 和系统关闭统一交由主窗回退预览。
                if (IsVisible) DialogResult = confirmed;
            };
            _vm.ChannelsChanged += PositionMarkers;
            Hex.LostKeyboardFocus += delegate { _vm.NormalizeHex(); };
            // 焦点在取消按钮上时，回车不能被窗口默认的「应用」抢走。
            CancelButton.PreviewKeyDown += (sender, e) =>
            {
                if (e.Key != Key.Return) return;
                e.Handled = true;
                _vm.CancelCommand.Execute(null);
            };
            RegisterZone(Plane);
            RegisterZone(Hue);
            PlaneTrack.SizeChanged += delegate { PositionMarkers(); };
            HueTrack.SizeChanged += delegate { PositionMarkers(); };
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 按钮自行处理按下事件；只有标题和空白位置可拖动窗口。
            if (e.LeftButton == MouseButtonState.Pressed && !ApplyButton.IsMouseOver && !CancelButton.IsMouseOver)
                DragMove();
        }

        private void RegisterZone(Border zone)
        {
            zone.MouseLeftButtonDown += Zone_MouseLeftButtonDown;
            zone.MouseMove += Zone_MouseMove;
            zone.MouseLeftButtonUp += Zone_MouseLeftButtonUp;
            zone.PreviewKeyDown += Zone_PreviewKeyDown;
        }

        private void Zone_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var zone = (Border)sender;
            zone.Focus();
            zone.CaptureMouse();
            SelectPoint(zone, e);
            e.Handled = true;
        }

        private void Zone_MouseMove(object sender, MouseEventArgs e)
        {
            var zone = (Border)sender;
            if (!zone.IsMouseCaptured) return;
            if (e.LeftButton == MouseButtonState.Pressed) SelectPoint(zone, e);
            else zone.ReleaseMouseCapture();
        }

        private void Zone_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var zone = (Border)sender;
            if (!zone.IsMouseCaptured) return;
            zone.ReleaseMouseCapture();
            SelectPoint(zone, e);
            e.Handled = true;
        }

        private void SelectPoint(Border zone, MouseEventArgs e)
        {
            // 在实际色域内计算坐标，不把焦点边框、圆角和 DPI 舍入计入颜色值。
            Canvas track = zone == Hue ? HueTrack : PlaneTrack;
            if (track.ActualWidth <= 0 || track.ActualHeight <= 0) return;
            Point point = e.GetPosition(track);
            double x = point.X / track.ActualWidth;
            if (zone == Hue) _vm.SelectHue(x);
            else _vm.SelectPlane(x, 1 - point.Y / track.ActualHeight);
        }

        private void Zone_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            int dx = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
            int dy = e.Key == Key.Up ? 1 : e.Key == Key.Down ? -1 : 0;
            if (dx == 0 && dy == 0) return;
            bool coarse = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            if (sender == Hue) _vm.MoveHue(dx + dy, coarse);
            else _vm.MovePlane(dx, dy, coarse);
            e.Handled = true;
        }

        private void PositionMarkers()
        {
            Canvas.SetLeft(Target, _vm.Saturation * PlaneTrack.ActualWidth - Target.Width / 2);
            Canvas.SetTop(Target, (1 - _vm.Value) * PlaneTrack.ActualHeight - Target.Height / 2);
            Canvas.SetLeft(HueTarget, _vm.Hue / 360 * HueTrack.ActualWidth - HueTarget.Width / 2);
            Canvas.SetTop(HueTarget, (HueTrack.ActualHeight - HueTarget.Height) / 2);
        }
    }
}
