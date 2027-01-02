using Auto7z_WPF.Models;
using Auto7z_WPF.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;

namespace Auto7z_WPF
{
    public partial class App : Application
    {
        private SingleInstanceService _singleInstance;
        private RequestQueue _shellRequests;
        private RequestQueue _mainRequests;

        static App()
        {
            // 静态构造在托管入口最早执行：Auto7z.exe 是 Console 子系统，
            // 双击它时 Windows 在托管代码运行前就分配好了黑窗口，越晚隐藏越可能看见闪烁。
            ConsoleAttach.HideOwnConsoleWindow();
        }

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            string[] startupArgs = e.Args;
#if DEBUG
            // 注入的路径不能当作外壳协议或命令行开关解析；只有恢复开关优先于注入。
            if (TestHooks.TryParseFeed(startupArgs, out string[] feedPaths))
            {
                startupArgs = Array.FindAll(startupArgs, arg =>
                    string.Equals(arg, ShellCommandService.SwitchRecover, StringComparison.OrdinalIgnoreCase));
            }
#endif

            ShellCommandService.Parse(startupArgs, out List<string> paths, out string mode,
                out bool register, out bool unregister, out bool help, out bool fromShell,
                out List<string> unknownSwitches, out List<string> conflictingSwitches,
                out bool recover);

            // 两个可执行体由同一份源码编译，所以「命令行管道」这段逻辑在两边都存在。
            // 差别只有一个：Auto7z.exe 是 Console 子系统，天然带控制台；
            // Auto7zGUI.exe 没有控制台，需要先借到父进程（cmd / PowerShell）的那一块。
            //
            // 因此不必起子进程去"移交"，只要在进程内先把控制台准备好，再走同一条管道。
            // 进程内路由的好处：没有第二个进程、没有参数转义、没有输出编码二次转录，
            // 退出码也天然就是本进程的。
            //
            // 「带开关」未必是命令行语义 —— 外壳扩展传进来的参数长这样：
            //     #映射名:字节数:事件名 -uz
            // 也就是「共享内存路径 + 模式开关」。它当然带开关，但它要的是
            // 无主窗口的小进度窗（ShellMenuTaskRunner），不是命令行管道。
            //
            // 正常任务中，外壳扩展（fromShell）或拖拽（dragAndDrop）采用无主窗口语义；
            // 帮助、未知或冲突开关例外，交给命令行管道处理。曾经漏掉来源判据，导致右键菜单
            // 既不出进度窗、又把模式开关当成普通开关塞进命令行管道，两个菜单项都变成压缩。

#if GUI_ENTRY
            // 图形入口的拖拽判据：有路径就算（父进程是 explorer 即拖拽；
            // 从快捷方式带路径启动同样期望无主窗口流程）。
            bool dragAndDrop = paths.Count > 0;
            // 普通 GUI 路径和主窗拖入一样，未指定模式时留给接收端在出队时决定。
            string handoffMode = fromShell ? mode ?? ShellCommandService.SwitchAuto : mode;
#else
            // 命令行入口：父进程是 explorer 才算拖拽 —— 用户自己敲命令时不该走无主窗口流程。
            bool dragAndDrop = LaunchContext.IsDragAndDrop(paths.Count > 0);
            string handoffMode = mode ?? ShellCommandService.SwitchAuto;
#endif

            // 显式帮助只打印用法，即使还传入了路径，也不能转交或启动任务。
            bool shellMenuSemantics = !help && (fromShell || dragAndDrop);

            bool hasSwitch = unknownSwitches.Count > 0 || conflictingSwitches.Count > 0
                             || help || register || unregister
                             || mode != null;

