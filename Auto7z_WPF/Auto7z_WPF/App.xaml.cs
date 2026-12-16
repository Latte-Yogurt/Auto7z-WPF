using Auto7z_WPF.Models;
using Auto7z_WPF.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;

namespace Auto7z_WPF
{
    public partial class App : Application
    {
        private SingleInstanceService _singleInstance;

        static App()
        {
            // 静态构造在托管入口最早执行：Auto7z.exe 是 Console 子系统，
            // 双击它时 Windows 在托管代码运行前就分配好了黑窗口，越晚隐藏越可能看见闪烁。
            ConsoleAttach.HideOwnConsoleWindow();
        }

        private void Application_Startup(object sender, StartupEventArgs e)
        {

#if DEBUG
            // 测试注入只存在于 Debug 构建；它故意复用「拖入主窗口」之后的同一条路径，
            // 所以测到的是真实的入队逻辑，而不是另开一条只有测试才走的旁路。
            if (TestHooks.TryParseFeed(e.Args, out string[] feedPaths))
            {
                LogService.CleanupOldLogs();
                _singleInstance = new SingleInstanceService();
                if (!_singleInstance.TryAcquire())
                {
                    SingleInstanceService.SendToRunningInstance(feedPaths);
                    Shutdown();
                    return;
                }

                StartNormalMode();

                (Current.MainWindow as MainWindow)?.EnqueueFiles(feedPaths);
                return;
            }
#endif


            ShellCommandService.Parse(e.Args, out List<string> paths, out string mode,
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
            // 所以正确判据是：来自外壳扩展（fromShell）或拖拽（dragAndDrop）一律走无主窗口流程，
            // 只有「用户真的在敲命令」才算命令行语义。曾经漏掉这一条，导致右键菜单
            // 既不出进度窗、又把模式开关当成普通开关塞进命令行管道，两个菜单项都变成压缩。

#if GUI_ENTRY
            // 图形入口的拖拽判据：有路径就算（父进程是 explorer 即拖拽；
            // 从快捷方式带路径启动同样期望无主窗口流程）。
            bool dragAndDrop = paths.Count > 0;
#else
            // 命令行入口：父进程是 explorer 才算拖拽 —— 用户自己敲命令时不该走无主窗口流程。
            bool dragAndDrop = LaunchContext.IsDragAndDrop(paths.Count > 0);
#endif

            bool shellMenuSemantics = fromShell || dragAndDrop;

            bool hasSwitch = unknownSwitches.Count > 0 || conflictingSwitches.Count > 0
                             || help || register || unregister
                             || mode != null;

            // 未知开关与冲突开关都是例外：无论从哪来都要拒绝，不能让它悄悄变成一种模式。
            bool mustRejectUnknown = unknownSwitches.Count > 0 || conflictingSwitches.Count > 0;

#if GUI_ENTRY
            // 图形入口：
            //   - 外壳扩展 / 拖拽 → 无主窗口流程（不借控制台，也不开主窗口）
            //   - 其余带开关      → 命令行管道（先借父控制台）
            //   - 无参数          → 主窗口
            bool consoleSemantics = mustRejectUnknown
                                    || (!shellMenuSemantics && (hasSwitch || help || register || unregister));

            if (consoleSemantics) ConsoleAttach.TryAttachToParent();
            else ConsoleAttach.HideOwnConsoleWindow();
#else
            // 命令行入口：除了外壳扩展，其余一律命令行语义。
            bool consoleSemantics = !shellMenuSemantics || mustRejectUnknown;

            // 拖拽进来的父进程是 explorer，它的控制台用户看不见；双击时本来也没有控制台。
            // 只有「用户自己敲命令」这一种才值得把父控制台接过来。
            bool consoleMode = paths.Count > 0 && !fromShell && !dragAndDrop;

            if (consoleMode || help || register || unregister)
            {
                ConsoleAttach.TryAttachToParent();
            }
            else
            {
                // 隐藏自己那个控制台，免得双击或右键时凭空多一个黑窗口。
                ConsoleAttach.HideOwnConsoleWindow();
            }
#endif

            // 便携状态不读配置，只看磁盘（程序目录旁有没有 .config 目录），避免自相矛盾。
            //
            // 副作用顺序：AppPaths.IsPortable 现在只改状态、不重置日志（那会造成
            // AppPaths ↔ LogService 循环依赖）。日志句柄必须在数据目录**定下来之后**
            // 显式重置 —— 否则后续日志仍写进上一次算出的那棵树。
            // 这里先设模式、再重置句柄，顺序不能反。
            AppPaths.IsPortable = AppPaths.DetectPortableFromDisk();
            LogService.ResetLogFiles();

            // 便携模式下外壳扩展不该在系统里留痕迹，这里一并清掉可能存在的旧注册。
            ShellRegistrationService.UnregisterQuietlyIfPortable();

            // 崩溃恢复：上次进程若被强杀，会留下 state=active 的残留状态与半截产物目录，
            // 在这里按状态文件清理残片（分卷残片/半截归档），再继续正常启动。
            TaskStateService.CleanupStaleTask();

            // —— 看门狗拉起的那一趟 ——
            //
            // 主程序被强杀后，Auto7zWatchdog.exe 会用 `-recover` 把自己再拉起一次，
            // 目的只有一件：让上面那句 CleanupStaleTask 真的执行一遍。
            // 它到达这里时恢复已经做完了，剩下的只是"按命令行语义干净退出"。
            //
            // **这一句的位置就是无限递归被断开的地方。**
            //
            // 环路是「主程序 → 起看门狗 → 看门狗 → 起主程序 → 又起看门狗」。
            // 它在两处同时被切断，任何一处成立就够：
            //
            //   1. 这个 return 在任何任务逻辑之前 —— 恢复实例永远走不到
            //      MarkTaskStarted，而看门狗只在 MarkTaskStarted 建锁成功之后才启动
            //      （见 WatchdogLauncher.Start 的调用点）；
            //   2. 看门狗给恢复实例带上了 AUTO7Z_NO_WATCHDOG=1，
            //      WatchdogLauncher.IsSuppressed 见到它一律不启动。
            //
            // 恢复实例因此是最末端的叶子：它崩了就崩了，残留仍在盘上，
            // 下次用户正常打开程序时照常清理 —— 与今天的行为完全一致，不会更差。
            if (recover)
            {
                RunRecoveryOnly();
                return;
            }

            // 命令行语义一律在这条分支上处理 —— 两个入口共用，不再各写一份。
            // 未知开关必须报错并以退出码 2 结束：静默忽略会让调用方把「参数写错」
            // 误判成「任务成功」，那比失败更坏。
            if (consoleSemantics)
            {
                RunConsolePipeline(paths.ToArray(), mode, register, unregister, help, fromShell,
                    unknownSwitches, conflictingSwitches, dragAndDrop);
                return;
            }

            LogService.CleanupOldLogs();

            _singleInstance = new SingleInstanceService();
            bool acqMain = _singleInstance.TryAcquire();
            if (!acqMain)
            {
                if (paths.Count > 0)
                {
                    // 带上模式：右键解压的 -uz 不能在交接这一步丢掉。
                    bool handed = SingleInstanceService.SendToRunningInstance(paths.ToArray(), mode);
                    if (!handed)
                    {
                        // 已有实例还没把监听管道挂上，交接必然失败。
                        // 这时宁可自己接着做，也不能把用户选中的文件丢掉。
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
                }
                Shutdown();
                return;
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
        ///   2 = 根本没跑（未知开关 / 参数缺失）
        ///   0 = 用法打印成功，或任务全部成功
        ///   1 = 任务跑了但失败或被取消
        ///
        /// 图形入口进入这里之前已经借到了父控制台，所以 Console.WriteLine 能落到用户的窗口里；
        /// 借不到（双击启动、父进程是 explorer）时输出会落空，但退出码依旧正确 ——
        /// 这正是脚本需要的那个信号。
        /// </summary>
        /// <param name="paths">解析出的待处理路径。</param>
        /// <param name="mode">模式开关（-a / -z / -uz），未指定为 null。</param>
        /// <param name="register">是否要求注册右键菜单。</param>
        /// <param name="unregister">是否要求注销右键菜单。</param>
        /// <param name="help">是否要求打印用法。</param>
        /// <param name="fromShell">参数是否来自共享内存（右键菜单）。</param>
        /// <param name="unknownSwitches">无法识别的开关，非空即拒绝。</param>
        /// <param name="conflictingSwitches">互斥的开关被同时给出，非空即拒绝。</param>
        /// <param name="dragAndDrop">是否由 explorer 拖拽启动。</param>
        private void RunConsolePipeline(string[] paths, string mode, bool register, bool unregister,
            bool help, bool fromShell, List<string> unknownSwitches, List<string> conflictingSwitches,
            bool dragAndDrop)
        {
            // 一次把全部未知开关都报出来：只报第一个的话，用户改掉它还会再撞上下一个。
            if (unknownSwitches.Count > 0)
            {
                Console.WriteLine(EnumText.GetErrorText(
                    "Err_UnknownSwitch", "无法识别的选项：{0}", string.Join(" ", unknownSwitches)));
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
                Console.WriteLine(EnumText.GetErrorText(
                    "Err_ConflictingSwitch", "选项不能同时使用：{0}",
                    string.Join(" 与 ", conflictingSwitches)));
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
                bool unregistered = ShellRegistrationService.UnregisterWithElevation();
                ShellRegistrationService.WriteRegistrationResult(unregistered, registering: false);
                Shutdown(unregistered ? 0 : 1);
                return;
            }

            // 只剩模式开关、没有路径：没有可处理的东西，按「根本没跑」处理。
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
            bool acqMain = _singleInstance.TryAcquire();
            if (!acqMain)
            {
                // 交接必须带上模式开关：否则已在运行的实例会按自己的模式处理这批路径，
                // 「右键解压」就会变成压缩。
                bool handed = SingleInstanceService.SendToRunningInstance(paths, mode);
                if (!handed)
                {
                    // 已有实例还没把监听管道挂上，交接必然失败。
                    // 宁可自己接着做，也不能把用户选中的文件丢掉。
                    RunFromCommandLine(paths, mode);
                    return;
                }

                Shutdown();
                return;
            }

            RunFromCommandLine(paths, mode);
        }

        private void RunFromCommandLine(string[] paths, string mode)
        {
            var viewModel = new Auto7zViewModel();
            viewModel.LoadConfig();
            viewModel.ApplyLanguage();

            if (mode != null) viewModel.CurrentOperationMode = ShellCommandService.ParseOperationMode(mode);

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

            // 混合批里丢了部分输入：不能只写一条默认级别看不到的 WARNING 就完事。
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
            runner.Run(paths, mode);

            // 用 Shutdown 而不是 Environment.Exit：日志与配置才有机会正常落盘。
            _singleInstance.Dispose();
            Shutdown(viewModel.LastTaskFailed || someInputRejected ? 1 : 0);
            return;
        }

        private void RunFromShellMenu(string[] paths, string mode)
        {
            var viewModel = new Auto7zViewModel();
            viewModel.LoadConfig();
            viewModel.ApplyLanguage();

            if (mode != null) viewModel.CurrentOperationMode = ShellCommandService.ParseOperationMode(mode);

            var runner = new ShellMenuTaskRunner(viewModel);
            runner.Run(paths, mode);

            _singleInstance.Dispose();
            Shutdown(!viewModel.HasPendingFiles ? 2
                : runner.Failed || viewModel.LastTaskFailed || viewModel.LastRejectedInputCount > 0 ? 1 : 0);
            return;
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
        /// 为什么单独 KillAllRunningProcesses：父进程被强杀后 7z.exe 会成为孤儿并继续
        /// 往分卷里写。恢复流程里的 KillOrphanSevenZip 已经处理了那种情况，
        /// 但它只认"组件目录下那个 7z.exe"；这里是同一件事的另一半兜底 ——
        /// 被本恢复实例间接拉起来的子进程不该被留在世上。
        /// </summary>
        private void RunRecoveryOnly()
        {
            try
            {
                SevenZipService.KillAllRunningProcesses();
            }
            catch
            {
                // 收尾失败不影响退出：进程马上要结束了，系统会回收它自己那棵子树。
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
            _singleInstance.StartListener(
                (files, handedMode) => mainWindow.EnqueueFiles(files, handedMode));
        }

        private void CheckInstallDirectory(string currentDir)
        {
            if (string.IsNullOrWhiteSpace(currentDir)) return;

            try
            {
                // 只记日志不拦启动：组件与配置都写在 %LOCALAPPDATA%\Auto7z，
                // 程序目录不可写并不影响功能，装在 Program Files 下反而是常态。
                if (!FileSystemHelper.IsDirectoryWritable(currentDir))
                {
                    new LogService().WriteLog(
                        EnumText.GetErrorText("Log_InstallDirNotWritable",
                            "程序所在目录不可写（不影响运行，组件与配置均写入 %LOCALAPPDATA%\\Auto7z）：{0}", currentDir),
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
            _singleInstance?.Dispose();

            // 右键菜单模式没有主窗口，走不到 ViewModel.OnClosing，只能在这里兜底：
            // 否则程序退出后 7z.exe 仍在后台跑，既占 CPU 也会锁住没删干净的半成品目录。
            SevenZipService.KillAllRunningProcesses();

            base.OnExit(e);
        }
    }
}
