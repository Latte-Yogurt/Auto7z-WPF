using Auto7z_WPF.Models;
using Auto7z_WPF.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Auto7z_WPF
{
    public partial class MainWindow : Window
    {
        #region 字段与常量

        // 收起态的窗口宽度与高度；展开时宽度翻倍，动画与复位都按这组基准值算。
        private readonly int _width = 260;
        private readonly int _height = 260;

        private bool _isExpanded;
        private readonly MainWindowViewModel _vm;

        private const int GWL_STYLE = -16;
        // 供 SetWindowLong 使用：ResizeMode 只挡拖边框，系统菜单里的「最大化」要另外摘掉。
        private const int WS_MAXIMIZEBOX = 0x00010000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        #endregion
        #region 构造与初始化
        public MainWindow() : this(null) { }

        // 已初始化的模型可直接用于离屏布局；设计器不应读取配置或同步外壳。
        internal MainWindow(MainWindowViewModel model)
        {
            InitializeComponent();
            if (System.ComponentModel.DesignerProperties.GetIsInDesignMode(this)) return;
            // 旧自动化标识也作为名称别名，兼容通过窗口 FindName 定位选项行的调用方。
            RegisterName(AutomationProperties.GetAutomationId(CompressionOptionsRow), CompressionOptionsRow);
            RegisterName(AutomationProperties.GetAutomationId(FileNameEncryptionRow), FileNameEncryptionRow);

            // 先按收起态摆好列宽与侧栏可见性，省得构造期间侧栏闪一下。
            SetGridColumnLength();
            SetSidePanelVisibility();

            _vm = model ?? new MainWindowViewModel();

            // ViewModel 不直接持有窗口引用，关闭、最小化、关于都靠事件回传到窗口上执行。
            _vm.RequestClose += (s, e) => Close();
            _vm.RequestMinimize += (s, e) => WindowState = WindowState.Minimized;
            _vm.RequestShowAbout += (s, e) => ShowAboutWindow();

            // 异步投递，避免在 IsBusy 的完成通知栈中同步启动下一批。
            _vm.QueueUnblocked += ScheduleQueueProcessing;


            // 先读取配置再绑定。便携模式由磁盘探测，不通过属性 setter 加载。
            if (model == null)
            {
                _vm.LoadConfig();
                _vm.ApplyLanguage();
            }
            DataContext = _vm;
            InitializeAppearance();

            InitializeFormSize();
            InitializeFormControlButton();
            // 配置加载后再订阅以下通知，更新任务反馈和分卷输入提示。

            _vm.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(_vm.ResultText))
                {
                    // 结果文案可能在任务线程上产生，用 BeginInvoke 转回界面线程再碰控件。
                    string resultText = _vm.ResultText;
                    // 三态取值必须在任务线程上先取好：BeginInvoke 之后再读可能已被下一条结果改写。
                    ResultSeverity severity = _vm.IsResultFailed ? ResultSeverity.Failed
                        : _vm.IsResultWarning ? ResultSeverity.Warning
                        : ResultSeverity.Success;
                    Dispatcher.BeginInvoke(new Action(() => ShowResult(resultText, severity)));
                }

                // 与结果共用同一 Dispatcher 队列：前批已投递的结果先显示，再由新批清掉。
                if (e.PropertyName == nameof(_vm.IsBusy))
                {
                    bool starting = _vm.IsBusy;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // 收尾时保留本批仍在计时的三态结果；没有结果才撤下进度绑定。
                        if (starting || _resultTimer?.IsEnabled != true) ClearResult();
                        UpdateCloseButtonToolTip();
                    }));
                }
                if (e.PropertyName == nameof(_vm.IsVolumeInvalid)) UpdateVolumeTip();
            };

            // 窗口接收文件拖放并尝试入队；输出路径框解析成功时只更新输出目录。
            AllowDrop = true;
            DragEnter += Window_DragEnter;
            Drop += Window_Drop;

            MouseDown += Window_MouseDown;
            // 关闭按钮的左键由 XAML 的命令处理，右键取消要在它上面单独挂一遍。
            CloseButton.MouseDown += CloseButton_MouseDown;

            // TextBox 内部会消化拖放事件，只挂冒泡的 DragOver 与 Drop 收不到，必须同时接 Preview。
            TextBox_FilePath.PreviewDragOver += TextBox_FilePath_PreviewDragOver;
            TextBox_FilePath.PreviewDrop += TextBox_FilePath_PreviewDrop;
            TextBox_FilePath.DragOver += TextBox_FilePath_DragOver;
            TextBox_FilePath.Drop += TextBox_FilePath_Drop;

            // 关窗前要取消任务并回收 7z 进程，统一交给 ViewModel 处理。
            Closing += Window_Closing;

            // 窗口去掉了系统标题栏（WindowChrome 把整窗当作标题栏），拖动、最小化、关闭都只能自己接。
            WindowHelper.EnableWindowDragging(this);

            // 标题与最小化/关闭是 Grid/TextBlock 而不是 Button：Tab 能停在它们上面
            // （XAML 里 Focusable="True"），但回车与空格默认什么也不做，键盘激活在这里补上。
            WindowHelper.EnableKeyboardActivation(this, Auto7zTitle, MinimizeButton, CloseButton);

            // 首屏的提示文案同样来自语言资源，构造末尾补一次。
            AttachSettingToolTips();
            UpdateCloseButtonToolTip();
        }

        #endregion
        #region 结果提示与工具提示
        private const int ResultDisplayMilliseconds = 5000;
        // 结果只停留几秒就自动消失，计时器懒建一次并反复重启，避免叠加多个 Tick。
        private DispatcherTimer _resultTimer;

        private void ShowResult(string text, ResultSeverity severity)
        {
            // 懒建：构造阶段不碰 DispatcherTimer。
            if (_resultTimer == null)
            {
                _resultTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ResultDisplayMilliseconds) };
                _resultTimer.Tick += (s, e) => ClearResult();
            }

            if (string.IsNullOrEmpty(text))
            {
                ClearResult();
                return;
            }

            // 直接写 Text 会压过样式里的绑定与悬停触发器，这里正需要结果文字盖住提示。
            MainText.Text = text;

            // 三态分别引用成功、失败和警告画刷；高对比度下可使用同一系统文字色。
            // 若只有成功和失败两态，带警告的结果也可能被涂成红色。
            // 例如部分输入被跳过时可以显示警告，不能据此判断整批是否成功交付。
            switch (severity)
            {
                case ResultSeverity.Failed:
                    MainText.SetResourceReference(TextBlock.ForegroundProperty, "ResultFailure");
                    break;
                case ResultSeverity.Warning:
                    MainText.SetResourceReference(TextBlock.ForegroundProperty, "ResultWarning");
                    break;
                default:
                    MainText.SetResourceReference(TextBlock.ForegroundProperty, "ResultSuccess");
                    break;
            }

            // 每条结果重新计时，免得上一条的 Tick 提前清掉这一条。
            _resultTimer.Stop();
            _resultTimer.Start();
        }

        private void ClearResult()
        {
            _resultTimer?.Stop();
            MainText.ClearValue(TextBlock.TextProperty);
            MainText.ClearValue(TextBlock.ForegroundProperty);
            // 进行中让准备/进度高于设置和悬停提示，空闲时完全交还给原样式。
            if (_vm.IsBusy)
                MainText.SetBinding(TextBlock.TextProperty, new Binding(nameof(_vm.MainText)) { Mode = BindingMode.OneWay });
        }