            // 未知开关与冲突开关都是例外：无论从哪来都要拒绝，不能让它悄悄变成一种模式。
            bool mustRejectUnknown = unknownSwitches.Count > 0 || conflictingSwitches.Count > 0;

#if GUI_ENTRY
            // 图形入口：
            //   - 外壳扩展 / 拖拽 → 通常采用无主窗口语义，帮助和参数错误除外
            //   - 其余带开关      → 命令行管道（先尝试借用父控制台）
            //   - 无参数          → 主窗口
            bool consoleSemantics = StartupRoute.UsesConsolePipeline(shellMenuSemantics, mustRejectUnknown,
                hasSwitch, help, register, unregister, guiEntry: true);

            if (consoleSemantics) ConsoleAttach.TryAttachToParent();
            else ConsoleAttach.HideOwnConsoleWindow();
#else
            // 控制台入口：外壳或拖拽语义通常绕过命令行管道；未知或冲突开关仍须拒绝。
            bool consoleSemantics = StartupRoute.UsesConsolePipeline(shellMenuSemantics, mustRejectUnknown,
                hasSwitch, help, register, unregister, guiEntry: false);

            // 控制台入口通常已有控制台。是否尝试复用或附加控制台，与是否走命令行管道分开判断。
            // 有路径且不是外壳或拖拽来源时会尝试；帮助、注册和注销也会触发尝试。
            bool consoleMode = paths.Count > 0 && !fromShell && !dragAndDrop;

            if (StartupRoute.ShouldAttachForConsoleEntry(consoleMode, help, register, unregister))
            {
                ConsoleAttach.TryAttachToParent();
            }
            else
            {
                // 隐藏自己那个控制台，免得双击或右键时凭空多一个黑窗口。
                ConsoleAttach.HideOwnConsoleWindow();
            }
#endif

            // 先完成附加/隐藏再绑定最终句柄；重定向与是否借到父控制台无关。
            if (consoleSemantics || paths.Count > 0) ConsoleAttach.BindOutputStreams();

            // 便携状态不读配置，只看磁盘（程序目录旁有没有 .config 目录），避免自相矛盾。
            //
            // 副作用顺序：AppPaths.IsPortable 现在只改状态、不重置日志（那会造成
            // AppPaths ↔ LogService 循环依赖）。日志路径缓存必须在数据目录**定下来之后**
            // 显式重置 —— 否则后续日志仍写进上一次算出的那棵树。
            // 这里先设模式、再重置路径缓存，顺序不能反。
            // 仅恢复模式读取看门狗传递的数据根模式；常规启动仍按磁盘判定，不据环境值验证调用方。
            string recoveryMode = recover ? Environment.GetEnvironmentVariable("AUTO7Z_RECOVERY_MODE") : null;
            AppPaths.IsPortable = recoveryMode == "portable"
                || (recoveryMode != "local" && AppPaths.DetectPortableFromDisk());
            // 绑定当前根并只读加载日志等级；恢复、看门狗及无 VM 入口也使用同一门槛。
            LogService.ResetLogFiles();

            // 恢复实例只清理、退出。必须在启动看门狗之前返回，手动 -recover 也不例外；
            // 看门狗拉起的实例还带有 AUTO7Z_NO_WATCHDOG=1，作为独立的第二道防线。
            if (recover)
            {
                TaskStateService.CleanupStaleTask();
                RunRecoveryOnly();
                return;
            }

            // 两个主入口共用：数据根已确定，尚未分流到注入、命令行、单实例或任务。
            WatchdogLauncher.Start();

#if DEBUG
            // 复用拖入主窗口后的真实入队路径，不把测试注入送进外壳注册或任务清理。
            if (feedPaths != null)
            {
                LogService.CleanupOldLogs();
                _singleInstance = new SingleInstanceService();
                if (!_singleInstance.TryAcquire())
                {
                    var result = SingleInstanceService.Deliver(feedPaths, null);
                    if (result == HandoffResult.Accepted) Shutdown();
                    else FailHandoff(result, false);
                    return;
                }

                StartNormalMode();
                (Current.MainWindow as MainWindow)?.EnqueueFiles(feedPaths);
                return;
            }
#endif

