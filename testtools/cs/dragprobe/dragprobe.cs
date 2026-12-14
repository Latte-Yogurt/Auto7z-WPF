using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

// 首击有效性探针（进程内）。
//
// 背景：用户报「点一次没反应、双击才有反馈」，且概率性出现。
// 成因是 WindowHelper 在 MouseLeftButtonDown 里直接 DragMove()：
// DragMove 是模态的移动循环，按下的抬起事件不会交给控件，于是这次点击被吞掉。
// 外部合成鼠标输入在锁屏/无交互桌面上送不到被测窗口，所以这里走进程内判定：
//
//   A. 判定函数本身：按在按钮/自绘按钮的内部元素上时必须判为「可交互」（不拖动）；
//      窗口空白处仍可拖动。
//   B. 行为对照：旧做法（按下即 DragMove）会让一次「按下」卡进模态循环；
//      现在按下的那一刻不得进入拖动 —— 静止点击因此永远不会被吞。
//   C. 键盘激活：标题与最小化/关闭能被回车/空格触发，且与鼠标走同一条命令。
//   D. Tab 覆盖：模式面板展开时，三选一按钮在 Tab 链里。
class DragProbe
{
    static StreamWriter w;
    static int problems = 0;

    static void L(string s) { Console.WriteLine(s); if (w != null) { w.WriteLine(s); w.Flush(); } }
    static void Bad(string s) { problems++; L("  !! " + s); }
    static void Good(string s) { L("  OK " + s); }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("用法: dragprobe.exe <报告输出目录> <Auto7z.exe 路径>");
            return 2;
        }

        string reportDir = args[0];
        string asmPath = args[1];
        Directory.CreateDirectory(reportDir);
        w = new StreamWriter(Path.Combine(reportDir, "dragprobe.txt"), false, new UTF8Encoding(false));

        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string simple = new AssemblyName(e.Name).Name;
            string p = Path.Combine(Path.GetDirectoryName(asmPath), simple + ".exe");
            return File.Exists(p) ? Assembly.LoadFrom(p) : null;
        };

        var asm = Assembly.LoadFrom(asmPath);
        ForceResourceAssembly(asm);

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/WindowDirectory/UIResource.xaml", UriKind.Absolute)
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Auto7z;component/Resources/Languages/zh-CN.xaml", UriKind.Absolute)
        });

        L("=== 首击有效性探针 ===");
        L("被测程序: " + asmPath);
        L("");

        int code = 0;
        try
        {
            Type helper = asm.GetType("Auto7z_WPF.Services.WindowHelper");
            if (helper == null) { Bad("找不到 Auto7z_WPF.Services.WindowHelper"); return Finish(1); }

            var mainType = asm.GetType("Auto7z_WPF.MainWindow");
            Window win = null;
            try
            {
                win = (Window)Activator.CreateInstance(mainType);
                win.Show();
                Drain(app);
            }
            catch (Exception e)
            {
                Bad("主窗口创建失败: " + Root(e));
                return Finish(1);
            }

            CheckJudgement(helper, win);
            CheckLegacyMisjudges(helper, win);
            CheckNoDragOnPress(app, win, helper);
            CheckKeyboardActivation(app, win);
            CheckModeButtonsInTabChain(app, win);
            CheckEventFallbackActivation(asm, app);

            win.Close();
            Drain(app);
        }
        catch (Exception e)
        {
            Bad("探针自身异常: " + Root(e));
        }

        code = Finish(0);
        return code;
    }

    static int Finish(int fallback)
    {
        L("");
        L("TOTAL PROBLEMS: " + problems);
        L("DONE");
        // 有窗口仍卡在模态拖动循环里时，正常的退出路径走不到，直接结束进程。
        Environment.Exit(problems == 0 ? 0 : 1);
        return problems == 0 ? 0 : fallback;
    }

    static string Root(Exception e)
    {
        while (e.InnerException != null) e = e.InnerException;
        return e.GetType().Name + ": " + e.Message;
    }

    // ---------------------------------------------------------------- A 判定函数
    static void CheckJudgement(Type helper, Window win)
    {
        L("[A] 可交互判定：按在控件内部元素上不拖动");

        MethodInfo isInteractive = helper.GetMethod("IsInteractive",
            BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(DependencyObject), typeof(Window) }, null);

        if (isInteractive == null)
        {
            Bad("WindowHelper.IsInteractive(DependencyObject, Window) 不存在");
            return;
        }

        Func<DependencyObject, bool> judge = d =>
            (bool)isInteractive.Invoke(null, new object[] { d, win });

        // 按钮模板里的子元素：命中的是它，不是按钮本身。
        var about = (FrameworkElement)win.FindName("AboutButton");
        var setting = (FrameworkElement)win.FindName("SettingButton");
        var title = (FrameworkElement)win.FindName("Auto7zTitle");
        var minimize = (FrameworkElement)win.FindName("MinimizeButton");
        var close = (FrameworkElement)win.FindName("CloseButton");
        var rootGrid = (FrameworkElement)win.FindName("RootGrid");

        foreach (var pair in new[]
        {
            new { Name = "AboutButton 内部", Element = (DependencyObject)DeepChild(about) },
            new { Name = "SettingButton 内部", Element = (DependencyObject)DeepChild(setting) },
            new { Name = "Auto7zTitle", Element = (DependencyObject)title },
            new { Name = "MinimizeButton 的 Path", Element = (DependencyObject)DeepChild(minimize) },
            new { Name = "CloseButton 的 Path", Element = (DependencyObject)DeepChild(close) },
        })
        {
            if (pair.Element == null) { Bad(pair.Name + " 取不到内部元素"); continue; }
            if (judge(pair.Element)) Good(pair.Name + " → 不拖动");
            else Bad(pair.Name + " → 被判成空白处，按下会进入拖动并吞掉这次点击");
        }

        if (rootGrid == null) { Bad("RootGrid 取不到"); return; }

        if (!judge(rootGrid)) Good("RootGrid（空白处）→ 可拖动");
        else Bad("RootGrid（空白处）被判成可交互，窗口会拖不动");
    }

    // ---------------------------------------------------------------- A2 对照
    // 旧判定只看「命中的那一个元素」是不是控件。这条对照证明探针有区分力：
    // 同样的元素，旧判定会判成空白处（按下即拖动），新判定才判成可交互。
    static void CheckLegacyMisjudges(Type helper, Window win)
    {
        L("");
        L("[A2] 对照：旧判定（只看命中元素本身）会误判");

        MethodInfo isInteractive = helper.GetMethod("IsInteractive",
            BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(DependencyObject), typeof(Window) }, null);
        if (isInteractive == null) { Bad("WindowHelper.IsInteractive(DependencyObject, Window) 不存在"); return; }

        Func<DependencyObject, bool> current = d =>
            (bool)isInteractive.Invoke(null, new object[] { d, win });

        Func<DependencyObject, bool> legacy = d =>
            d is System.Windows.Controls.Primitives.TextBoxBase
            || d is TextBox
            || d is System.Windows.Controls.Primitives.ButtonBase
            || d is ComboBox
            || d is CheckBox
            || d is ListBoxItem
            || d is RadioButton;

        var about = (FrameworkElement)win.FindName("AboutButton");
        var title = (FrameworkElement)win.FindName("Auto7zTitle");
        var close = (FrameworkElement)win.FindName("CloseButton");

        int misjudged = 0, total = 0;
        foreach (var pair in new[]
        {
            new { Name = "AboutButton 内部", Element = (DependencyObject)DeepChild(about) },
            new { Name = "Auto7zTitle", Element = (DependencyObject)title },
            new { Name = "CloseButton 的 Path", Element = (DependencyObject)DeepChild(close) },
        })
        {
            if (pair.Element == null) continue;
            total++;
            bool legacySaysDrag = !legacy(pair.Element);
            bool currentSaysDrag = !current(pair.Element);

            if (legacySaysDrag && !currentSaysDrag)
            {
                misjudged++;
                L("  (对照) " + pair.Name + "：旧判定=拖动（点击被吞），新判定=不拖动");
            }
            else if (legacySaysDrag && currentSaysDrag)
            {
                Bad(pair.Name + "：新旧判定都判成空白处 —— 修复没有覆盖到这个元素");
            }
        }

        if (total == 0) Bad("对照样本一个都没取到");
        else if (misjudged == 0) Bad("对照样本里没有任何一个被旧判定误判，探针失去了区分力");
        else Good("旧判定误判 " + misjudged + "/" + total + " 个样本，新判定全部纠正");
    }

    static DependencyObject DeepChild(DependencyObject root)
    {
        if (root == null) return null;
        DependencyObject last = root;
        for (int guard = 0; guard < 64; guard++)
        {
            int n = VisualTreeHelper.GetChildrenCount(last);
            if (n == 0) break;
            last = VisualTreeHelper.GetChild(last, 0);
        }
        return ReferenceEquals(last, root) ? null : last;
    }

    // ---------------------------------------------------------------- B 行为对照
    static void CheckNoDragOnPress(Application app, Window win, Type helper)
    {
        L("");
        L("[B] 静止点击不得进入拖动循环");

        // 对照：旧做法（按下即 DragMove）会让「按下」卡进模态循环。
        // 这条对照跑在一个临时窗口上，用来证明本探针确实能抓到那个缺陷。
        bool legacyBlocks = LegacyPressBlocks(app);
        L("  (对照) 旧做法「按下即 DragMove」会阻塞: " + (legacyBlocks ? "是" : "否（环境不支持模态循环，判定力有限）"));

        // 现在：按下那一刻不得进入拖动。按在空白处、按钮上、标题上各来一次。
        var about = (UIElement)win.FindName("AboutButton");
        var rootGrid = (UIElement)win.FindName("RootGrid");
        var title = (UIElement)win.FindName("Auto7zTitle");

        foreach (var pair in new[]
        {
            new { Name = "空白处", Target = rootGrid },
            new { Name = "关于按钮", Target = about },
            new { Name = "标题", Target = title },
        })
        {
            if (pair.Target == null) { Bad(pair.Name + " 取不到"); continue; }

            bool handledByControl;
            bool blocked = PressBlocks(app, win, pair.Target, out handledByControl);
            if (blocked) Bad(pair.Name + "：按下卡进了拖动循环，这次点击会被吞掉");
            else Good(pair.Name + "：按下立即返回，静止点击不会被吞"
                       + (handledByControl ? "（按下由控件自己消费）" : "（按下会到达窗口层，但不启动拖动）"));
        }
    }

    // 在窗口上发一次合成的左键按下，返回它是否卡住（超过 4 秒没回来）。
    static bool PressBlocks(Application app, Window win, UIElement target, out bool handledByControl)
    {
        // lambda 里不能直接写 out 参数，用局部变量中转。
        bool handled = false;
        bool finished = false;
        Exception error = null;

        app.Dispatcher.InvokeAsync(new Action(() =>
        {
            try
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                    Source = target
                };
                target.RaiseEvent(args);
                handled = args.Handled;

                // 真按钮按下时会捕获鼠标；合成事件没有配对的抬起，必须自己放掉，
                // 否则后面几项检查全都会被这个残留的捕获干扰。
                if (ReferenceEquals(Mouse.Captured, target)) target.ReleaseMouseCapture();

                finished = true;
            }
            catch (Exception e) { error = e; finished = true; }
        }), DispatcherPriority.Send);

        for (int i = 0; i < 80 && !finished; i++)
        {
            Thread.Sleep(50);
            // 排空队列：让上面那个 InvokeAsync 真正跑起来。
            try { app.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); }
            catch { break; }
        }

        handledByControl = handled;
        if (error != null) L("  (提示) 合成按下抛出: " + Root(error));
        return !finished;
    }

    // 对照实验：临时窗口 + 旧式处理器，看按下是否卡进模态循环。
    static bool LegacyPressBlocks(Application app)
    {
        var probe = new Window
        {
            Width = 200,
            Height = 120,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.White,
            ShowInTaskbar = false
        };

        var grid = new Grid { Background = Brushes.White };
        probe.Content = grid;

        bool dragStarted = false;
        probe.MouseLeftButtonDown += (s, e) =>
        {
            try { dragStarted = true; probe.DragMove(); }
            catch (InvalidOperationException) { }
        };

        probe.Show();
        Drain(app);

        bool finished = false;
        app.Dispatcher.InvokeAsync(new Action(() =>
        {
            try
            {
                grid.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                    Source = grid
                });
                finished = true;
            }
            catch { finished = true; }
        }), DispatcherPriority.Send);

        for (int i = 0; i < 60 && !finished; i++)
        {
            Thread.Sleep(50);
            try { app.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); }
            catch { break; }
        }

        bool blocked = !finished && dragStarted;

        if (!blocked)
        {
            // 没卡住就正常收掉；卡住的话进程稍后由 Environment.Exit 结束。
            try { probe.Close(); } catch { }
            Drain(app);
        }

        return blocked;
    }

    // ---------------------------------------------------------------- C 键盘激活
    static void CheckKeyboardActivation(Application app, Window win)
    {
        L("");
        L("[C] 自绘按钮的键盘激活（回车 / 空格）");

        var vm = win.DataContext;
        PropertyInfo panelProp = vm == null ? null : vm.GetType().GetProperty("IsModePanelVisible");
        if (panelProp == null) { Bad("取不到 IsModePanelVisible"); return; }

        var title = (FrameworkElement)win.FindName("Auto7zTitle");
        var minimize = (FrameworkElement)win.FindName("MinimizeButton");

        if (title == null || minimize == null) { Bad("标题或最小化按钮取不到"); return; }

        // 标题：回车
        bool before = (bool)panelProp.GetValue(vm);
        FocusOn(win, title);
        SendKey(win, Key.Enter);
        Drain(app);
        bool afterEnter = (bool)panelProp.GetValue(vm);
        if (afterEnter != before) Good("标题 + 回车 → 模式面板切换");
        else Bad("标题 + 回车 → 没有任何反应（键盘用户按不动）");

        // 再按一次空格必须切回原状态（与回车后的状态相反）。
        FocusOn(win, title);
        SendKey(win, Key.Space);
        Drain(app);
        bool afterSpace = (bool)panelProp.GetValue(vm);
        if (afterSpace == before) Good("标题 + 空格 → 模式面板切回");
        else Bad("标题 + 空格 → 没有任何反应");

        // 最小化：回车
        FocusOn(win, minimize);
        SendKey(win, Key.Enter);
        Drain(app);
        if (win.WindowState == WindowState.Minimized)
        {
            Good("最小化按钮 + 回车 → 窗口最小化");
            win.WindowState = WindowState.Normal;
            Drain(app);
        }
        else
        {
            Bad("最小化按钮 + 回车 → 窗口没有最小化");
        }
    }

    // ---------------------------------------------------------------- E 事件回退路径
    // 主窗口/关于窗口的自绘按钮带 MouseBinding，键盘激活走「执行同一条命令」。
    // 进度窗的最小化/关闭没有 InputBindings，只有代码里挂的 MouseLeftButtonDown，
    // 走的是 Activate 里「补发按下与抬起」那条回退路径 —— 两条路径必须都验证到，
    // 否则回退路径坏了没人会发现。
    static void CheckEventFallbackActivation(Assembly asm, Application app)
    {
        L("");
        L("[E] 事件回退路径（无 InputBindings 的自绘按钮）");

        Type t = asm.GetType("Auto7z_WPF.ProcessWindow");
        if (t == null) { Bad("找不到 Auto7z_WPF.ProcessWindow"); return; }

        Window win;
        try
        {
            win = (Window)Activator.CreateInstance(t);
            win.Show();
            Drain(app);
        }
        catch (Exception e) { Bad("进度窗创建失败: " + Root(e)); return; }

        var minimize = (FrameworkElement)win.FindName("MinimizeButton");
        var close = (FrameworkElement)win.FindName("CloseButton");
        if (minimize == null || close == null) { Bad("进度窗的最小化/关闭取不到"); return; }

        if (minimize.InputBindings.Count == 0 && close.InputBindings.Count == 0)
            Good("进度窗的自绘按钮确实没有 InputBindings，本项测的是回退路径");
        else
            Bad("进度窗的自绘按钮出现了 InputBindings —— 本项测不到回退路径了");

        FocusOn(win, minimize);
        SendKey(win, Key.Enter);
        Drain(app);
        if (win.WindowState == WindowState.Minimized)
        {
            Good("进度窗最小化 + 回车 → 窗口最小化");
            win.WindowState = WindowState.Normal;
            Drain(app);
        }
        else Bad("进度窗最小化 + 回车 → 窗口没有最小化（回退路径失效）");

        PropertyInfo cancelled = t.GetProperty("Cancelled");
        if (cancelled == null) { Bad("进度窗没有 Cancelled 属性"); }
        else
        {
            FocusOn(win, close);
            SendKey(win, Key.Space);
            Drain(app);
            if ((bool)cancelled.GetValue(win)) Good("进度窗关闭 + 空格 → 已置取消标志");
            else Bad("进度窗关闭 + 空格 → 没有置取消标志（回退路径失效）");
        }

        try { win.Close(); } catch { }
        Drain(app);
    }

    static void FocusOn(Window win, FrameworkElement element)
    {
        win.Activate();
        element.Focus();
        Keyboard.Focus(element);
        DrainObj(win);
    }

    static void SendKey(Window win, Key key)
    {
        var source = PresentationSource.FromVisual(win);
        if (source == null) { Bad("窗口没有 PresentationSource，键盘事件发不出去"); return; }

        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
            Source = win
        };
        win.RaiseEvent(args);
    }

    static void DrainObj(DependencyObject o)
    {
        var d = Dispatcher.FromThread(Thread.CurrentThread);
        for (int i = 0; i < 10; i++)
        {
            d.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(10);
        }
    }

    // ---------------------------------------------------------------- D Tab 覆盖
    static void CheckModeButtonsInTabChain(Application app, Window win)
    {
        L("");
        L("[D] 模式面板展开时，三选一按钮在 Tab 链里");

        var vm = win.DataContext;
        PropertyInfo panelProp = vm == null ? null : vm.GetType().GetProperty("IsModePanelVisible");
        if (panelProp == null) { Bad("取不到 IsModePanelVisible"); return; }

        panelProp.SetValue(vm, true);
        Drain(app);

        var walked = new List<FrameworkElement>();
        IInputElement current = win;
        win.Focus();
        Drain(app);

        for (int guard = 0; guard < 80; guard++)
        {
            var ui = current as UIElement;
            if (ui == null) break;

            ui.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            Drain(app);

            var fe = Keyboard.FocusedElement as FrameworkElement;
            for (int retry = 0; fe == null && retry < 12; retry++) { Thread.Sleep(15); Drain(app); fe = Keyboard.FocusedElement as FrameworkElement; }
            if (fe == null) break;

            if (walked.Count > 1 && ReferenceEquals(fe, walked[0])) break;
            if (walked.Contains(fe)) break;
            walked.Add(fe);
            current = fe;
        }

        foreach (string name in new[] { "RadioButton_Auto", "RadioButton_Zip", "RadioButton_UnZip" })
        {
            bool hit = walked.Any(e => e.Name == name);
            if (hit) Good(name + " 在 Tab 链里");
            else Bad(name + " 不在 Tab 链里（模式面板展开后键盘到不了）");
        }

        // 标题与最小化/关闭也必须可达（收起态时同样成立）。
        foreach (string name in new[] { "Auto7zTitle", "MinimizeButton", "CloseButton" })
        {
            bool hit = walked.Any(e => e.Name == name);
            if (hit) Good(name + " 在 Tab 链里");
            else Bad(name + " 不在 Tab 链里");
        }

        panelProp.SetValue(vm, false);
        Drain(app);
    }

    static void ForceResourceAssembly(Assembly asm)
    {
        try
        {
            FieldInfo field = typeof(Application).GetField("_resourceAssembly",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (field != null) field.SetValue(null, asm);
        }
        catch { }
    }

    static void Drain(Application app)
    {
        for (int i = 0; i < 20; i++)
        {
            app.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(15);
        }
    }
}