#if DEBUG
        /// <summary>
        /// 测试钩子：驱动结果行走一遍 ShowResult，并回报实际刷到界面上的颜色与文本。
        ///
        /// 存在的理由：ShowResult 在 MainText.Foreground 上设置动态资源引用，
        /// 既不在 ViewModel 里、也没有 XAML 绑定。ViewModel 层的探针只看得到
        /// IsResultFailed / IsResultWarning 这两个标志，看不到真正显示出来的颜色 ——
        /// 而「三态被压成两态、警告被涂成红色」这类回归恰恰只体现在颜色上。
        ///
        /// 走这个钩子而不是反射 Application._resourceAssembly：那个私有静态字段
        /// 是 WPF 内部实现，改版就可能失效；钩子则跟着产品源码一起编译，稳得多。
        ///
        /// **整段包在 #if DEBUG 里：Release 交付物中这个方法不存在。**
        /// </summary>
        public void ProbeResultAppearance(string text, Models.ResultSeverity severity,
            out byte r, out byte g, out byte b, out string shownText)
        {
            ShowResult(text, severity);

            // 让 DispatcherTimer 与样式回落有机会跑完。
            Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Background);

            SolidColorBrush brush = MainText.Foreground as SolidColorBrush;
            Color color = brush == null ? Colors.Transparent : brush.Color;
            r = color.R;
            g = color.G;
            b = color.B;
            shownText = MainText.Text;
        }

        /// <summary>
        /// 测试钩子：清空结果行，供下一次断言从干净状态开始。
        /// 与 <see cref="ProbeResultAppearance"/> 一样只在 Debug 构建里存在。
        /// </summary>
        public void ProbeClearResult()
        {
            ClearResult();
            Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Background);
        }

        /// <summary>
        /// 测试钩子：回报结果行的 Foreground 是否还有本地值。
        /// 空文本时应当回落到样式（UnsetValue），否则残留色会盖住悬停提示。
        /// </summary>
        public bool ProbeResultForegroundIsLocal()
        {
            return MainText.ReadLocalValue(TextBlock.ForegroundProperty) != DependencyProperty.UnsetValue;
        }