            // 便携模式仅在已有权限时尝试撤销本副本的完整登记，不在这里提权或清理其他副本。
            ShellRegistrationService.UnregisterQuietlyIfPortable();
            TaskStateService.CleanupStaleTask();

            // 命令行语义一律在这条分支上处理 —— 两个入口共用，不再各写一份。
            // 未知开关必须报错并以退出码 2 结束：静默忽略会让调用方把「参数写错」
            // 误判成「任务成功」，那比失败更坏。
            if (consoleSemantics)
            {
                RunConsolePipeline(paths.ToArray(), handoffMode, register, unregister, help, fromShell,
                    unknownSwitches, conflictingSwitches, dragAndDrop);
                return;
            }

            LogService.CleanupOldLogs();

            _singleInstance = new SingleInstanceService();
            if (!_singleInstance.TryAcquire())
            {
                if (paths.Count == 0)
                {
                    Shutdown();
                    return;
                }
                if (!TakeOverOrExit(paths.ToArray(), handoffMode, shellMenuSemantics)) return;
            }

            string currentDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            CheckInstallDirectory(currentDir);

            if (paths.Count > 0)
            {
                // 共享内存标记与拖拽都归到无主窗口模式：两者都是「点了就走」的预期，
                // 弹出完整主窗口反而突兀。
                if (fromShell || dragAndDrop)
                {
                    RunFromShellMenu(paths.ToArray(), mode);
                }
                else
                {
                    RunFromCommandLine(paths.ToArray(), mode);
                }
                return;
            }

            StartNormalMode();
        }

