using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 无边框窗口的通用交互：拖动窗体、键盘激活自绘按钮与左右方向键切换焦点。
    /// </summary>
    public static class WindowHelper
    {
        #region 窗体拖动
        /// <summary>让整个窗口都能拖动，但按在可交互控件上时不拖，静止的点击更不会被拖动吞掉。</summary>
        /// <param name="window">目标窗口。</param>
        public static void EnableWindowDragging(Window window)
        {
            if (window == null) return;

            // 按下的起点。null = 这次按下不属于「可以拖动」的按下。
            //
            // **拖动改到「移动达到阈值」才启动，而不是在按下那一刻就 DragMove()。**
            //
            // 在按下那一刻调用 DragMove() 会进入一个模态的移动循环，循环里按下的抬起事件
            // 不会交给控件 —— 控件收不到完整的点击，用户看到的就是「点了没反应，再点一次
            // （双击）才有反馈」。是否触发取决于这一下按在控件的哪个像素上，于是表现为概率性。
            //
            // 改成阈值启动后：按下不动就松手 = 一次正常点击，永远不会被拖动吞掉；
            // 按住移动，任一方向达到系统拖动阈值才进入拖动，拖动本身的手感不变。
            Point? pressOrigin = null;

            window.MouseLeftButtonDown += (s, e) =>
            {
                // 每次按下都先作废上一次的起点，避免上一次没收到抬起时留下陈旧状态。
                pressOrigin = null;

                if (e.ChangedButton != MouseButton.Left) return;

                // 已经被某个控件消费掉的按下不属于窗口（例如进度窗的最小化/关闭自己置了 Handled）。
                if (e.Handled) return;

                // 按在可交互的东西上就不拖：这次按下属于那个控件。
                if (!ShouldStartDrag(e.OriginalSource as DependencyObject, window)) return;

                pressOrigin = e.GetPosition(window);
            };

            window.MouseMove += (s, e) =>
            {
                if (pressOrigin == null) return;

                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    pressOrigin = null;
                    return;
                }

                Point origin = pressOrigin.Value;
                Point now = e.GetPosition(window);

                // 移动不够就还不算拖动：静止点击必须原样落给控件。
                if (!ExceedsDragThreshold(origin, now))
                {
                    return;
                }

                pressOrigin = null;

                try
                {
                    window.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // 鼠标键在 DragMove 之前就松开时会抛这个异常，属于正常竞态，忽略即可。
                }
            };

            window.MouseLeftButtonUp += (s, e) => pressOrigin = null;

            // 鼠标离开窗口后收不到抬起事件；不清掉起点的话，之后在窗口外按下再移回来
            // 会凭一个陈旧起点凭空拖起窗口。
            window.MouseLeave += (s, e) => pressOrigin = null;
        }

        /// <summary>
        /// 这一次按下该不该被当成「拖动窗口」的候选。
        /// </summary>
        /// <param name="source">命中的元素（<see cref="RoutedEventArgs.OriginalSource"/>）。</param>
        /// <param name="window">窗口本体；窗口自己的输入绑定不算「可交互元素」。</param>
        /// <returns>true = 可以拖动；false = 这次点击属于某个可交互元素。</returns>
        public static bool ShouldStartDrag(DependencyObject source, Window window)
        {
            return !IsInteractive(source, window);
        }

        /// <summary>
        /// 从按下点移动到当前位置，水平或垂直位移是否达到对应的系统拖动阈值。
        ///
        /// 阈值用系统自己的值：用户调过鼠标设置时，这里的手感跟着变。
        /// </summary>
        /// <param name="origin">按下时的位置。</param>
        /// <param name="current">当前位置。</param>
        public static bool ExceedsDragThreshold(Point origin, Point current)
        {
            return Math.Abs(current.X - origin.X) >= SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(current.Y - origin.Y) >= SystemParameters.MinimumVerticalDragDistance;
        }
        #endregion

        #region 命中判定：这次按下落在什么上面
        /// <summary>
        /// 命中元素是否落在可交互元素上：从它自己一路向上找到窗口，任意一个祖先算就算。
        ///
        /// **必须向上找，不能只看命中的那一个元素。** 按在按钮上时命中的是按钮模板里的
        /// Border / TextBlock，而不是按钮本身；只判断命中元素会把所有按钮都误判成
        /// 「空白处」，于是按在按钮上也能把窗口拖走。
        /// </summary>
        /// <param name="source">命中的元素。</param>
        /// <param name="window">窗口本体；为 null 时一路走到树的根。</param>
        public static bool IsInteractive(DependencyObject source, Window window = null)
        {
            DependencyObject current = source;

            // 上限只是防呆：可视化树不会有这么深，写死上限可避免异常结构下的死循环。
            for (int guard = 0; current != null && guard < 512; guard++)
            {
                // 窗口自己带输入绑定（主窗口的 Ctrl+S）不代表窗口任何位置都算按钮，
                // 所以到窗口这一层就停，不再往下判。
                if (window != null && ReferenceEquals(current, window)) break;

                if (IsInteractiveSelf(current)) return true;

                current = GetParent(current);
            }

            return false;
        }

        private static bool IsInteractiveSelf(DependencyObject element)
        {
            // 真正的交互控件。ButtonBase 覆盖 Button / ToggleButton / RadioButton / CheckBox / RepeatButton。
            if (element is ButtonBase
                || element is TextBoxBase
                || element is PasswordBox
                || element is ComboBox
                || element is ListBoxItem
                || element is TabItem
                || element is ScrollBar
                || element is Slider
                || element is MenuItem
                || element is Thumb)
            {
                return true;
            }

            // 自绘标题栏的「按钮」不是控件：它们是 Grid / TextBlock / Path 加一条 MouseBinding。
            // 判据用「自己声明了输入绑定」，这样任何新加的自绘按钮自动受保护，不必再改这里。
            var ui = element as UIElement;
            if (ui != null && ui.InputBindings.Count > 0) return true;

            // 手型光标是「这里可以点」的既有约定（标题、超链接、页签模板都是它）。
            var frameworkElement = element as FrameworkElement;
            if (frameworkElement != null && ReferenceEquals(frameworkElement.Cursor, Cursors.Hand)) return true;

            return false;
        }

        private static DependencyObject GetParent(DependencyObject element)
        {
            try
            {
                if (element is Visual || element is System.Windows.Media.Media3D.Visual3D)
                {
                    DependencyObject visualParent = VisualTreeHelper.GetParent(element);
                    if (visualParent != null) return visualParent;
                }

                // Run / Hyperlink 这类内容元素不在可视化树里，父级只能走逻辑树。
                return LogicalTreeHelper.GetParent(element);
            }
            catch (InvalidOperationException)
            {
                // 元素已经脱离树（弹出层关闭后的残留）时拿不到父级，按「到顶」处理。
                return null;
            }
        }
        #endregion

        #region 键盘激活自绘按钮
        /// <summary>
        /// 让自绘的「按钮」（Grid / TextBlock 加一条 MouseBinding）能被回车与空格触发。
        ///
        /// 标题与最小化/关闭不是 <see cref="ButtonBase"/>：它们能被 Tab 停靠
        /// （<c>Focusable="True"</c>），但按回车或空格时没有任何默认动作 ——
        /// 键盘用户能走到它面前却按不动。只接鼠标的绑定与只接键盘的这条路径在这里补齐，
        /// 优先使用左键单击绑定的命令；没有相应命令时补发路由事件。
        /// </summary>
        /// <param name="window">目标窗口。</param>
        /// <param name="elements">要激活的元素。</param>
        public static void EnableKeyboardActivation(Window window, params UIElement[] elements)
        {
            if (window == null || elements == null || elements.Length == 0) return;

            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != Key.Enter && e.Key != Key.Space) return;
                if (e.Handled) return;

                UIElement target = FindOwner(Keyboard.FocusedElement as DependencyObject, elements);
                if (target == null) return;

                Activate(target);
                // 置 Handled：否则空格还会顺着焦点元素再触发一次默认动作。
                e.Handled = true;
            };
        }

        /// <summary>焦点所在的元素（或它的任一祖先）是不是给定元素之一。</summary>
        private static UIElement FindOwner(DependencyObject focused, UIElement[] elements)
        {
            DependencyObject current = focused;

            for (int guard = 0; current != null && guard < 512; guard++)
            {
                foreach (UIElement element in elements)
                {
                    if (ReferenceEquals(current, element)) return element;
                }

                current = GetParent(current);
            }

            return null;
        }

        internal static int GetMonotonicMilliseconds()
        {
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp();
            long frequency = System.Diagnostics.Stopwatch.Frequency;
            return unchecked((int)((ticks / frequency) * 1000
                + (ticks % frequency) * 1000 / frequency));
        }

        // 标题按钮和关于页链接与键盘共用默认操作（进度窗是请求取消，不是直接关窗）。
        // 异步返回，避免阻塞辅助工具；排队期间窗口可能关闭或控件变为禁用。
        internal static void InvokeFromAutomation(UIElement element)
        {
            if (!element.IsEnabled) throw new ElementNotEnabledException();
            element.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (element.IsVisible && element.IsEnabled) Activate(element);
            }));
        }

        private static void Activate(UIElement element)
        {
            // 与鼠标走同一条绑定：找它自己的「左键单击」绑定并执行。
            foreach (InputBinding binding in element.InputBindings)
            {
                var mouseBinding = binding as MouseBinding;
                if (mouseBinding == null || mouseBinding.MouseAction != MouseAction.LeftClick) continue;

                ICommand command = mouseBinding.Command;
                if (command == null) continue;

                object parameter = mouseBinding.CommandParameter;
                if (command.CanExecute(parameter)) command.Execute(parameter);
                return;
            }

            // 未找到带非空命令的左键单击绑定时，补发左键按下与抬起事件。
            // 已找到命令但 CanExecute 为 false 时，上面已返回，不补发事件。
            // WPF 的 MouseButtonEventArgs 要求毫秒时间戳。Stopwatch 提供单调时钟，
            // 先拆分商余数转换，避免长时间运行时 ticks * 1000 溢出。
            int timestamp = GetMonotonicMilliseconds();

            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, timestamp, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                Source = element
            });

            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, timestamp, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent,
                Source = element
            });
        }
        #endregion

        #region 方向键导航
        /// <summary>左右方向键在两个元素之间移动焦点。</summary>
        /// <param name="window">目标窗口。</param>
        /// <param name="left">左侧元素。</param>
        /// <param name="right">右侧元素。</param>
        public static void EnableArrowNavigation(Window window, FrameworkElement left, FrameworkElement right)
        {
            if (window == null || left == null || right == null) return;

            window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Left && IsFocusedOn(right))
                {
                    e.Handled = MoveFocusTo(left);
                }
                else if (e.Key == Key.Right && IsFocusedOn(left))
                {
                    e.Handled = MoveFocusTo(right);
                }
            };
        }

        private static bool IsFocusedOn(FrameworkElement element)
        {
            var focused = Keyboard.FocusedElement as FrameworkElement;
            return focused != null && ReferenceEquals(focused, element);
        }

        private static bool MoveFocusTo(FrameworkElement element)
        {
            // 单键提示的取消键已折叠，不向隐藏控件转移焦点或吞掉未处理的键。
            return element.IsVisible && element.IsEnabled && element.Focusable && element.Focus();
        }
        #endregion
    }
}