#endif

        #endregion
        #region 工具提示
        private void UpdateCloseButtonToolTip()
        {
            // 运行中把提示换成「右键可取消」——这个入口没有按钮，只能靠提示告诉用户。
            string key = _vm.IsBusy ? "Tip_CloseButtonCancel" : "Tip_CloseButton";
            SetToolTip(CloseButton, key);
        }

        private void UpdateVolumeTip()
        {
            if (_vm.IsVolumeInvalid) SetToolTip(TextBox_Volume, "Tip_Volume_Invalid");
            else SetToolTip(TextBox_Volume, "Tip_Volume");
        }

        private static void SetToolTip(FrameworkElement target, string resourceKey)
        {
            // 关闭的弹层不在窗口树内，收不到换词典通知。资源挂在所属控件上，
            // 弹层和读屏共用同一份 HelpText，切换忙闲或输入状态也只换键。
            target.SetResourceReference(AutomationProperties.HelpTextProperty, resourceKey);
            if (target.ToolTip is ToolTip) return;

            var label = new TextBlock { MinHeight = 28, Height = double.NaN };
            label.SetResourceReference(StyleProperty, "SettingsToolTipTextStyle");
            label.SetBinding(TextBlock.TextProperty, new Binding
            {
                Source = target,
                Path = new PropertyPath(AutomationProperties.HelpTextProperty),
                Mode = BindingMode.OneWay
            });
            var tip = new ToolTip { Content = label };
            tip.SetResourceReference(StyleProperty, "SettingsToolTipStyle");
            target.ToolTip = tip;
        }

        private void AttachSettingToolTips()
        {
            SetToolTip(CheckBox_TopMost, "Tip_TopMost");
            SetToolTip(CheckBox_AutoSave, "Tip_AutoSave");
            SetToolTip(CheckBox_Portable, "Tip_Portable");
            SetToolTip(ComboBox_RuntimeMode, "Tip_RuntimeMode");
            SetToolTip(TextBox_FilePath, "Tip_OutputPath");
            UpdateVolumeTip();
            SetToolTip(ComboBox_Format, "Tip_Format");
            SetToolTip(CheckBox_SolidMode, "Tip_SolidMode");
            SetToolTip(CheckBox_Zstd, "Tip_Zstd");
            SetToolTip(CheckBox_ENCFileName, "Tip_EncFileName");
            SetToolTip(CheckBox_GenerateSHA256, "Tip_GenerateSHA256");
            SetToolTip(ComboBox_Algorithm, "Tip_ChecksumAlgorithm");
            SetToolTip(ComboBox_ZipLevel, "Tip_CompressionLevel");
            SetToolTip(ZipPasswordInput, "Tip_ZipPassword");
            SetToolTip(UnZipPasswordInput, "Tip_UnzipPassword");
        }

        #endregion
        #region 取消任务与标题栏按钮
        // 关闭按钮左键是关闭窗口，右键改成取消当前任务：直接关窗会带走正在跑的 7z 并留下半截归档。
        private void CloseButton_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!TryCancelTaskByRightClick(e)) return;

            e.Handled = true;
        }

        // 整个窗口的右键也走同一条判定，落点是否在关闭按钮内由下面统一核对。
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!TryCancelTaskByRightClick(e)) return;

            e.Handled = true;
        }

        // 右键事件会从子元素冒泡上来，必须复核落点确实在关闭按钮内，否则窗口任意处右键都会取消任务。
        private bool TryCancelTaskByRightClick(MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Right) return false;
            if (!_vm.IsBusy) return false;

            Point position = e.GetPosition(CloseButton);
            if (position.X < 0 || position.Y < 0
                || position.X > CloseButton.ActualWidth || position.Y > CloseButton.ActualHeight)
            {
                return false;
            }

            _vm.CancelCurrentTask();
            return true;
        }

        #endregion
        #region 窗口尺寸与子窗口
        // 宽高各自钉死最小与最大值，等价于禁止缩放；动画改 Width 时也不会被夹住。
        private void InitializeFormSize()
        {
            Width = MinWidth = MaxWidth = _width;
            Height = MaxHeight = MinHeight = _height;
        }

        private void SetGridColumnLength()
        {
            // 收起时把侧栏那一列压到 0：控件仍留在可视树里，只是不占位置。
            RootGrid.ColumnDefinitions[0].Width = new GridLength(_width);
            RootGrid.ColumnDefinitions[1].Width = _isExpanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }

        private void SetSidePanelVisibility()
        {
            SidePanel.Visibility = _isExpanded ? Visibility.Visible : Visibility.Collapsed;
        }

        private void InitializeFormControlButton()
        {
            SourceInitialized += (s, e) =>
            {
                // 句柄创建前拿不到 HWND，改窗口样式只能挂到 SourceInitialized 上。
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int currentStyle = GetWindowLong(hwnd, GWL_STYLE);

                // 摘掉 WS_MAXIMIZEBOX 之后，任务栏右键菜单里的「最大化」随之变灰。
                SetWindowLong(hwnd, GWL_STYLE, currentStyle & ~WS_MAXIMIZEBOX);
            };
        }

        // 关于窗口是独立窗口，重复点击只激活已开的那个，不再开第二个。
        private void ShowAboutWindow()
        {
            var existingWindow = Application.Current.Windows.OfType<AboutWindow>().FirstOrDefault();
            if (existingWindow != null)
            {
                if (existingWindow.WindowState == WindowState.Minimized) existingWindow.WindowState = WindowState.Normal;
                existingWindow.Activate();
                existingWindow.Focus();
            }
            else
            {
                // 设 Owner 才能跟随主窗口的层级与最小化，也让它在任务栏归组。
                var aboutWindow = new AboutWindow { Owner = this };
                aboutWindow.Show();
            }
        }

        private void BrowseOutputFolder_Click(object sender, RoutedEventArgs e)
        {
            // 原生目录框也会泵消息。保持阻塞直至选择已提交、对话框已释放。
            _folderDialogDepth++;
            try
            {
                BrowseOutputFolder();
            }
            finally
            {
                _folderDialogDepth--;
                if (!IsBlockingDialogOpen() && !_closing && !Dispatcher.HasShutdownStarted)
                    ScheduleQueueProcessing();
            }
        }

        private void BrowseOutputFolder()
        {
            // WPF 在 .NET Framework 4.7.2 上没有选目录的对话框，借用 WinForms 那个。
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                // 对话框描述直接查找当前的 OutputPathLabel 资源，此处没有另设英文兜底。
                Description = (string)FindResource("OutputPathLabel")
            })
            {
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
                {
                    _vm.OutputPath = dialog.SelectedPath;
                }
            }
        }

        #endregion
        #region 设置页键盘滚动
        // 展开后焦点可能还在设置按钮或页签上。先滚动正文，避免 WPF 按空间位置把焦点移进下拉框。
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Handled || !SidePanel.IsVisible || ModePanel.IsKeyboardFocusWithin) return;

            // Popup 中的 Tab 会在下拉项内循环。像失焦一样收起，不提交高亮项，让原生 Tab 继续导航。
            if (e.Key == Key.Tab && (Keyboard.Modifiers & ~ModifierKeys.Shift) == 0 &&
                Keyboard.FocusedElement is ComboBoxItem item &&
                ItemsControl.ItemsControlFromItemContainer(item) is ComboBox combo && combo.IsDropDownOpen)
            {
                combo.IsDropDownOpen = false;
                return;
            }

            bool horizontal = e.Key == Key.Left || e.Key == Key.Right;
            if ((!horizontal && e.Key != Key.Up && e.Key != Key.Down) || Keyboard.Modifiers != ModifierKeys.None ||
                !(TabGR_SidePanel.Parent is TabControl tabs) || !(tabs.SelectedContent is ScrollViewer viewer)) return;

            // 保留主区和页签的左右导航、编辑光标以及主题组内移动。
            if (horizontal && !viewer.IsKeyboardFocusWithin) return;
            for (var node = Keyboard.FocusedElement as Visual; node != null && node != viewer;
                 node = VisualTreeHelper.GetParent(node) as Visual)
            {
                // 下拉项在独立的 Popup 可视树中；只认当前焦点，不依赖上一次选中或悬停。
                if (node is ComboBox || node is ComboBoxItem) return;
                if (horizontal && (node is TextBox ||
                    KeyboardNavigation.GetDirectionalNavigation(node) == KeyboardNavigationMode.Contained)) return;
            }

            if (e.Key == Key.Up || e.Key == Key.Left) viewer.LineUp();
            else viewer.LineDown();
            e.Handled = true;
        }

        // 大字号下整屏可能只有说明或输入框。滚动区暂接焦点时，下一次翻页再找可见设置项。
        private void SettingsViewer_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            var viewer = (ScrollViewer)sender;
            if (viewer.IsKeyboardFocused) TrackPageFocus(viewer, e);
        }

        // 在正文接冒泡事件：编辑框、展开的下拉列表先处理，翻页仍由外层 ScrollViewer 执行。
        private void SettingsPage_KeyDown(object sender, KeyEventArgs e)
        {
            if (((FrameworkElement)sender).Parent is ScrollViewer viewer) TrackPageFocus(viewer, e);
        }

        private void TrackPageFocus(ScrollViewer viewer, KeyEventArgs e)
        {
            if ((e.Key != Key.PageDown && e.Key != Key.PageUp) || Keyboard.Modifiers != ModifierKeys.None) return;
            if (viewer.ScrollableHeight <= 0 || !(viewer.Content is FrameworkElement page) ||
                !(Keyboard.FocusedElement is Control current) || (current != viewer && !page.IsAncestorOf(current)) ||
                current is TextBox || (current is ComboBox combo && combo.IsDropDownOpen)) return;

            double CenterY(Control c) => c.TranslatePoint(new Point(0, c.ActualHeight / 2), viewer).Y;
            double anchor = CenterY(current);
            TabFocus.TrackPageKey(this, e);
            // 等原生翻页完成布局，在下一次输入前检查；切页或焦点已改变时不抢回焦点。
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (!current.IsKeyboardFocused || !page.IsVisible) return;
                bool InView(Control c)
                {
                    double y = c.TranslatePoint(new Point(), viewer).Y;
                    return y >= 0 && y + c.ActualHeight <= viewer.ViewportHeight;
                }
                if (current != viewer && InView(current)) return;

                // 尽量停在新页的同一高度，不主动进入编辑框或下拉框，避免后续按键改变光标或选项。
                var target = PageStops(page).Where(InView).OrderBy(c => Math.Abs(CenterY(c) - anchor)).FirstOrDefault();
                bool keyboard = TabFocus.IsPendingKey(this, e);
                if (target == null || !target.Focus())
                {
                    target = viewer;
                    if (!target.Focus()) return;
                }
                if (keyboard && target != current) TabFocus.Show(target);
            }));
        }

        // 只走当前页的逻辑树，不把模板内的滚动条、下拉项等当作设置项。
        private static IEnumerable<Control> PageStops(FrameworkElement parent)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<FrameworkElement>())
            {
                if (!child.IsVisible || !child.IsEnabled) continue;
                if (child is Control control)
                {
                    if (control.Focusable && control.IsTabStop && !(control is TextBox) && !(control is ComboBox)) yield return control;
                }
                else
                {
                    foreach (var stop in PageStops(child)) yield return stop;
                }
            }
        }

        #endregion
        #region 侧栏展开与收起
        // 一次点击要同时改窗口宽度、列宽、侧栏可见性与透明度四处，状态先落在 _isExpanded 上。
        private void SettingBtn_Click(object sender, RoutedEventArgs e)
        {
            _isExpanded = !_isExpanded;
            // Tag 供样式里的 DataTrigger 使用，按钮外观的切换靠它。
            SettingButton.Tag = _isExpanded ? "Expanded" : "Collapsed";

            // 动画期间不能让 Min/Max 夹住宽度：目标值先算好，等动画结束再钉死。
            double maxWidth = _width * 2;
            double minWidth = _width;

            double targetWindowWidth = _isExpanded ? maxWidth : minWidth;
            double targetOpacity = _isExpanded ? 1 : 0;

            // 展开时先恢复侧栏列宽；收起时等淡出完成再归零。
            if (_isExpanded)
            {
                SetGridColumnLength();
                SetSidePanelVisibility();
            }

            if (_isExpanded)
            {
                // 展开要先放宽 MaxWidth，收起要先放宽 MinWidth，否则当前值会把动画卡在半路。
                MaxWidth = maxWidth;
            }
            else
            {
                MinWidth = minWidth;
            }

            // 反向点击时从当前值继续，不让旧动画的完成回调锁住新宽度。
            bool expanding = _isExpanded;
            bool animate = SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast
                && !SystemParameters.IsRemoteSession;
            if (!animate)
            {
                BeginAnimation(WidthProperty, null);
                SidePanel.BeginAnimation(OpacityProperty, null);
                Width = targetWindowWidth;
                SidePanel.Opacity = targetOpacity;
                MinWidth = MaxWidth = targetWindowWidth;
                SetSidePanelVisibility();
                SetGridColumnLength();
                return;
            }

            var duration = TimeSpan.FromMilliseconds(expanding ? 190 : 150);
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
            var windowAnim = new DoubleAnimation(targetWindowWidth, duration) { EasingFunction = easing };
            var opacityAnim = new DoubleAnimation(targetOpacity, duration) { EasingFunction = easing };
            windowAnim.Completed += (s, _) =>
            {
                if (expanding != _isExpanded) return;
                MinWidth = MaxWidth = targetWindowWidth;
                SetSidePanelVisibility();
                SetGridColumnLength();
            };
            BeginAnimation(WidthProperty, windowAnim);
            SidePanel.BeginAnimation(OpacityProperty, opacityAnim);
        }

        #endregion
        // 下拉项本身是算法对象，语言切换时只需重建显示，不按译名反向解析。
        public void RefreshAlgorithmText()
        {
            ComboBox_Algorithm.Items.Refresh();
        }

        #region 拖放与路径解析
        // 拖到输入框上的路径要落到输出目录，先看能不能解析出目录，再决定光标效果。
        private void TextBox_FilePath_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = TryGetOutputPathFromDrop(e) != null ? DragDropEffects.Copy : DragDropEffects.None;

            e.Handled = true;
        }

        private void TextBox_FilePath_PreviewDragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            e.Effects = TryGetOutputPathFromDrop(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void TextBox_FilePath_Drop(object sender, DragEventArgs e)
        {
            string path = TryGetOutputPathFromDrop(e);
            if (path == null) return;

            _vm.OutputPath = path;
            e.Handled = true;
        }

        private void TextBox_FilePath_PreviewDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            string path = TryGetOutputPathFromDrop(e);
            if (path == null) return;

            _vm.OutputPath = path;
            e.Handled = true;
        }

        private static string TryGetOutputPathFromDrop(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return null;

            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return null;

            // 逐项检查：不存在或不可访问时 Exists 可能返回 false；解析异常也不影响其余路径。
            foreach (var p in paths)
            {
                try
                {
                    // 拖进来的条目可能是文件也可能是目录：目录直接用，文件取它所在的目录。
                    if (Directory.Exists(p)) return p;

                    if (File.Exists(p))
                    {
                        string dir = Path.GetDirectoryName(p);
                        if (!string.IsNullOrWhiteSpace(dir)) return dir;
                    }
                }
                catch
                {
                    // 非法路径跳过
                }
            }

            return null;
        }


        // 窗口仅按 FileDrop 格式给出 Copy 提示，这里不检查路径是否存在。
        private void Window_DragEnter(object sender, DragEventArgs e)
        {
            e.Effects = !_closeRequested && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        // 拖放和管道共用同一条排队、分类与调度路径。
        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            EnqueueFiles(files);
        }

        #endregion
        #region 队列与任务启动
        // 单实例转发进来的列表可能为空，空批直接忽略。
        public void EnqueueFiles(string[] files)
        {
            EnqueueFiles(files, null);
        }

        /// <summary>
        /// 入队一批路径，可携带交接来的模式开关。
        /// </summary>
        /// <param name="files">待处理路径。</param>
        /// <param name="handedMode">第二个实例带来的模式（-a / -z / -uz），null 表示沿用界面模式。</param>
        public void EnqueueFiles(string[] files, string handedMode)
        {
            TryEnqueueFiles(files, handedMode);
        }

        private readonly object _queueGate = new object();
        private bool _closeRequested; // 停收后仍要处理已经确认的请求
        private bool _closing;        // 已排空，禁止迟到唤醒
        private int _folderDialogDepth;

        private bool _reviewing;
        private bool IsBlockingDialogOpen() => _reviewing || _themePicker != null || _folderDialogDepth != 0;
        internal RequestQueue Incoming => _vm.Incoming;

        internal void StartReceiving(SingleInstanceService instance)
        {
            if (_closeRequested || !IsVisible) return;
            bool opened = Incoming.Attach();
            var pending = Incoming.Pending(out int unresolved);
            _reviewing = true;
            try
            {
                // 已有消费者与占位队列后再发布；核对窗的嵌套消息泵不能提前运行后到批次。
                try { instance.StartDurableListener(CommitIncoming); }
                catch (Exception error) { HandoffStore.Report("listener", error); }
                if (!Environment.UserInteractive) return;
                if (!opened && Directory.Exists(Path.Combine(AppPaths.DataDirectory, HandoffStore.DirectoryName)))
                    NotifyQueueProblem();
                if (unresolved != 0)
                    MessageBox.Show(this, EnumText.GetFormattedText("Queue_Unresolved",
                        "有 {0} 批执行结果不明或不属于当前会话，不会重试。请核对原会话和输出。", unresolved),
                        "Auto7z", MessageBoxButton.OK, MessageBoxImage.Warning);
                if (pending.Length != 0) Incoming.Review(pending, ReviewRequest);
            }
            catch (Exception error)
            {
                HandoffStore.Report("review", error);
                if (IsVisible && !Dispatcher.HasShutdownStarted) NotifyQueueProblem();
            }
            finally
            {
                _reviewing = false;
                ScheduleQueueProcessing();
            }
        }

        private void NotifyQueueProblem()
        {
            MessageBox.Show(this, EnumText.GetErrorText("Queue_Unavailable",
                "无法确认待处理队列状态。请检查数据目录权限和可用空间，勿直接重复提交。"),
                "Auto7z", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // 未指定模式时仅展示主窗当前选择，不改写请求；实际模式仍在出队时决定。
        private static string ReviewModeText(OperationMode mode)
        {
            switch (mode)
            {
                case OperationMode.Auto: return EnumText.GetResourceText("AutoModeButton", "自动模式");
                case OperationMode.Zip: return EnumText.GetResourceText("ZipModeButton", "压缩模式");
                case OperationMode.UnZip: return EnumText.GetResourceText("UnZipModeButton", "解压模式");
                default: return mode.ToString();
            }
        }

        // 复用已有调色板、文本及按钮样式。保留是默认操作；关闭或 Esc 不运行、不删除任何请求。
        private bool? ReviewRequest(HandoffRecord row)
        {
            if (_closeRequested || Dispatcher.HasShutdownStarted) return null;
            bool? choice = null;
            var review = new Window
            {
                Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = Math.Min(560, SystemParameters.WorkArea.Width), Height = Math.Min(400, SystemParameters.WorkArea.Height),
                Title = EnumText.GetResourceText("Queue_Title", "待处理队列")
            };
            WindowTheme.Attach(review);
            review.SetResourceReference(BackgroundProperty, "Paper");
            var panel = new DockPanel { Margin = new Thickness(14) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            Button ActionButton(string text, bool? answer)
            {
                var button = new Button { Content = text, Margin = new Thickness(4), MinWidth = 88, MinHeight = 28,
                    IsDefault = answer == null, IsCancel = answer == null };
                button.SetResourceReference(StyleProperty, answer == true ? "PrimaryActionStyle" : "SecondaryActionStyle");
                button.Click += (s, e) => { choice = answer; review.Close(); };
                actions.Children.Add(button);
                return button;
            }
            var keep = ActionButton(EnumText.GetResourceText("Queue_Keep", "保留"), null);
            ActionButton(EnumText.GetResourceText("Queue_Discard", "丢弃"), false);
            ActionButton(EnumText.GetResourceText("Queue_Run", "继续"), true);
            var details = new TextBox
            {
                IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8),
                Text = EnumText.GetFormattedText("Queue_Review",
                    "此批尚未开始。请核对输入；继续将使用当前设置，路径所指内容可能已变化。{0}时间：{1}{0}数据目录：{2}{0}模式：{3}　项目数：{4}",
                    Environment.NewLine, new DateTime(row.UtcTicks, DateTimeKind.Utc).ToLocalTime(), AppPaths.DataDirectory,
                    row.Mode ?? ReviewModeText(_vm.CurrentOperationMode), row.Files.Length)
                    + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, row.Files)
            };
            details.SetResourceReference(BackgroundProperty, "Panel");
            details.SetResourceReference(ForegroundProperty, "Ink");
            panel.Children.Add(details);
            review.Content = panel;
            review.Loaded += (s, e) => keep.Focus();
            review.ShowDialog();
            return choice;
        }

        internal bool CommitIncoming(Guid id, string[] files, string handedMode)
        {
            Func<bool> commit;
            lock (_queueGate)
            {
                if (_closeRequested || !TryPostQueueProcessing()) return false;
                commit = Incoming.Reserve(id, files, handedMode);
            }
            if (commit == null) return false;
            try { return commit(); }
            finally { ScheduleQueueProcessing(); }
        }

        // 先确认唤醒已投递，再提交快照。回调进入时也要过闸，不能抢在提交前空跑。
        internal bool TryEnqueueFiles(string[] files, string handedMode)
        {
            lock (_queueGate)
            {
                return !_closeRequested && files != null && files.Length > 0
                    && TryPostQueueProcessing() && _vm.Enqueue(files, handedMode);
            }
        }

        private bool TryPostQueueProcessing()
        {
            if (_closing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return false;
            try
            {
                var wake = Dispatcher.BeginInvoke(new Action(ProcessQueue));
                // Dispatcher 关闭时可能直接返回 Aborted，并不一定会抛异常。
                wake.Aborted += (s, e) =>
                {
                    if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                        ScheduleQueueProcessing();
                };
                return wake.Status != DispatcherOperationStatus.Aborted;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void ScheduleQueueProcessing()
        {
            lock (_queueGate) TryPostQueueProcessing();
        }

        private bool QueueBlocked() => _closing || Dispatcher.HasShutdownStarted || IsBlockingDialogOpen();

        private void ProcessQueue()
        {
            lock (_queueGate)
            {
                if (QueueBlocked()) return;
            }
            // 启动、进度、问答及 Close 都在锁外，不能在监听线程上同步等 UI。
            _vm.DrainRequests(QueueBlocked);
            if (_closeRequested && !QueueBlocked() && _vm.CanFinishClosing) Close();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            bool first;
            lock (_queueGate)
            {
                first = !_closeRequested;
                _closeRequested = true;
                e.Cancel = !_vm.CanFinishClosing || IsBlockingDialogOpen();
                if (!e.Cancel) _closing = true;
            }
            if (e.Cancel)
            {
                if (first)
                {
                    // 只取消请求退出时正在执行的那一批。重复关闭不误伤后续已接收的批次。
                    if (_vm.IsBusy) _vm.CancelCurrentTask();
                    ScheduleQueueProcessing();
                }
                return;
            }
            _vm.OnClosing();
        }
        #endregion
    }
}