        /// <summary>
        /// 命令行管道的唯一实现，两个可执行体共用。
        ///
        /// 处理顺序与退出码契约严格对应：
        ///   2 = 根本没跑（未知或冲突开关、缺少可处理的输入）
        ///   0 = 打印用法、注册或注销成功、任务全部成功，或无跳过地确认整批入队（非执行完成）
        ///   1 = 注册、注销或任务失败，任务取消、跳过部分输入，或交接失败 / 结果未知
        ///
        /// 图形入口在进入这里之前已尝试借用父控制台，让输出能落到调用方的窗口里；
        /// 借不到（双击启动、父进程是 explorer）时输出会落空，但退出码依旧正确 ——
        /// 这正是脚本需要的那个信号。
        /// </summary>
        /// <param name="paths">解析出的待处理路径。</param>
        /// <param name="mode">模式开关（-a / -z / -uz），控制台入口默认 -a。</param>
        /// <param name="register">是否要求注册右键菜单。</param>
        /// <param name="unregister">是否要求注销右键菜单。</param>
        /// <param name="help">是否要求打印用法。</param>
        /// <param name="fromShell">参数是否来自共享内存（右键菜单）。</param>
        /// <param name="unknownSwitches">无法识别的开关，非空即拒绝。</param>
        /// <param name="conflictingSwitches">互斥的开关被同时给出，非空即拒绝。</param>
        /// <param name="dragAndDrop">拖拽语义标记：图形入口看有无路径，控制台入口还检查父进程；此方法不再据此分流。</param>
        private void RunConsolePipeline(string[] paths, string mode, bool register, bool unregister,
            bool help, bool fromShell, List<string> unknownSwitches, List<string> conflictingSwitches,
            bool dragAndDrop)
        {
            // 一次把全部未知开关都报出来：只报第一个的话，用户改掉它还会再撞上下一个。
            if (unknownSwitches.Count > 0)
            {
                Console.WriteLine(ShellRegistrationService.GetConsoleText("Err_UnknownSwitch", "{0}"),
                    string.Join(" ", unknownSwitches));
                ShellRegistrationService.WriteUsage();
                Shutdown(2);
                return;
            }

            // 互斥开关冲突：与「未知开关」分开报。
            // 两者都是参数写错，但用户要做的事不同 —— 前者是删掉一个，后者是查文档。
            // 合成一句「无法识别的选项」会让用户去找那个"不存在"的开关，
            // 而它其实存在、只是不能和另一个同时用。
            if (conflictingSwitches.Count > 0)
            {
                string separator = ShellRegistrationService.GetConsoleText("Console_OptionSeparator", ", ");
                Console.WriteLine(ShellRegistrationService.GetConsoleText("Err_ConflictingSwitch", "{0}"),
                    string.Join(separator, conflictingSwitches));
                ShellRegistrationService.WriteUsage();
                Shutdown(2);
                return;
            }

            if (help)
            {
                ShellRegistrationService.WriteUsage();
                Shutdown();
                return;
            }

            if (register)
            {
                // **退出码必须反映注册结果**（README 退出码契约：1 = 跑了但失败）。
                //
                // 早先把 RegisterWithElevation() 的返回值直接当参数传进只负责打印的
                // WriteRegistrationResult，随后无条件 Shutdown()（= 退出码 0）。
                // 于是下面这些**真实失败**全都被报成成功：
                //   · 便携模式下拒绝注册（WritePortableBlocked）
                //   · 找不到 Auto7zShell.dll（WriteShellDllMissing）
                //   · 用户拒绝 UAC / RunElevated 失败
                // 脚本与安装器据此判断「右键菜单已装好」，实际什么都没写。
                bool registered = ShellRegistrationService.RegisterWithElevation();
                ShellRegistrationService.WriteRegistrationResult(registered, registering: true);
                Shutdown(registered ? 0 : 1);
                return;
            }

            if (unregister)
            {
                // 同上：注销失败（dll 缺失且注册表仍有残留、UAC 被拒）必须返回 1。
                bool unregistered = ShellRegistrationService.UnregisterProductWithElevation();
                ShellRegistrationService.WriteRegistrationResult(unregistered, registering: false);
                Shutdown(unregistered ? 0 : 1);
                return;
            }

            // 无路径且非外壳来源（如只给模式开关或未传参数），按「根本没跑」处理。
            if (paths.Length == 0 && !fromShell)
            {
                ShellRegistrationService.WriteUsage();
                Shutdown(2);
                return;
            }

            // 真正要干活之前的收尾：与主流程一致，先清旧日志、再拿单实例。
            // 顺序不能反：RunFromCommandLine 结束时会对 _singleInstance 做 Dispose，
            // 这里不先把它创建出来的话，命令行任务一跑完就会撞上空引用。
            LogService.CleanupOldLogs();

            _singleInstance = new SingleInstanceService();
            if (!_singleInstance.TryAcquire() && !TakeOverOrExit(paths, mode, false)) return;
            RunFromCommandLine(paths, mode);
        }

        // true 只有一种含义：本线程已重新取得单实例权，可以进入本地任务。
        // 固定发送端的绝对路径；未指定模式的 GUI 请求不能提前按 Auto 归并分卷。
        private bool TakeOverOrExit(string[] paths, string mode, bool interactive)
        {
            OperationMode? selected = mode == null ? (OperationMode?)null : ShellCommandService.ParseOperationMode(mode);
            var normalized = ArchiveBatchPlan.PrepareHandoff(paths, selected);
            if (normalized.Length == 0)
            {
                Console.WriteLine(ShellRegistrationService.GetConsoleText(
                    "Err_InputNotFound", "找不到指定的文件或目录：{0}"), string.Join("; ", paths));
                Shutdown(2);
                return false;
            }
            var result = _singleInstance.HandOffOrAcquire(normalized, mode);
            if (result == HandoffResult.LocalOwner) return true;
            if (result != HandoffResult.Accepted)
            {
                FailHandoff(result, interactive);
                return false;
            }
            // ACK 仅表示已入队；任务执行结果仍由接收端报告。
            int skipped = paths.Length - normalized.Length;
            if (skipped > 0)
                Console.WriteLine(ShellRegistrationService.GetConsoleText(
                    "Log_InputRejected", "{0} 个输入路径不存在或不可访问，已跳过"), skipped);
            Shutdown(skipped == 0 ? 0 : 1);
            return false;
        }

