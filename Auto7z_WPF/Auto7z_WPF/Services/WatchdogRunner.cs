#if WATCHDOG_ENTRY
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// Auto7z 看门狗入口：主程序被强杀后，替它把残留清理跑一遍。
    ///
    /// ## 它是怎么被编出来的
    ///
    /// 与其他两个入口同一套办法 —— 一份源码、一个 wrapper 工程：
    ///
    ///   Auto7z_WPF.csproj           → Auto7z.exe        （Console 子系统）
    ///   Auto7z_WPF.Gui.csproj       → Auto7zGUI.exe     （GUI 子系统，定义 GUI_ENTRY）
    ///   Auto7z_WPF.Watchdog.csproj  → Auto7zWatchdog.exe（GUI 子系统，定义 WATCHDOG_ENTRY）
    ///
    /// 两个 wrapper 都只 import 主工程、设几个属性，所以 VS2022 打开同一个 sln
    /// 就能一次编出三个产品。**整份文件包在 `#if WATCHDOG_ENTRY` 里**，
    /// 因此这段代码不会出现在另外两个 exe 中（与 Services/TestHooks.cs 是同一套规矩）。
    ///
    /// ## 它解决的是哪一段
    ///
    /// 产品自己的崩溃恢复（TaskStateService.CleanupStaleTask）只在**下次启动**时才跑。
    /// 绝大多数用户会在崩溃后重新打开程序，所以这条路径够用 —— 但它有一个明确的空洞：
    /// 用户压了 100 GB、程序被任务管理器结束、然后**再也没打开过这个程序**。
    /// 那些分卷残片就永远躺在盘上，占着几十 GB，而没有任何人会去清。
    ///
    /// 看门狗补的就是这一段：主程序开始在磁盘上留下任务状态时把看门狗拉起来，
    /// 看门狗盯着主进程；主进程正常退出 → 看门狗安静退场；
    /// 主进程横死 → 看门狗把主程序**再拉起来一次**，让它走自己的启动恢复把残片清掉。
    ///
    /// ## 它**不是**什么
    ///
    /// · 它不是第二个业务进程：不压缩、不解压、不判断产物是否完整，
    ///   连"该删哪个目录"都不知道 —— 那些全部由产品的 CleanupStaleTask 决定。
    ///   看门狗只做一件事：**发现横死，然后按原样把主程序再启动一次**。
    /// · 它不是守护进程：拉起恢复实例之后就退出，不等待、不监视、不复活自己。
    ///
    /// ## 为什么这一段不碰任何产品类型
    ///
    /// 本文件里用到的每一个类型都来自 System.*，一个 Auto7z_WPF 的类都不碰
    /// （AppPaths / LogService / TaskStateService / MigrationGate 全都不用）。
    ///
    /// 编译期它与产品同属一个程序集，所以编译器不会替我们守住这条约束 ——
    /// 靠的是这里写清楚、behaviorcheck 的 BC26/BC28 静态断言把守。
    /// 理由不是洁癖：看门狗的**全部意义**是在「产品已经不正常」时仍然能跑。
    /// 一旦它去读 AppPaths 的数据目录、或者借 LogService 写日志，
    /// 就顺带触发了那些类背后的一整条初始化链（搬迁写入闸、单实例、注册表探测），
    /// 其中任何一环被上次崩溃留在不确定状态，看门狗就跟着起不来 ——
    /// 而"起不来"恰恰是它唯一不该有的结局。
    ///
    /// ## 与产品之间的全部契约
    ///
    /// 只有两样东西：**命令行参数**（见 <see cref="Parse"/>）和**磁盘上的 job.lock**。
    /// 后者是产品本来就有的真相源，看门狗只是去读一眼，不写、不改。
    /// 这样两边不会出现"看门狗认为崩了、产品认为没崩"的分歧 —— 只有一份事实。
    ///
    /// ## 无限递归是怎么被断开的
    ///
    /// 环路是「主程序 → 拉起看门狗 → 看门狗 → 拉起主程序 → 又拉起看门狗」。
    /// 断开点有三道，任何一道成立就够了：
    ///
    ///   1. 产品只在 <see cref="TaskStateService.MarkTaskStarted"/> **建锁成功之后**才启动看门狗。
    ///      恢复实例（`-recover`）压根不走那条路径 —— 它在 App 起手处就跑完恢复然后退出。
    ///   2. 恢复实例的环境里带着 AUTO7Z_NO_WATCHDOG=1，产品见到它一律不起看门狗。
    ///   3. 看门狗拉起恢复实例之后**自己退出**，不为恢复实例再起一个看门狗。
    ///
    /// 恢复实例是最末端的叶子节点：它崩了就崩了，残留仍在盘上，
    /// 下次用户正常启动时照常清理 —— 与没有看门狗时完全一致，不会更差。
    /// </summary>
    public static class WatchdogRunner
    {
        #region 参数与常量
        /// <summary>
        /// 产品用来告诉看门狗"这一趟不用你管"的环境变量。
        ///
        /// 恢复实例由看门狗拉起，它自己绝不能再起一个看门狗 —— 否则环路闭合。
        /// 这道防线是**兜底**：真正起作用的是「产品只在建锁成功后启动看门狗」，
        /// 但那条约束依赖 MarkTaskStarted 的调用点不变。
        /// 将来有人把启动挪到别处（比如 Application_Startup），第一条就断了，
        /// 这一条还能挡住无限进程链。
        ///
        /// 名字必须与 <see cref="WatchdogLauncher.SuppressVariable"/> 逐字一致。
        /// 两处各写一遍常量而不是互相引用，是为了让本文件不依赖任何产品类型 ——
        /// 值的一致性由 behaviorcheck 的 BC24/BC25 两条断言把守。
        /// </summary>
        private const string NoWatchdogVariable = "AUTO7Z_NO_WATCHDOG";

        /// <summary>恢复实例的开关，由产品的 ShellCommandService 识别。</summary>
        private const string RecoverSwitch = "-recover";

        /// <summary>
        /// 图形入口的程序集名（不含扩展名），供人工启动时重定向。
        ///
        /// 刻意不用文件名：<c>Auto7zGUI (1).exe</c> 这类改名会让重定向静默失效。
        /// 程序集名写在 PE 头里，由 <c>&lt;AssemblyName&gt;</c> 在编译期钉死。
        /// <b>本文件不引用任何产品类型</b>（见 BC28），所以这里自己读 PE 头，
        /// 不调用 <c>ExecutableLocator</c> —— 那是产品侧的类。
        /// </summary>
        private const string GuiAssemblyName = "Auto7zGUI";

        /// <summary>命令行入口的程序集名（图形入口缺失时的退路）。</summary>
        private const string ConsoleAssemblyName = "Auto7z";

        /// <summary>轮询兜底间隔（毫秒）。只在拿不到进程句柄、无法阻塞等待时使用。</summary>
        private const int PollIntervalMs = 500;

        /// <summary>job.lock 里 jobId 与 PID 所在的行号（见产品的 TryCreateLock）。</summary>
        private const int LockJobIdLine = 0;
        private const int LockPidLine = 1;

        private static readonly UTF8Encoding _utf8NoBom = new UTF8Encoding(false);

        private static string _logDirectory;
        #endregion

        #region 入口
        /// <summary>
        /// 进程入口。由 Auto7z_WPF.Watchdog.csproj 的 StartupObject 指到这里。
        ///
        /// 退出码语义（只在被脚本直接调用时有意义，产品不看它）：
        ///   0 = 主程序正常退出，或本进程无事可做
        ///   1 = 发现主程序横死并已拉起恢复实例
        /// </summary>
        public static int Main(string[] args)
        {
            Options options;

            // **人工双击 / 手工启动 → 重定向到图形界面。**
            //
            // 这是一个 GUI 子系统的 exe：没有控制台、没有窗口、几十毫秒就退出。
            // 用户从资源管理器里双击它，看到的只有"什么也没发生"或者"闪了一下"——
            // 比报错更让人迷惑。它本来也不是给用户点的东西。
            //
            // 所以"没带产品参数"一律当作人工启动：把同目录的图形界面拉起来，
            // 让用户看到熟悉的窗口，然后自己安静退场。
            ParseResult parsed = Parse(args, out options);

            if (parsed != ParseResult.Ok)
            {
                // **两种失败要分开处置，混在一起只能二选一错一半。**
                //
                //   · NotForMe  —— 用户自己双击的。他期望看到程序，所以给他界面。
                //   · Incomplete —— 产品拉起的但参数不全。这时**绝不能弹界面**：
                //                   那是在用户任务进行中凭空冒出一个主窗口。
                //                   可又没有数据目录可写日志，只能安静退场 ——
                //                   这是唯一没有副作用的处置，缺陷由产品侧的
                //                   WatchdogLauncher.TryLaunch 记日志（它知道日志往哪写）。
                if (parsed == ParseResult.NotForMe) RedirectToGui();
                return 0;
            }

            // 数据目录就是产品算出来的那个（含测试的 AUTO7Z_DATA_ROOT 改道），
            // 日志与 job.lock 都挂在它下面 —— 看门狗自己不再算一遍路径，
            // 两处各算一次迟早会算出两个不同的地方。
            _logDirectory = Path.Combine(options.DataDirectory, "Logs");

            // 先核身份再等待：PID 会被 Windows 重用。产品把它的**进程启动时间**
            // 一起传过来，就是为了回答"这个 PID 现在指向的还是不是当初那个进程"。
            // 对不上说明主程序早已退出、这个 PID 已经归别人了 —— 此时等待毫无意义。
            TargetState state = ProbeTarget(options);

            if (state == TargetState.AlreadyGone)
            {
                // 主程序在看门狗起来之前就已经结束了（常见于短任务：
                // Process.Start 与主程序退出几乎同时发生）。是不是崩溃，由锁文件说了算。
                return HandleTargetExit(options);
            }

            if (state == TargetState.Unknown)
            {
                // 查不到这个进程（权限/会话隔离），既不能当成"还活着"死等，
                // 也不能当成"已死"去拉起恢复 —— 后者会在别的用户的实例正在跑时
                // 凭空多清一遍。留一条日志然后退场，交给下次启动的常规恢复。
                WriteLog("看门狗无法查询主进程（PID=" + options.Pid
                         + "），本次不监视，退出");
                return 0;
            }

            // **这里刻意不写日志。**
            //
            // 「看门狗开始监视」是每次任务都会发生的事 —— 写进常规日志的话，
            // 它就成了每一行任务日志的噪声；而产品的 ErrorLevel 配置正是靠
            // 「Error 级别下常规日志里一行 INFO 都没有」来验证的
            // （behaviorcheck 的日志级别用例据此断言）。看门狗读不到那份配置
            // （见文件顶部「不碰任何产品类型」），所以它不该擅自往那个文件里写。
            //
            // 需要这条信息时的证据链依然完整：真出了事，
            // 下面的 WARNING 会连 PID 一起写进问题日志 —— 那正是用户会交上来的文件。

            // **无限期等待。** 这里刻意没有超时：
            // 一个 100 GB 的压缩任务在 mx=9 / mmt=1 下要跑十几个小时，
            // 任何"合理"的超时都会把正常任务误判成卡死。
            // 看门狗等的是进程句柄，不是时间 —— 进程活着它就一直在等，开销为零。
            WaitForTargetExit(options);

            return HandleTargetExit(options);
        }
        #endregion

        #region 主进程退出后的处置
        /// <summary>
        /// 主进程已经结束：判断是"正常收工"还是"横死"，后者才拉起恢复实例。
        ///
        /// **判据是磁盘上的 job.lock，不是退出码、也不是命名事件。**
        ///
        /// 为什么不用退出码：被强杀的进程根本没有退出码可读（或者读到的是
        /// 异常终止码，与"自己主动 return 1"难以区分）。为什么不用命名事件：
        /// 那需要产品在退出路径上"记得"去 set 一次，任何一条没走到 set 的
        /// 正常退出路径都会变成假崩溃。而锁文件是产品**已经在维护**的真相源：
        ///
        ///   · 任务正常收尾 → MarkTaskFinished 删掉锁 → 这里读到"没有锁" → 不打扰
        ///   · 进程横死      → 锁留在盘上          → 这里读到"有锁"   → 拉起恢复
        ///
        /// 两侧读的是同一个文件，不存在"看门狗认为崩了、产品认为没崩"的分歧。
        /// </summary>
        private static int HandleTargetExit(Options options)
        {
            string lockPath = Path.Combine(options.DataDirectory, "job.lock");

            string lockJobId;
            int lockPid;
            if (!TryReadLock(lockPath, out lockJobId, out lockPid))
            {
                // 没有锁 = 主程序走完了自己的收尾（或压根没开始任务）。
                // 这是绝大多数情况，也是唯一"什么都不该做"的情况。
                //
                // **静默退场，不写日志。** 每跑完一个正常任务都会走到这一支，
                // 写一行 INFO 就等于给每一份正常日志加一行噪声；而产品的
                // ErrorLevel 配置正是靠「Error 级别下常规日志里一行 INFO 都没有」
                // 来验证的。看门狗读不到那份配置（见文件顶部「不碰任何产品类型」），
                // 就不该擅自往那个文件里写。
                return 0;
            }

            // **锁不是我这一趟的进程留下的，就不动。**
            //
            // PID 是唯一需要比对的判据。理由：锁文件是全局单槽，永远记录**最新那个任务**。
            // 同一个进程可以先跑压缩、再跑解压 —— 看门狗只在第一个任务开始时启动过。
            // 而 PID 在这个时点是可靠的：我还活着的时候不可能有第二个进程用同一个 PID；
            // 我死了之后若 PID 被重用，新进程写进锁里的也会是**它自己的** PID，
            // 与我看守的这个对不上。所以「锁里的 PID == 我看守的 PID」
            // 精确等价于「这个锁是我这个进程留下的」。
            if (lockPid != options.Pid)
            {
                // 这一支值得留痕，用 Warning：它意味着「盘上有一个锁，
                // 但它不属于我刚看守的那个进程」—— 有可能是另一个实例正在跑
                // （正常），也可能是锁内容被人改过（异常）。两种都值得在问题日志里
                // 留一行，而正常收工（上面那一支）不值得。
                WriteLog("看门狗：锁里的 PID（" + lockPid.ToString(CultureInfo.InvariantCulture)
                         + "）与本次监视的 PID（" + options.Pid.ToString(CultureInfo.InvariantCulture)
                         + "）不一致，说明锁属于另一个进程，本次不清理");
                return 0;
            }

            WriteLog("看门狗：主进程（PID=" + options.Pid + "）在任务 " + lockJobId
                     + " 进行中被终止，锁文件仍留在盘上 —— 拉起恢复实例清理残留");

            return RelaunchForRecovery(options) ? 1 : 0;
        }

        /// <summary>
        /// 把主程序再拉起来一次，让它跑自己的启动恢复。
        ///
        /// **拉起的是主程序本身，不是看门狗、也不是另写的一份清理代码。**
        /// 这样"崩溃后清理"永远只有一份实现（TaskStateService.CleanupStaleTask），
        /// 看门狗里不复制任何一行删除逻辑 —— 复制出来的那份迟早会与产品那份分叉。
        /// </summary>
        private static bool RelaunchForRecovery(Options options)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = options.LauncherPath,
                    Arguments = RecoverSwitch,
                    UseShellExecute = false,

                    // 恢复实例是 Console 子系统的 Auto7z.exe 时，这一句让它不弹黑窗口。
                    // 恢复过程要跑 7z t 校验、删几十 GB 文件，可能持续十几秒；
                    // 弹一个黑窗口给用户看，他会以为"程序自己又启动了"。
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(options.LauncherPath)
                };

                // 三道防线的第二道：恢复实例自己绝不再起看门狗。
                startInfo.EnvironmentVariables[NoWatchdogVariable] = "1";

                using (Process.Start(startInfo))
                {
                    // 立刻放手：恢复实例是叶子节点，看门狗不等待、不监视、不复活它。
                    // 它崩了就是崩了，残留留在盘上，下次用户正常启动照常清理。
                }

                WriteLog("看门狗：已拉起恢复实例 " + options.LauncherPath + " " + RecoverSwitch);
                return true;
            }
            catch (Exception ex)
            {
                // 拉起失败不是灾难：残留还在盘上，用户下次打开程序时照常清理。
                // 但必须留痕 —— 否则"看门狗明明装了却没清"就成了一条无从追查的悬案。
                WriteLog("看门狗：拉起恢复实例失败（" + options.LauncherPath + "）：" + ex.Message
                         + "；残留将留待下次正常启动时清理");
                return false;
            }
        }
        #endregion

        #region 进程存活探测与等待
        /// <summary>目标进程的三种状态。</summary>
        private enum TargetState
        {
            /// <summary>进程仍在运行，可以开始等待。</summary>
            Alive,

            /// <summary>进程已经结束（或 PID 已被别的进程占用）。</summary>
            AlreadyGone,

            /// <summary>无法查询（权限不足 / 会话隔离）。既不能当活着，也不能当已死。</summary>
            Unknown
        }

        /// <summary>
        /// 判断目标进程是否仍是"当初那个进程"。
        ///
        /// 判据与产品侧的 IsSameProcessAlive 一致：**PID 相同且启动时间相同**。
        /// 只比 PID 会被 Windows 的 PID 重用骗到 —— 那时看门狗会去等一个毫不相干的进程，
        /// 等到它退出之后再误判"主程序横死"，凭空拉起一次恢复。
        /// </summary>
        private static TargetState ProbeTarget(Options options)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(options.Pid);
            }
            catch (ArgumentException)
            {
                // 这个 PID 上没有进程：不是"问不到"，是"确认没有"。
                return TargetState.AlreadyGone;
            }
            catch
            {
                return TargetState.Unknown;
            }

            using (process)
            {
                try
                {
                    if (process.HasExited) return TargetState.AlreadyGone;
                }
                catch
                {
                    return TargetState.Unknown;
                }

                // 没记启动时间（产品读不到 StartTime 的极端情况）：退回只比 PID。
                if (string.IsNullOrEmpty(options.StartTimeUtc)) return TargetState.Alive;

                try
                {
                    DateTime recorded;
                    if (!DateTime.TryParse(options.StartTimeUtc, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out recorded))
                    {
                        // 传进来的值解析不了：按"是同一个进程"处理更安全 ——
                        // 误判成"已死"会立刻拉起恢复实例，那是在别人任务进行中动手。
                        return TargetState.Alive;
                    }

                    DateTime recordedUtc = recorded.Kind == DateTimeKind.Utc
                        ? recorded
                        : recorded.ToUniversalTime();

                    // 允许 2 秒误差：产品写锁时读一次 StartTime，看门狗这里再读一次，
                    // 两次取值来源不同（内核 vs .NET 缓存），不是逐位相等。
                    double deltaSeconds = Math.Abs((process.StartTime.ToUniversalTime() - recordedUtc).TotalSeconds);
                    return deltaSeconds <= 2.0 ? TargetState.Alive : TargetState.AlreadyGone;
                }
                catch
                {
                    // 读不到 StartTime（权限受限）：按"还活着"处理。
                    // 误判成已死会立刻动手，误判成活着只是让看门狗多等一会儿。
                    return TargetState.Alive;
                }
            }
        }

        /// <summary>阻塞等待目标进程结束。</summary>
        private static void WaitForTargetExit(Options options)
        {
            try
            {
                using (var process = Process.GetProcessById(options.Pid))
                {
                    // 无限期等待进程句柄。这是最省资源的方式：内核态阻塞，零轮询。
                    process.WaitForExit();
                    return;
                }
            }
            catch
            {
                // 句柄拿不到（权限/竞态）：退到轮询。轮询很廉价，而且这条路径本来就少见。
            }

            while (true)
            {
                Thread.Sleep(PollIntervalMs);

                TargetState state = ProbeTarget(options);
                if (state == TargetState.AlreadyGone) return;

                // Unknown 也继续等：查不到通常意味着进程正在退出过程中，
                // 再等一轮大概率就变成 AlreadyGone 了。
            }
        }
        #endregion

        #region 锁文件读取
        /// <summary>
        /// 读 job.lock 的 jobId 与 PID（前两行）。
        ///
        /// 文件不存在、读不了、内容不足两行 —— 一律返回 false，
        /// 也就是"没有需要处理的残留"。**这个方向的兜底是安全的**：
        /// 判成"没锁"只是不做额外的清理，而启动恢复仍然会在下次打开程序时跑。
        /// 反过来判成"有锁"却读不出内容，就会拉起一次毫无意义的恢复。
        /// </summary>
        private static bool TryReadLock(string lockPath, out string jobId, out int pid)
        {
            jobId = null;
            pid = 0;

            try
            {
                if (!File.Exists(lockPath)) return false;

                string[] lines = File.ReadAllLines(lockPath, _utf8NoBom);
                if (lines == null || lines.Length <= LockPidLine) return false;

                jobId = (lines[LockJobIdLine] ?? string.Empty).Trim();
                if (jobId.Length == 0) return false;

                return int.TryParse((lines[LockPidLine] ?? string.Empty).Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
            }
            catch
            {
                // 正在被别的实例读写、或被占用：当作"读不到"。
                return false;
            }
        }
        #endregion

        #region 命令行解析
        /// <summary>产品传给看门狗的全部信息。</summary>
        private sealed class Options
        {
            /// <summary>被监视的主进程 PID。</summary>
            public int Pid;

            /// <summary>主进程的启动时间（UTC ISO-8601），用于识破 PID 重用。可能为空。</summary>
            public string StartTimeUtc;

            /// <summary>产品数据目录（job.lock 与 Logs 都在它下面）。</summary>
            public string DataDirectory;

            /// <summary>恢复时要拉起的可执行文件（就是主程序自己）。</summary>
            public string LauncherPath;
        }

        /// <summary>
        /// 解析结果。返回值必须分三种，调用方也要分别处置 ——
        /// 合并成「成功/失败」会逼出一个错误的选择：要么给用户弹窗口，要么静默退出。
        /// </summary>
        private enum ParseResult
        {
            /// <summary>参数完整：是产品拉起的，可以开始监视。</summary>
            Ok,

            /// <summary>不像产品拉起的（没参数 / 不认识的开关）—— 视为人工启动。</summary>
            NotForMe,

            /// <summary>带 --pid 但其余参数不全：产品侧的内部错误。</summary>
            Incomplete
        }

        /// <summary>
        /// 解析参数。
        ///
        /// 参数形态刻意保持扁平、无嵌套、无引号语法 —— 它只由产品生成，
        /// 不需要支持手写，所以不值得为它写一个通用解析器。
        /// </summary>
        private static ParseResult Parse(string[] args, out Options options)
        {
            options = null;

            if (args == null || args.Length == 0) return ParseResult.NotForMe;

            var parsed = new Options();

            // 「见到了 --pid」这个事实本身就是"产品拉起的"的凭据：
            // 人工启动不可能知道自己在哪个进程里、也不会恰好带上这个词。
            bool sawPidSwitch = false;

            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i];
                if (string.IsNullOrEmpty(name)) continue;

                // 每个开关都要求后面跟着值；缺值说明参数被截断了。
                string value = i + 1 < args.Length ? args[i + 1] : null;

                switch (name)
                {
                    case "--pid":
                        sawPidSwitch = true;
                        if (value == null || !int.TryParse(value, NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out parsed.Pid))
                        {
                            return ParseResult.Incomplete;
                        }
                        i++;
                        break;

                    case "--start":
                        parsed.StartTimeUtc = value ?? string.Empty;
                        i++;
                        break;

                    case "--data":
                        parsed.DataDirectory = value;
                        i++;
                        break;

                    case "--launcher":
                        parsed.LauncherPath = value;
                        i++;
                        break;

                    default:
                        // 不认识的参数：不是产品生成的参数形态。
                        // 静默忽略会让参数拼错变成"看门狗在跑、但什么都不做"，更难排查。
                        //
                        // **但已经见过 `--pid` 时不能返回 NotForMe。**（D2-219）
                        //
                        // `NotForMe` 的语义是「用户自己双击的」→ `Main` 会调
                        // `RedirectToGui()` **弹主窗口**。而 `--pid` 只有产品会传
                        // （注释写得很清楚：「人工启动不可能知道自己在哪个进程里」），
                        // 所以「见过 --pid 又出现不认识的开关」= **产品侧多传了一个开关**
                        // （将来新增开关、或参数拼错），绝不是用户双击。
                        //
                        // 那种情况下弹主窗口，正好发生在用户任务进行中 —— 正是
                        // `Incomplete` 分支的注释明令禁止的事（「绝不能弹界面：
                        // 那是在用户任务进行中凭空冒出一个主窗口」）。
                        //
                        // 因此这里按「带 --pid 但参数不全」处理：安静退场，
                        // 缺陷由产品侧的 `WatchdogLauncher.TryLaunch` 记日志。
                        return sawPidSwitch ? ParseResult.Incomplete : ParseResult.NotForMe;
                }
            }

            // 没有 --pid：不是产品拉起的，走重定向。
            if (!sawPidSwitch) return ParseResult.NotForMe;

            // 是产品拉起的，但参数不全。**这时绝不能弹图形界面** ——
            // 那会在用户任务进行中凭空冒出一个主窗口，而用户什么也没点。
            if (parsed.Pid <= 0
                || string.IsNullOrEmpty(parsed.DataDirectory)
                || string.IsNullOrEmpty(parsed.LauncherPath))
            {
                return ParseResult.Incomplete;
            }

            options = parsed;
            return ParseResult.Ok;
        }
        #endregion

        #region 人工启动 → 重定向到图形界面
        /// <summary>
        /// 用户自己启动了看门狗：把图形界面拉起来，然后退出。
        ///
        /// 这个 exe 本来就不该被用户直接运行。但它确实躺在程序目录里，
        /// 而资源管理器里所有 exe 长得一样 —— 用户点错是必然会发生的事。
        /// 点错之后"什么都没有发生"是最差的反馈：用户会以为程序坏了、或者以为
        /// 自己点错了地方却不敢确定。所以宁可替他打开正常界面。
        /// </summary>
        /// <summary>
        /// 在目录里找程序集名为 <paramref name="assemblyName"/> 的 exe。
        ///
        /// 与产品侧的 <c>ExecutableLocator</c> 是同一套判据（读 PE 头的
        /// <c>InternalName</c>），但这里**刻意重新实现一遍**：
        /// 本文件不许引用任何产品类型（BC28），看门狗的全部意义是在
        /// 「产品已经不正常」时仍然能跑。
        /// </summary>
        /// <param name="directory">搜索目录。</param>
        /// <param name="assemblyName">目标程序集名，不含扩展名。</param>
        /// <returns>找到时返回完整路径，否则 null。</returns>
        private static string FindByAssemblyName(string directory, string assemblyName)
        {
            try
            {
                if (!Directory.Exists(directory)) return null;

                // 精确名优先：正常部署下不产生任何额外 IO。
                string exact = Path.Combine(directory, assemblyName + ".exe");
                if (File.Exists(exact)) return exact;

                foreach (string candidate in Directory.GetFiles(directory, "*.exe"))
                {
                    string actual = ReadAssemblyName(candidate);
                    if (actual != null &&
                        string.Equals(actual, assemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // 目录不可用/无权限：当作找不到。
            }

            return null;
        }

        /// <summary>
        /// 读 exe 的程序集名（PE 头里的 <c>InternalName</c>，去掉 <c>.exe</c> 后缀）。
        ///
        /// 实测：<c>InternalName = AssemblyName + ".exe"</c>，而三个 exe 的
        /// <c>ProductName</c> 都是 <c>Auto7z_WPF</c> —— 只能靠 InternalName 区分。
        /// 用 <c>FileVersionInfo</c> 而非 <c>Assembly.LoadFrom</c>：
        /// 后者会把目标程序集加载进本进程并触发模块初始化，副作用不可控。
        /// </summary>
        private static string ReadAssemblyName(string path)
        {
            try
            {
                string name = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).InternalName;
                if (string.IsNullOrWhiteSpace(name)) return null;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(0, name.Length - 4);
                }
                return name;
            }
            catch
            {
                // 读不到（非 PE、无权限、被占用、损坏）一律当作「不是它」。
                return null;
            }
        }

        private static void RedirectToGui()
        {
            try
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;

                // 优先图形入口：用户点的是"打开程序"，那就给他完整的界面。
                // 按**程序集名**找，不按文件名：用户改名后重定向仍然有效。
                string target = FindByAssemblyName(directory, GuiAssemblyName)
                              ?? FindByAssemblyName(directory, ConsoleAssemblyName);

                // 同目录找不到主程序：说明这个 exe 被单独拷出来了。
                // 此时无声退场 —— 没有可重定向的目标，弹一个错误框反而是打扰。
                if (target == null) return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true,
                    WorkingDirectory = directory
                });
            }
            catch
            {
                // 重定向失败也只能放过：本进程没有用户可见的输出通道，
                // 弹框需要额外的窗体依赖，不值得为一次"用户点错了"引入。
            }
        }
        #endregion

        #region 日志
        /// <summary>
        /// 写一条**问题**日志。
        ///
        /// **看门狗只往问题日志里写，也只写 Warning。** 这一条不是随手的风格选择：
        ///
        /// · 常规日志（`Auto7z_YYYY-MM-DD.log`）属于正常运行的流水账，它的内容
        ///   受产品的 `ErrorLevel` 配置管辖。看门狗读不到那份配置
        ///   （见文件顶部「不碰任何产品类型」），所以它**没有资格**往那个文件里写 ——
        ///   实测下场就是 `ErrorLevel=Error` 时常规日志里凭空多出 INFO 行，
        ///   而该配置的意义正是「Error 级别下不该有任何 INFO」。
        /// · 问题日志（`Auto7z_Issue_*.log`）是用户反馈时唯一会交上来的那份。
        ///   看门狗做的是「崩溃之后收拾残局」这类必须留痕的事 ——
        ///   它出问题时，证据必须出现在那份文件里。
        ///
        /// 于是规则简化成一句话：**看门狗只在真的有事发生时说话，而且只说问题。**
        /// 每跑完一个正常任务就静默退场，一行都不写。
        ///
        /// 格式与产品完全一致（`yyyy-MM-dd HH:mm:ss [WARNING]：message`，全角冒号），
        /// 这样两边的行可以按时间合并到同一份文件里读，不会出现两种排版。
        ///
        /// 这里刻意不用产品的 LogService，尽管本文件就在产品程序集里。
        /// LogService 每次写入都要取 MigrationGate 的读锁，而看门狗运行在
        /// 「主程序刚刚横死」这个时点 —— 那把闸的状态正是最不可预期的东西。
        /// 十几行文件 I/O 换来一条"任何状态下都能写出去"的保证，值。
        /// </summary>
        private static void WriteLog(string message)
        {
            if (string.IsNullOrEmpty(_logDirectory)) return;

            try
            {
                Directory.CreateDirectory(_logDirectory);

                string path = Path.Combine(_logDirectory,
                    "Auto7z_Issue_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");

                // 每次打开再关闭：本进程随时可能被一起强杀（taskkill /T），
                // 缓冲着没落盘的那几行恰好是最关键的那几行。
                using (var writer = new StreamWriter(path, true, _utf8NoBom))
                {
                    writer.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                                     + " [WARNING]：" + message);
                }
            }
            catch
            {
                // 日志失败不影响任何判断：看门狗的动作不依赖日志是否写成。
            }
        }
        #endregion
    }
}
#endif
