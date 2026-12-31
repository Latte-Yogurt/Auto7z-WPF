using System;
using System.Threading;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using System.Media;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 统一的提示框入口，负责把消息同步地显示出来并把日志文案回传给调用方。
    /// </summary>
    public class MessageService
    {
        #region 资源键与提示框
        private const string ErrorTitleKey = "ErrorTitle";
        private const string WarningTitleKey = "WarningTitle";
        private const string InfoTitleKey = "InfoTitle";
        private const string ErrorHeadingKey = "ErrorMessage";
        private const string WarningHeadingKey = "WarningMessage";
        private const string InfoHeadingKey = "InfoMessage";
        private const int DialogWaitMinutes = 5;

        /// <summary>显示错误提示，并通过 <paramref name="logMessage"/> 交回可写入日志的整段文案。</summary>
        /// <param name="detail">错误详情。</param>
        /// <param name="logMessage">拼好的日志文案。</param>
        public void ShowError(string detail, out string logMessage)
        {
            SystemSounds.Hand.Play();
            logMessage = FormatError(detail);
            Show(logMessage, ErrorTitleKey, "Error");
        }

        internal static string FormatError(string detail) => Compose(ErrorHeadingKey, "Error: ", detail);

        /// <summary>
        /// 显示「做成了」这类中性提示，并通过 <paramref name="logMessage"/> 交回可写入日志的整段文案。
        ///
        /// 与 <see cref="ShowError"/> / <see cref="ShowWarning"/> 同构，只是标题与正文用中性的
        /// 「提示」而不是错误/警告措辞 —— 手工保存成功（Ctrl+S）要的正是这个语义：
        /// 说「已保存」但不必让用户以为出了什么事。
        /// </summary>
        /// <param name="detail">提示详情。</param>
        /// <param name="logMessage">拼好的日志文案。</param>
        public void ShowInfo(string detail, out string logMessage)
        {
            SystemSounds.Beep.Play();
            logMessage = Compose(InfoHeadingKey, "Info: ", detail);
            Show(logMessage, InfoTitleKey, "Info");
        }

        /// <summary>显示警告提示，并通过 <paramref name="logMessage"/> 交回可写入日志的整段文案。</summary>
        /// <param name="detail">警告详情。</param>
        /// <param name="logMessage">拼好的日志文案。</param>
        public void ShowWarning(string detail, out string logMessage)
        {
            SystemSounds.Exclamation.Play();
            logMessage = Compose(WarningHeadingKey, "Warning: ", detail);
            Show(logMessage, WarningTitleKey, "Warning");
        }

        /// <summary>弹出是/否询问框并阻塞等待用户选择。</summary>
        /// <param name="detail">询问内容。</param>
        /// <param name="logMessage">回传的日志文案。</param>
        /// <returns>用户选了「是」返回 true。</returns>
        public bool AskYesNo(string detail, out string logMessage)
            => AskYesNo(detail, out logMessage, CancellationToken.None) == true;

        /// <summary>仅显式选择「是」或「否」才返回 true 或 false；关窗或任务取消返回 null。</summary>
        internal bool? AskYesNo(string detail, out string logMessage, CancellationToken cancellationToken)
        {
            SystemSounds.Asterisk.Play();
            logMessage = detail;

            var app = Application.Current;
            if (cancellationToken.IsCancellationRequested || app == null
                || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return null;

            try
            {
                // 只限制派发到 UI 的等待时间；窗口显示后等待真实关窗或任务取消。
                return app.Dispatcher.Invoke(() =>
                {
                    if (cancellationToken.IsCancellationRequested || app.Dispatcher.HasShutdownStarted
                        || app.Dispatcher.HasShutdownFinished) return null;
                    var owner = ResolveOwner(app);
                    var window = new MessageWindow { Owner = owner };
                    window.ApplyYesNoButtons();
                    window.SetMessage(detail);
                    BindOwnerTopmost(window);
                    ShowUntilClosed(window, cancellationToken);
                    return cancellationToken.IsCancellationRequested ? null : window.Answer;
                }, DispatcherPriority.Send, cancellationToken, TimeSpan.FromMinutes(DialogWaitMinutes));
            }
            catch (TimeoutException)
            {
                return null;
            }
            catch (InvalidOperationException) when (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            {
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
                || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
            {
                return null;
            }
        }

        /// <summary>交互和结果读取都在 UI 线程完成；取消或退出返回 null，确认的空串原样返回。</summary>
        internal string AskPassword(string prompt, CancellationToken cancellationToken)
        {
            var app = Application.Current;
            if (cancellationToken.IsCancellationRequested || app == null
                || app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return null;

            // Invoke 在 UI 线程上直接执行，工作线程则等待返回值。不能在 UI 线程等关窗信号。
            try
            {
                return app.Dispatcher.Invoke(() =>
                {
                    if (cancellationToken.IsCancellationRequested || app.Dispatcher.HasShutdownStarted
                        || app.Dispatcher.HasShutdownFinished) return null;
                    // 创建第一个 Window 会自动设置 MainWindow，必须事先取 Owner，避免自引用。
                    var owner = app.MainWindow;
                    var window = new PasswordWindow { Owner = owner };
                    if (!string.IsNullOrWhiteSpace(prompt)) window.SetPrompt(prompt);
                    ShowUntilClosed(window, cancellationToken);
                    // 确认可能先于排队的关窗动作；已取消的任务不能再拿到输入。
                    return !cancellationToken.IsCancellationRequested && window.Confirmed ? window.Password : null;
                });
            }
            catch (InvalidOperationException)
            {
                // Dispatcher 在预检后才进入退出态时，按取消返回，不把正常退出记成弹窗故障。
                if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return null;
                throw;
            }
        }
        #endregion

        #region 窗体归属
        private static Window ResolveOwner(Application app)
        {
            Window main = app.MainWindow;
            if (main == null) return null;
            // 主窗口本身就是提示框时不能再把它设成 Owner：
            // 自引用会在 Show 时抛 InvalidOperationException，而这个异常会把提示框整个吞掉。
            if (main is MessageWindow) return null;
            return main;
        }

        // 提示框跟随所属窗口置顶，不能给主窗 Topmost 赋值而覆盖它的设置绑定。
        private static void BindOwnerTopmost(Window window)
        {
            if (window.Owner == null) return;
            window.SetBinding(Window.TopmostProperty, new Binding(nameof(Window.Topmost))
            {
                Source = window.Owner,
                Mode = BindingMode.OneWay
            });
        }
        #endregion

        #region 提示框显示
        private static void Show(string message, string titleKey, string titleFallback)
        {
            var app = Application.Current;
            if (app == null) return;

            if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished) return;

            ShowDialogAndWait(
                app,
                () =>
                {
                    var window = new MessageWindow { Owner = ResolveOwner(app) };
                    window.SetTitle(EnumText.GetResourceText(titleKey, titleFallback));

                    window.ApplyOkButton();
                    window.SetMessage(message);

                    return window;
                });
        }

        private static void ShowDialogAndWait(Application app, Func<Window> createWindow)
        {
            var completed = new ManualResetEventSlim(false);

            Action show = () =>
            {
                try
                {
                    Window window = createWindow();
                    BindOwnerTopmost(window);
                    ShowUntilClosed(window);
                }
                catch
                {
                    // 退出过程中窗口创建失败
                }
                finally
                {
                    completed.Set();
                }
            };

            try
            {
                if (app.Dispatcher.CheckAccess())
                {
                    show();
                }
                else
                {
                    // 关闭期间先避免投递。BeginInvoke 同步抛错会直接进入 catch；
                    // 即使投递未抛错，回调仍可能因关闭而未执行。
                    if (app.Dispatcher.HasShutdownStarted || app.Dispatcher.HasShutdownFinished)
                    {
                        return;
                    }

                    app.Dispatcher.BeginInvoke(show);
                }

                // 后台线程通常等 UI 回调结束才返回。
                // 回调一旦执行，即使建窗失败，finally 也会发出完成信号。
                // 但回调可能根本没启动，窗口也可能迟迟未关闭，
                // 因此等待设有上限，避免任务线程一直阻塞。
                if (!completed.Wait(TimeSpan.FromMinutes(DialogWaitMinutes)))
                {
                    // 纯诊断日志，与 ViewModel 里「解压尝试 N: exit=…」同类，不走资源键。
                    new LogService().WriteLog(
                        $"提示框在 {DialogWaitMinutes} 分钟内没有关闭，按默认结果继续（Owner 可能已失效或 Dispatcher 正在关闭）",
                        LogService.ErrorLevel.Warning);
                }
            }
            catch
            {
                // 退出过程中封送失败，忽略
            }
            finally
            {
                completed.Dispose();
            }
        }

        // 继续分派 UI 消息直至关窗；保留 Show 的非模态行为，不禁用所属窗口。
        private static void ShowUntilClosed(Window window, CancellationToken cancellationToken = default)
        {
            var frame = new DispatcherFrame();
            window.Closed += (s, e) => frame.Continue = false;
            window.Show();
#if DEBUG
            if (frame.Continue) DebugAutoDriver.Attach(window);
#endif
            if (!frame.Continue) return;

            // Register 也覆盖 Show 期间发生的取消。回调不能同步等 UI，否则释放注册时可能互等。
            // 只关闭本次仍在等待的窗口；确认或 Owner 先关闭时，迟到的回调不再碰窗口。
            using (cancellationToken.Register(() =>
            {
                try
                {
                    if (window.Dispatcher.HasShutdownStarted || window.Dispatcher.HasShutdownFinished)
                    {
                        frame.Continue = false;
                        return;
                    }

                    window.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (frame.Continue) window.Close();
                        }
                        catch (InvalidOperationException)
                        {
                            frame.Continue = false;
                        }
                    }));
                }
                catch (InvalidOperationException)
                {
                    frame.Continue = false;
                }
            }))
            {
                Dispatcher.PushFrame(frame);
            }
        }

        private static string Compose(string headingKey, string headingFallback, string detail)
        {
            string heading = EnumText.GetResourceText(headingKey, headingFallback);
            return string.IsNullOrWhiteSpace(detail) ? heading : heading + detail;
        }
        #endregion
    }
}