        private void FailHandoff(HandoffResult result, bool interactive)
        {
            string message = result == HandoffResult.Unknown
                ? ShellRegistrationService.GetConsoleText("Err_HandoffUnknown", "无法确认请求是否已入队。请先检查当前实例和输出，勿直接重复提交。")
                : ShellRegistrationService.GetConsoleText("Err_HandoffUnavailable", "另一实例未接收请求，本次未执行。请在该实例结束后重试。");
            try
            {
                new LogService().WriteLog(result + ": " + message, LogService.ErrorLevel.Error);
            }
            catch { /* 日志不可写也必须告知调用方 */ }
            if (interactive) MessageBox.Show(message, "Auto7z", MessageBoxButton.OK, MessageBoxImage.Warning);
            else Console.Error.WriteLine(message);
            Shutdown(1);
        }

        private void RunFromCommandLine(string[] paths, string mode)
        {
            var viewModel = new Auto7zViewModel();
            viewModel.LoadConfig();
            viewModel.ApplyLanguage();

            viewModel.CurrentOperationMode = ShellCommandService.ParseOperationMode(mode);

            viewModel.SetPendingFiles(paths);
            if (!viewModel.HasPendingFiles)
            {
                // 输入路径一个都不存在时必须报错并返回非 0：静默丢弃会让脚本
                // 与计划任务无法从退出码判断到底跑没跑。
                Console.WriteLine(EnumText.GetErrorText(
                    "Err_InputNotFound", "找不到指定的文件或目录：{0}", string.Join("; ", paths)));
                _singleInstance.Dispose();
                Shutdown(2);
                return;
            }

            // 混合批里丢了部分输入：除了写 Warning（默认级别允许记录），还要向控制台报告。
            // README 的退出码契约写明「1 = 任务跑了但失败、被取消，或有文件被跳过」，
            // 部分输入被丢弃正属这一档；控制台也要说一句，否则脚本无从察觉少处理了东西。
            bool someInputRejected = viewModel.LastRejectedInputCount > 0;
            if (someInputRejected)
            {
                Console.WriteLine(EnumText.GetErrorText(
                    "Log_InputRejected", "{0} 个输入路径不存在或不可访问，已跳过",
                    viewModel.LastRejectedInputCount));
            }

            var runner = new ConsoleTaskRunner(viewModel);
            // CLI 只代收，绝不在此进程消费外来任务（包括旧待办），也不借用脚本的标准流。
            // 仅交互会话开放收件；退出只等本批和现有的有界协议收尾，不等下一位消费者。
            using (var incoming = new RequestQueue())
            {
                try
                {
                    if (Environment.UserInteractive) Listen(incoming, incoming.Defer);
                    runner.RunPrepared(mode);
                }
                finally
                {
                    incoming.Seal();
                    _singleInstance.Dispose();
                }
            }

            // 用 Shutdown 而不是 Environment.Exit：日志与配置才有机会正常落盘。
            Shutdown(viewModel.LastTaskFailed || someInputRejected ? 1 : 0);
            return;
        }

        private void Listen(RequestQueue requests, Func<Guid, string[], string, bool> commit)
        {
            try
            {
                requests.Attach();
                _singleInstance.StartDurableListener(commit);
            }
            catch (Exception error)
            {
                // 本批仍可运行，未就绪或不能核验持久化的请求不得回 OK。
                HandoffStore.Report("listener", error);
            }
        }

