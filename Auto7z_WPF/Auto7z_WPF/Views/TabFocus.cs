using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace Auto7z_WPF
{
    // 只标记本次键盘导航的实际落点；不改变键盘焦点，也不接管控件的按键处理。
    public static class TabFocus
    {
        public static readonly DependencyProperty TrackProperty = DependencyProperty.RegisterAttached(
            "Track", typeof(bool), typeof(TabFocus), new PropertyMetadata(false, OnTrackChanged));

        public static bool GetTrack(Window window) => (bool)window.GetValue(TrackProperty);
        public static void SetTrack(Window window, bool value) => window.SetValue(TrackProperty, value);

        private static readonly DependencyPropertyKey _visibleKey = DependencyProperty.RegisterAttachedReadOnly(
            "Visible", typeof(bool), typeof(TabFocus), new PropertyMetadata(false));
        public static readonly DependencyProperty VisibleProperty = _visibleKey.DependencyProperty;
        public static bool GetVisible(DependencyObject element) => (bool)element.GetValue(VisibleProperty);

        // Inherited by each window's visual tree.  Keyboard navigation hides stale
        // hover visuals without changing IsMouseOver or moving the real pointer.
        private static readonly DependencyPropertyKey _mouseVisualEnabledKey = DependencyProperty.RegisterAttachedReadOnly(
            "MouseVisualEnabled", typeof(bool), typeof(TabFocus),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));
        public static readonly DependencyProperty MouseVisualEnabledProperty = _mouseVisualEnabledKey.DependencyProperty;
        public static bool GetMouseVisualEnabled(DependencyObject element) => (bool)element.GetValue(MouseVisualEnabledProperty);

        private static readonly DependencyProperty _lastPointerProperty = DependencyProperty.RegisterAttached(
            "LastPointer", typeof(Point), typeof(TabFocus),
            new PropertyMetadata(new Point(double.NaN, double.NaN)));

        private static readonly DependencyProperty _navigationKeyProperty = DependencyProperty.RegisterAttached(
            "NavigationKey", typeof(KeyEventArgs), typeof(TabFocus));

        private static void OnTrackChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
        {
            var window = (Window)target;
            if ((bool)e.NewValue)
            {
                window.SetValue(_mouseVisualEnabledKey, true);
                window.PreviewKeyDown += OnPreviewKeyDown;
                window.KeyDown += OnKeyDown;
                window.PreviewKeyUp += ClearKey;
                window.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus), true);
                window.PreviewMouseMove += OnMouseMove;
                window.PreviewMouseDown += OnPointer;
                window.PreviewMouseWheel += OnPointer;
                window.PreviewTouchDown += OnPointer;
                window.PreviewStylusDown += OnPointer;
                window.Deactivated += OnPointer;
                window.Closed += OnClosed;
            }
            else
            {
                window.PreviewKeyDown -= OnPreviewKeyDown;
                window.KeyDown -= OnKeyDown;
                window.PreviewKeyUp -= ClearKey;
                window.RemoveHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus));
                window.PreviewMouseMove -= OnMouseMove;
                window.PreviewMouseDown -= OnPointer;
                window.PreviewMouseWheel -= OnPointer;
                window.PreviewTouchDown -= OnPointer;
                window.PreviewStylusDown -= OnPointer;
                window.Deactivated -= OnPointer;
                window.Closed -= OnClosed;
                OnPointer(window, EventArgs.Empty);
                window.ClearValue(_lastPointerProperty);
            }
        }

        // 对话框在预览阶段就换焦，主题组及 Ctrl(+Shift)+Tab 由 WPF 自行导航。
        // 只观察，不接管按键；三模式仍由 ModeFocus 在成功换焦后显式标记。
        private static bool IsArrow(Key key) => key == Key.Left || key == Key.Right || key == Key.Up || key == Key.Down;

        private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            ClearKey(sender, e);
            var source = e.OriginalSource;
            bool arrow = IsArrow(e.Key) && !(source is TextBox || source is ComboBox || source is ComboBoxItem || source is RadioButton);
            bool switchTab = e.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control;
            if (arrow || switchTab)
                ((Window)sender).SetValue(_navigationKeyProperty, e);
        }

        // 有焦点时只接受冒泡到窗体、未被控件消费的 Tab，且只认领一次焦点转移。
        private static void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
                ((Window)sender).SetValue(_navigationKeyProperty, e);
        }

        private static void ClearKey(object sender, EventArgs e) => ((Window)sender).ClearValue(_navigationKeyProperty);

        private static bool IsCurrentKey(Window window, Key key)
        {
            const int WM_KEYDOWN = 0x0100;
            var message = ComponentDispatcher.CurrentKeyboardMessage;
            return message.message == WM_KEYDOWN && message.wParam == new IntPtr(KeyInterop.VirtualKeyFromKey(key)) &&
                   HwndSource.FromHwnd(message.hwnd)?.RootVisual == window && window.IsActive;
        }

        // 只给设置页原有的布局后换焦保留本次按键；指针接管、失活或其他焦点/输入会撤销它。
        internal static void TrackPageKey(Window window, KeyEventArgs e)
        {
            if (!GetTrack(window) || !IsCurrentKey(window, e.Key)) return;
            RememberPointer(window);
            window.SetValue(_navigationKeyProperty, e);
        }

        internal static bool IsPendingKey(Window window, KeyEventArgs e) => window.GetValue(_navigationKeyProperty) == e;

        // 无焦点的首个 Tab 没有路由按键事件；方向键必须从原焦点发起，且仍在本窗该消息内。
        private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var window = (Window)sender;
            var key = (KeyEventArgs)window.GetValue(_navigationKeyProperty);
            ClearKey(window, e);
            var navigation = key?.Key ?? Key.Tab;
            bool plainTab = navigation == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None;
            if ((navigation != Key.Tab && !IsArrow(navigation)) || !IsCurrentKey(window, navigation) ||
                Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin) ||
                (!plainTab && (e.OldFocus == null || e.NewFocus is ComboBoxItem)) ||
                (e.OldFocus != null && (key == null || key.Handled || key.OriginalSource != e.OldFocus)) ||
                !(e.NewFocus is FrameworkElement element)) return;

            Show(element);
        }

        // 显式换焦与原生导航共用同一提示和清理逻辑。
        internal static void Show(FrameworkElement element)
        {
            if (!element.IsKeyboardFocused || GetVisible(element)) return;
            var window = Window.GetWindow(element);
            if (window == null || !window.IsActive || !GetTrack(window)) return;
            window.SetValue(_mouseVisualEnabledKey, false);
            RememberPointer(window);
            element.SetValue(_visibleKey, true);
            element.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus), true);
        }

        private static void RememberPointer(Window window)
        {
            if (TryGetScreenPosition(window, Mouse.GetPosition(window), out var point))
                window.SetValue(_lastPointerProperty, point);
            else
                window.ClearValue(_lastPointerProperty);
        }

        private static void OnMouseMove(object sender, MouseEventArgs e)
        {
            var window = (Window)sender;
            if (!TryGetScreenPosition(window, e.GetPosition(window), out var point)) return;
            var previous = (Point)window.GetValue(_lastPointerProperty);
            window.SetValue(_lastPointerProperty, point);
            // A same-coordinate routed/synthetic move must not switch input mode.
            if (!IsFinite(previous) || (point.X == previous.X && point.Y == previous.Y)) return;
            OnPointer(window, e);
        }

        // 点击已聚焦的控件不会再触发焦点事件，必须提前撤销提示。
        private static void OnPointer(object sender, EventArgs e)
        {
            var window = (Window)sender;
            window.SetValue(_mouseVisualEnabledKey, true);
            window.ClearValue(_lastPointerProperty);
            ClearKey(window, e);
            if (window.IsKeyboardFocusWithin && Keyboard.FocusedElement is FrameworkElement element)
                Hide(element);
        }

        private static void OnClosed(object sender, EventArgs e) => OnPointer(sender, e);

        private static bool TryGetScreenPosition(Window window, Point position, out Point screen)
        {
            if (!IsFinite(position)) { screen = default(Point); return false; }
            try { screen = window.PointToScreen(position); return IsFinite(screen); }
            catch (InvalidOperationException) { screen = default(Point); return false; }
        }

        private static bool IsFinite(Point point) =>
            !double.IsNaN(point.X) && !double.IsInfinity(point.X) &&
            !double.IsNaN(point.Y) && !double.IsInfinity(point.Y);

        private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e) => Hide((FrameworkElement)sender);

        private static void Hide(FrameworkElement element)
        {
            if (!GetVisible(element)) return;
            element.RemoveHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus));
            element.ClearValue(_visibleKey);
        }
    }
}