        private void RunFromShellMenu(string[] paths, string mode)
        {
            // 进度窗、询问窗只属于本批。第一扇窗关闭不能带走尚未消费的后续请求。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var viewModel = new Auto7zViewModel();
            viewModel.LoadConfig();
            WindowTheme.Publish(viewModel.ThemeMode, viewModel.ThemeColor,
                Appearance.IsDark(viewModel.ThemeMode, viewModel.ThemeMode == "Auto" && Appearance.ReadSystemDark()));
            viewModel.ApplyLanguage();

            var requests = new RequestQueue();
            _shellRequests = requests;
            requests.Enqueue(paths, mode);

            // 监听线程只提交快照。外层 STA 在 Run 真正完成后才取下一批；
            // 即使密码窗或进度窗在泵消息也不会启动第二个 worker。
            bool firstBatch = true;
            bool anyValidInput = false;
            bool anySkipped = false;
            bool anyFailed = false;
            bool interrupted = false;
            // 领取失败时请求已出队，Seal 的计数不能代替票据状态；回调只记标记，不触碰 UI。
            int receiptUncertain = 0;
            void OnReceiptUncertain() => Interlocked.Exchange(ref receiptUncertain, 1);
            requests.ReceiptUncertain += OnReceiptUncertain;
            try
            {
                Listen(requests, requests.Receive);
                while (!Dispatcher.HasShutdownStarted && requests.TryTakeOrSeal(out string[] files, out string batchMode))
                {
                    try
                    {
                        if (!firstBatch)
                        {
                            // 不复用密码、取消、进度及错误状态；全局主题和语言只在首批发布。
                            viewModel = new Auto7zViewModel();
                            viewModel.LoadConfig();
                        }
                        firstBatch = false;
                        viewModel.CurrentOperationMode = ShellCommandService.ParseOperationMode(batchMode);
                        var runner = new ShellMenuTaskRunner(viewModel)
                        {
                            WaitInterrupted = () => { interrupted = true; requests.Seal(); }
                        };
                        runner.Run(files, batchMode);
                        bool failed = runner.Failed || viewModel.LastTaskFailed;
                        bool skipped = !viewModel.HasPendingFiles || viewModel.LastRejectedInputCount > 0;
                        requests.Finish(failed || skipped, viewModel.LastTaskCancelled);
                        anyValidInput |= viewModel.HasPendingFiles;
                        anySkipped |= skipped;
                        anyFailed |= failed || viewModel.LastTaskCancelled;
                    }
                    catch (Exception ex) when (!interrupted)
                    {
                        requests.Finish(true, false);
                        // 记录整次运行的失败，但本批异常不能丢掉其余请求。
                        anyFailed = true;
                        new LogService().WriteLog(EnumText.GetErrorText("Log_TaskException", "任务执行异常：{0}", ex.Message),
                            LogService.ErrorLevel.Error);
                    }
                }
            }
            finally
            {
                requests.ReceiptUncertain -= OnReceiptUncertain;
            }

            int pending = requests.Seal();
            if (interrupted || pending > 0)
                new LogService().WriteLog($"小窗任务等待中止，未启动或提交中的批次：{pending}。请在主窗口核对待处理队列。", LogService.ErrorLevel.Error);
            _shellRequests = null;
            _singleInstance.Dispose();
            requests.Dispose();
            bool uncertain = Volatile.Read(ref receiptUncertain) != 0;
            if (uncertain)
            {
                HandoffStore.Report("小窗无法确认请求领取或结案，请核对主窗口待处理队列和输出，勿直接重复提交。");
                string message = EnumText.GetErrorText("Queue_Unavailable",
                    "无法确认待处理队列状态。请核对主窗口和输出，勿直接重复提交。");
                if (!Dispatcher.HasShutdownStarted && Environment.UserInteractive)
                    MessageBox.Show(message, "Auto7z", MessageBoxButton.OK, MessageBoxImage.Warning);
                else Console.Error.WriteLine(message);
            }
            // 所有批次都没有可用输入才返回 2；只要有任务运行，跳过整批也算部分失败。
            bool unsuccessful = uncertain || interrupted || pending > 0 || anyFailed || (anyValidInput && anySkipped);
            if (!Dispatcher.HasShutdownStarted) Shutdown(unsuccessful ? 1 : anyValidInput ? 0 : 2);
        }

        /// <summary>
        /// 只做崩溃残留恢复，然后退出。看门狗拉起的那一趟（<c>-recover</c>）走这里。
        ///
        /// **这个方法是整条恢复链的终点**：它不建锁、不启动看门狗、不跑任何任务。
        /// 上面那句 <c>CleanupStaleTask</c> 已经把活干完了，这里只剩收尾。
        ///
        /// 为什么最后还要 <c>Shutdown</c> 而不是直接让方法返回：
        /// 这是一个 WPF Application，返回 Startup 之后框架会进入自己的消息循环，
        /// 进程不会退出 —— 看门狗拉起的那"一次额外的进程"就会变成常驻。
        /// 必须显式关掉它。
        ///
        /// 为什么单独 KillAllRunningProcesses：父进程被强杀后，7z.exe 可能仍在写分卷。
        /// 恢复中的 KillOrphanSevenZip 需核实任务、登记的子进程及组件路径等信息，
        /// 不能只凭程序名或路径结束进程。这里则只对本恢复实例跟踪的子进程
        /// 尝试终止并有界等待，不代替恢复时的归属核验。
        /// </summary>
        private void RunRecoveryOnly()
        {
            try
            {
                SevenZipService.KillAllRunningProcesses();
            }
            catch
            {
                // 收尾异常不阻止恢复实例退出；退出本身并不保证子进程也已结束。
            }

            // 退出码固定 0：这一趟存在的意义是"恢复已经跑过了"，
            // 而恢复成功与否由它自己的日志负责说明。给调用方一个非 0 会让
            // 任务计划之类的上层误以为"启动失败"。
            Shutdown(0);
        }

        private void StartNormalMode()
        {
            var mainWindow = new MainWindow();
            Current.MainWindow = mainWindow;
            mainWindow.Show();

            // 监听必须等主窗口建好再挂：第二个实例随时可能把文件列表送过来，
            // 而此时队列的接收方还不存在。
            //
            // 交接里带着模式：右键「解压」送进来的 -uz 必须在接收方也生效，
            // 否则界面停在压缩模式时，这批路径会被压成包。
            _mainRequests = mainWindow.Incoming;
            mainWindow.StartReceiving(_singleInstance);
        }

        private void CheckInstallDirectory(string currentDir)
        {
            if (string.IsNullOrWhiteSpace(currentDir)) return;

            try
            {
                // 安装目录不可写只记日志，不在此处拦截启动。组件与配置使用 AppPaths 选定的数据目录；
                // 普通模式默认在 %LOCALAPPDATA% 下，也可改道；便携模式使用程序旁的 .config。
                if (!FileSystemHelper.IsDirectoryWritable(currentDir))
                {
                    new LogService().WriteLog(
                        EnumText.GetErrorText("Log_InstallDirNotWritable",
                            "程序所在目录不可写：{0}；当前数据目录：{1}", currentDir, AppPaths.DataDirectory),
                        LogService.ErrorLevel.Warning);
                }
            }
            catch
            {
                // 可写性探测本身失败与「不可写」是两回事，这里既已降级为提示，就不必再报。
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 外部退出可能嵌套在进度窗的消息泵中；此时先封闸，仍由等待 worker 的启动线程收尾。
            if (_shellRequests != null) _shellRequests.Seal();
            else _singleInstance?.Dispose();
            _mainRequests?.Dispose();

            // 右键菜单模式没有主窗口，走不到 ViewModel.OnClosing，只能在这里兜底：
            // 否则程序退出后 7z.exe 仍在后台跑，既占 CPU 也会锁住没删干净的半成品目录。
            SevenZipService.KillAllRunningProcesses();

            base.OnExit(e);
        }
    }
}
