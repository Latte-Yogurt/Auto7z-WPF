#if WATCHDOG_ENTRY
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// Auto7z 看门狗入口：确认目标退出且命中归属锁时，请求主程序执行恢复。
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
    /// 因此这段代码不会出现在另外两个 exe 中（TestHooks 则按 DEBUG 选择编译）。
    ///
    /// ## 它解决的是哪一段
    ///
    /// 产品自己的崩溃恢复（TaskStateService.CleanupStaleTask）只在**下次启动**时才跑。
    /// 绝大多数用户会在崩溃后重新打开程序，所以这条路径够用 —— 但它有一个明确的空洞：
    /// 用户压了 100 GB、程序被任务管理器结束、然后**再也没打开过这个程序**。
    /// 那些分卷残片就永远躺在盘上，占着几十 GB，而没有任何人会去清。
    ///
    /// 主程序启动时就拉起看门狗，不必先有任务。主进程退出时，
    /// 只有找到属于它的任务锁才拉起恢复实例，状态异常但缺锁只留诊断。
    ///
    /// ## 它**不是**什么
    ///
    /// · 它不是第二个业务进程：不压缩、不解压、不判断产物是否完整，
    ///   连"该删哪个目录"都不知道 —— 那些全部由产品的 CleanupStaleTask 决定。
    ///   看门狗只在确认退出且命中归属锁后，尝试以恢复开关重新启动主程序。
    /// · 它不是守护进程：拉起恢复实例之后就退出，不等待、不监视、不复活自己。
    ///
    /// ## 日志与监视相互独立
    ///
    /// 当前进程按实际命中的数据根初始化公共日志上下文，不继承任何等级开关。
    /// 不根据日志是否成功来判断主进程状态。
    ///
    /// ## 与产品之间的全部契约
    ///
    /// 请求恢复前先依据命令行参数（见 <see cref="Parse"/>）核实目标退出，再检查 job.lock 归属。
    /// 可选的中继关联号和只读的 TaskState.json 仅用于诊断，不赋予任何恢复权限。
    /// 看门狗只请求恢复，产品仍须自行复核，不能把拉起视作已清理。
    ///
    /// ## 无限递归是怎么被断开的
    ///
    /// 环路是「主程序 → 拉起看门狗 → 看门狗 → 拉起主程序 → 又拉起看门狗」。
    /// 主程序有两道独立防线，看门狗本身也不监视恢复实例：
    ///
    ///   1. 恢复实例（`-recover`）在 App 的启动看门狗调用之前做完恢复就返回。
    ///   2. 恢复实例的环境里带着 AUTO7Z_NO_WATCHDOG=1，产品见到它一律不起看门狗。
    ///   3. 看门狗拉起恢复实例之后**自己退出**，不为恢复实例再起一个看门狗。
    ///
    /// 恢复实例是最末端的叶子节点：它崩了就崩了，残留仍在盘上，
    /// 下次用户正常启动时仍会按原规则检查，不保证清理成功。
    /// </summary>
    public static class WatchdogRunner
    {
        #region 参数与常量
        /// <summary>
        /// 看门狗给恢复实例设置的环境变量，用来抑制它再启动看门狗。
        ///
        /// 恢复实例由看门狗拉起，它自己绝不能再起一个看门狗 —— 否则环路闭合。
        /// 即使将来误改恢复实例的早退位置，这道防线仍能断开环路。
        ///
        /// 名字必须与 <see cref="WatchdogLauncher.SuppressVariable"/> 逐字一致。
        /// behaviorcheck 的 BC24/BC25 分别检查恢复侧设置和产品侧读取。
        /// </summary>
        private const string NoWatchdogVariable = "AUTO7Z_NO_WATCHDOG";

        /// <summary>恢复实例的开关，由产品的 ShellCommandService 识别。</summary>
        private const string RecoverSwitch = "-recover";

        /// <summary>
        /// 图形入口的程序集名（不含扩展名），供人工启动时重定向。
        ///
        /// 先按约定文件名查找，未命中时再尝试定位 <c>Auto7zGUI (1).exe</c> 等改名文件。
        /// 回退时以版本资源 InternalName 去掉末尾 .exe 后匹配目标名，
        /// 不读取 CLR 程序集清单。这里保留独立的查找实现，
        /// 不调用产品侧的 <c>ExecutableLocator</c>。
        /// </summary>
        private const string GuiAssemblyName = "Auto7zGUI";

        /// <summary>命令行入口的程序集名（图形入口缺失时的退路）。</summary>
        private const string ConsoleAssemblyName = "Auto7z";

        /// <summary>job.lock 里 jobId 与 PID 所在的行号（见产品的 TryCreateLock）。</summary>
        private const int LockJobIdLine = 0;
        private const int LockPidLine = 1;

        private static readonly UTF8Encoding _utf8NoBom = new UTF8Encoding(false);

        private static LogService _log;
        private const string TraceVariable = "AUTO7Z_WATCHDOG_TRACE";
        private static string _context;
        #endregion

        #region 入口
        /// <summary>
        /// 看门狗工程定义 WATCHDOG_ENTRY，并将 App.xaml 改为 Page，避免生成另一个 Main。
        ///
        /// 退出码语义（只在被脚本直接调用时有意义，产品不看它）：
        ///   0 = 未报告拉起恢复实例，包括参数不全、无法核实、没有匹配锁或拉起失败等
        ///   1 = 恢复启动调用报告成功，不代表确认崩溃或清理成功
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
                //   · NotForMe  —— 按人工启动处理，尝试重定向。
                //   · Incomplete —— 见过 --pid 但参数有误。这时**绝不能弹界面**：
                //                   那是在用户任务进行中凭空冒出一个主窗口。
                //                   即使已有数据目录，也在设置日志根和记录启动证据之前退出。
                //                   启动器只观察中继，不能从中继结果获知
                //                   看门狗进程是否通过了参数解析。
                if (parsed == ParseResult.NotForMe) RedirectToGui();
                return 0;
            }

            // 先用产品传入的启动时数据目录作为日志根（含 AUTO7Z_DATA_ROOT 改道）。
            // 后续按实际命中的锁或缺锁诊断时的当前模式选根，
            // 因为主进程可能已切换便携模式。
            BindDataDirectory(options.DataDirectory);

            RecordStart(options);

            // 不以 PID 重新打开已核验的进程。等待失败与确认退出的处理必须分开。
            if (WaitForTargetExit(options, out string stage) == TargetState.AlreadyGone) return HandleTargetExit(options);
            _log?.WriteLog("WD.UNKNOWN " + _context + " stage=" + stage + " 看门狗无法核实或等待主进程，未确认退出，留待下次正常启动恢复", LogService.ErrorLevel.Warning);
            return 0;
        }
        #endregion

        #region 主进程退出后的处置
        /// <summary>
        /// 主进程已经结束：仅在找到匹配锁时尝试拉起恢复实例，不推断具体退出原因。
        ///
        /// **判据是磁盘上的 job.lock，不是退出码、也不是命名事件。**
        ///
        /// 为什么不用退出码：被强杀的进程根本没有退出码可读（或者读到的是
        /// 异常终止码，与"自己主动 return 1"难以区分）。为什么不用命名事件：
        /// 那需要产品在退出路径上"记得"去 set 一次，任何一条没走到 set 的
        /// 正常退出路径都会变成假崩溃。而锁文件是产品**已经在维护**的真相源：
        ///
        ///   · 任务正常收尾并删锁 → 没有匹配锁 → 不请求恢复
        ///   · 退出后仍有匹配锁 → 尝试拉起恢复实例
        ///
        /// 这是请求恢复的判据，不替代产品对残留的复核。
        /// </summary>
        private static int HandleTargetExit(Options options)
        {
            LockSnapshot owned = FindOwnedLock(options);
            if (owned == null)
            {
                RecordMissingLock(options);
                return 0;
            }

            // 日志跟随真正命中的锁。便携切换后不能继续把诊断写到旧目录。
            BindDataDirectory(owned.DataDirectory);
            _log?.WriteLog("WD.OWNED " + _context + " 看门狗：主进程退出后仍有匹配锁，拉起恢复实例清理残留", LogService.ErrorLevel.Warning);

            return RelaunchForRecovery(options, owned) ? 1 : 0;
        }

        /// <summary>
        /// 把主程序再拉起来一次，让它跑自己的启动恢复。
        ///
        /// **拉起的是主程序本身，不是看门狗、也不是另写的一份清理代码。**
        /// 这样"崩溃后清理"永远只有一份实现（TaskStateService.CleanupStaleTask），
        /// 看门狗里不复制任何一行删除逻辑 —— 复制出来的那份迟早会与产品那份分叉。
        /// </summary>
        private static bool RelaunchForRecovery(Options options, LockSnapshot owned)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = options.LauncherPath,
                    Arguments = RecoverSwitch,
                    UseShellExecute = false,

                    // 恢复实例是 Console 子系统的 Auto7z.exe 时，这一句让它不弹黑窗口。
                    // 恢复过程可能要跑 7z t 校验、删几十 GB 文件，持续十几秒；
                    // 弹一个黑窗口给用户看，他会以为"程序自己又启动了"。
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(options.LauncherPath)
                };

                // 三道防线的第二道：恢复实例自己绝不再起看门狗。
                startInfo.EnvironmentVariables[NoWatchdogVariable] = "1";
                startInfo.EnvironmentVariables.Remove(TraceVariable);
                // 只传模式，不从命令行向主程序注入任意恢复路径。普通启动仍按磁盘判定。
                if (!string.IsNullOrEmpty(options.LocalDataDirectory) && !string.IsNullOrEmpty(options.PortableDataDirectory))
                {
                    startInfo.EnvironmentVariables["AUTO7Z_RECOVERY_MODE"] = string.Equals(owned.DataDirectory,
                        options.LocalDataDirectory, StringComparison.OrdinalIgnoreCase) ? "local" : "portable";
                }

                using (Process.Start(startInfo))
                {
                    // 立刻放手：恢复实例是叶子节点，看门狗不等待、不监视、不复活它。
                    // 若它也退出，残留留待下次用户正常启动时再检查。
                }

                _log?.WriteLog("WD.RECOVER " + _context + " launcher=provided 看门狗：已拉起恢复实例 " + RecoverSwitch, LogService.ErrorLevel.Warning);
                return true;
            }
            catch (Exception ex)
            {
                // 拉起失败不是灾难：残留还在盘上，用户下次打开程序时仍会检查。
                // 但必须留痕 —— 否则"看门狗明明装了却没清"就成了一条无从追查的悬案。
                _log?.WriteLog("WD.RECOVER_FAILED " + _context + " launcher=provided 看门狗：拉起恢复实例失败 " + RecoverSwitch
                         + " type=" + ex.GetType().Name + " hresult=0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture)
                         + "；残留将留待下次正常启动时清理", LogService.ErrorLevel.Warning);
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

        private const uint QueryAndWait = 0x1000 | 0x00100000; // QUERY_LIMITED_INFORMATION | SYNCHRONIZE
        private const int ErrorInvalidParameter = 87;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
            out long kernel, out long user);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

        // 与启动方的 UTC 往返格式一致。两个值来自同一内核创建时间，不应容忍秒级偏差。
        private static bool TryReadStart(string text, out DateTime start)
        {
            return DateTime.TryParseExact(text, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out start)
                && start.Kind == DateTimeKind.Utc && start.Year >= 1601;
        }

        private static TargetState ProbeTarget(SafeProcessHandle process, string startTimeUtc, out string stage)
        {
            stage = "target-start";
            if (!TryReadStart(startTimeUtc, out DateTime start)) return TargetState.Unknown;
            stage = "process-times";
            if (!GetProcessTimes(process, out long created, out _, out _, out _)) return TargetState.Unknown;
            return created == start.ToFileTimeUtc() ? TargetState.Alive : TargetState.AlreadyGone;
        }

        private static TargetState WaitForTargetExit(Options options, out string stage)
        {
            stage = "lock-start";
            try
            {
                // 旧调用方可能未传 --start。只接受当前根同 PID 锁中的完整时间，
                // 不凭 PID 等待一个身份不明的活进程；PID 已消失时仍可按原规则检查旧锁。
                if (string.IsNullOrEmpty(options.StartTimeUtc))
                    options.StartTimeUtc = FindOwnedLock(options)?.ProcessStartTimeUtc;
                stage = "open-process";
                using (SafeProcessHandle process = OpenProcess(QueryAndWait, false, options.Pid))
                {
                    if (process.IsInvalid)
                    {
                        int error = Marshal.GetLastWin32Error();
                        stage += " win32=" + error;
                        return error == ErrorInvalidParameter ? TargetState.AlreadyGone : TargetState.Unknown;
                    }
                    TargetState state = ProbeTarget(process, options.StartTimeUtc, out stage);
                    if (state != TargetState.Alive) return state;

                    // 正常长任务不设超时；同一句柄上的 WAIT_OBJECT_0 才是确认退出。
                    stage = "wait";
                    return WaitForSingleObject(process, uint.MaxValue) == 0
                        ? TargetState.AlreadyGone : TargetState.Unknown;
                }
            }
            catch
            {
                return TargetState.Unknown;
            }
        }
        #endregion

        #region 锁文件读取
        private sealed class LockSnapshot
        {
            public string DataDirectory;
            public int Pid;
            public string ProcessStartTimeUtc;
        }

        // 常规启动按磁盘判据。监控期间可能切换模式；另一侧只有精确匹配进程身份才可接管。
        private static string PrimaryDirectory(Options options, out string other)
        {
            other = null;
            if (string.IsNullOrEmpty(options.LocalDataDirectory) || string.IsNullOrEmpty(options.PortableDataDirectory))
                return options.DataDirectory;

            bool portable = Directory.Exists(Path.GetDirectoryName(options.PortableDataDirectory));
            other = portable ? options.LocalDataDirectory : options.PortableDataDirectory;
            return portable ? options.PortableDataDirectory : options.LocalDataDirectory;
        }

        private static LockSnapshot FindOwnedLock(Options options)
        {
            string primary = PrimaryDirectory(options, out string other);
            return MatchLock(primary, options, false) ?? MatchLock(other, options, true);
        }

        private static LockSnapshot MatchLock(string directory, Options options, bool requireStart)
        {
            if (string.IsNullOrEmpty(directory) || !TryReadLock(Path.Combine(directory, "job.lock"), out LockSnapshot snapshot))
                return null;
            if (requireStart && (string.IsNullOrEmpty(snapshot.ProcessStartTimeUtc)
                || string.IsNullOrEmpty(options.StartTimeUtc))) return null;
            return IsOwnedByTarget(snapshot, options) ? snapshot : null;
        }

        private static bool IsOwnedByTarget(LockSnapshot snapshot, Options options)
        {
            if (snapshot == null || snapshot.Pid != options.Pid) return false;

            // 旧锁可用于当前根的退出判定，但不能为活进程的等待提供时间。
            if (!string.IsNullOrEmpty(options.StartTimeUtc) && !TryReadStart(options.StartTimeUtc, out _)) return false;
            if (string.IsNullOrEmpty(snapshot.ProcessStartTimeUtc)) return true;
            if (!TryReadStart(snapshot.ProcessStartTimeUtc, out DateTime lockStart)) return false;
            return string.IsNullOrEmpty(options.StartTimeUtc)
                || (TryReadStart(options.StartTimeUtc, out DateTime targetStart) && lockStart == targetStart);
        }

        private static bool TryReadLock(string lockPath, out LockSnapshot snapshot)
        {
            snapshot = null;
            try
            {
                if (!File.Exists(lockPath)) return false;

                string[] lines = File.ReadAllLines(lockPath, _utf8NoBom);
                if (lines == null || lines.Length <= LockPidLine) return false;

                string jobId = (lines[LockJobIdLine] ?? string.Empty).Trim();
                int pid;
                if (jobId.Length == 0 || !int.TryParse((lines[LockPidLine] ?? string.Empty).Trim(),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return false;

                snapshot = new LockSnapshot
                {
                    DataDirectory = Path.GetDirectoryName(lockPath),
                    Pid = pid,
                    // 第四行是进程启动时间，第三行是任务时间。
                    ProcessStartTimeUtc = lines.Length > 3 ? (lines[3] ?? string.Empty).Trim() : string.Empty
                };
                return true;
            }
            catch
            {
                // 读取失败不代表拥有该锁，留待下次正常启动复核。
                return false;
            }
        }
        #endregion

        #region 命令行解析
        /// <summary>产品传给看门狗的命令行选项。</summary>
        private sealed class Options
        {
            /// <summary>被监视的主进程 PID。</summary>
            public int Pid;

            /// <summary>主进程的启动时间（UTC ISO-8601），用于识破 PID 重用。可能为空。</summary>
            public string StartTimeUtc;

            /// <summary>产品当前数据目录（兼容旧看门狗参数）。</summary>
            public string DataDirectory;

            /// <summary>普通模式与便携模式的两个稳定候选目录。</summary>
            public string LocalDataDirectory;
            public string PortableDataDirectory;

            /// <summary>恢复时要拉起的可执行文件（就是主程序自己）。</summary>
            public string LauncherPath;
        }

        /// <summary>
        /// 解析结果。返回值必须分三种，调用方也要分别处置 ——
        /// 合并成「成功/失败」会逼出一个错误的选择：要么给用户弹窗口，要么静默退出。
        /// </summary>
        private enum ParseResult
        {
            /// <summary>满足启动监视的必填参数要求，未验证调用来源。</summary>
            Ok,

            /// <summary>没有识别到 --pid（含在它之前遇到未知项）—— 视为人工启动。</summary>
            NotForMe,

            /// <summary>已见 --pid，但参数不全、PID 无效或此后遇到未知项。</summary>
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

            // 「见到了 --pid」用于区分参数异常与按人工启动处理的情形，
            // 不验证调用者身份。
            bool sawPidSwitch = false;

            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i];
                if (string.IsNullOrEmpty(name)) continue;

                // 取下一项作值；末尾 --start 缺值按空串，两个模式候选目录可省略。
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

                    case "--local-data":
                        parsed.LocalDataDirectory = value;
                        i++;
                        break;

                    case "--portable-data":
                        parsed.PortableDataDirectory = value;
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
                        // `NotForMe` 按人工启动处理 → `Main` 会调
                        // `RedirectToGui()` 尝试弹主窗口。`--pid` 是监视调用的标志，
                        // 并不能证明实际启动来源。
                        // 「见过 --pid 又出现不认识的开关」可能是产品侧多传了一个开关
                        // （将来新增开关、或参数拼错），不能简单当作用户双击。
                        //
                        // 那种情况下弹主窗口，正好发生在用户任务进行中 —— 正是
                        // `Incomplete` 分支的注释明令禁止的事（「绝不能弹界面：
                        // 那是在用户任务进行中凭空冒出一个主窗口」）。
                        //
                        // 因此已见 --pid 时按参数有误处理，安静退场；
                        // 启动中继的结果不能证明子进程参数解析是否成功。
                        return sawPidSwitch ? ParseResult.Incomplete : ParseResult.NotForMe;
                }
            }

            // 没有 --pid：按人工启动处理，走重定向。
            if (!sawPidSwitch) return ParseResult.NotForMe;

            // 见过 --pid，但必填参数不合要求。**这时绝不能弹图形界面** ——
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
        /// 人工启动时，为重定向查找同目录的主程序入口。
        ///
        /// 这个 exe 本来就不该被用户直接运行。但它确实躺在程序目录里，
        /// 而资源管理器里所有 exe 长得一样 —— 用户点错是必然会发生的事。
        /// 点错之后"什么都没有发生"是最差的反馈：用户会以为程序坏了、或者以为
        /// 自己点错了地方却不敢确定。所以宁可替他打开正常界面。
        ///
        /// 查找顺序：
        /// 先看 <paramref name="assemblyName"/> 加 .exe 的文件名，未命中再查内部名。
        ///
        /// 与产品侧的 <c>ExecutableLocator</c> 类似，回退时读取版本资源的
        /// <c>InternalName</c>，去掉末尾 .exe 后忽略大小写匹配。
        /// 这里保留独立实现，以免引入产品侧的路径选择逻辑，
        /// 让看门狗在「产品已经不正常」时仍能尝试重定向。
        /// </summary>
        /// <param name="directory">搜索目录。</param>
        /// <param name="assemblyName">目标程序集名，不含扩展名。</param>
        /// <returns>找到时返回命中路径，否则 null。</returns>
        private static string FindByAssemblyName(string directory, string assemblyName)
        {
            try
            {
                if (!Directory.Exists(directory)) return null;

                // 精确名优先：命中时不枚举目录、不读版本资源。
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
        /// 读 exe 版本资源的 <c>InternalName</c>，去掉末尾 <c>.exe</c>。
        ///
        /// 实测：<c>InternalName = AssemblyName + ".exe"</c>，而三个 exe 的
        /// <c>ProductName</c> 都是 <c>Auto7z_WPF</c> —— 所以回退时用 InternalName 区分。
        /// 用 <c>FileVersionInfo</c> 而非 <c>Assembly.LoadFrom</c>：
        /// 避免为查询版本信息而将目标程序集加载进本进程。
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
                // 各入口先按文件名查找，未命中再按内部名尝试定位改名文件。
                string target = FindByAssemblyName(directory, GuiAssemblyName)
                              ?? FindByAssemblyName(directory, ConsoleAssemblyName);

                // 同目录未找到主程序或查询失败，没有可用的目标。
                // 此时无声退场 —— 没有可重定向的目标，弹一个错误框反而是打扰。
                if (target == null) return;

                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true,
                    WorkingDirectory = directory
                })?.Dispose();
            }
            catch
            {
                // 重定向失败也只能放过：本进程没有用户可见的输出通道，
                // 弹框需要额外的窗体依赖，不值得为一次"用户点错了"引入。
            }
        }
        #endregion

        #region 日志
        // 参数只用于从本程序的两个数据目录中选根，不能授权任意日志位置。
        // 固定已存在的目录直到快照绑定完成；失败时不沿用旧根，也不阻止监视或恢复。
        private static void BindDataDirectory(string directory)
        {
            _log = null;
            try
            {
                string portable = Path.Combine(AppPaths.GetPortableRootDirectory(), AppPaths.DataFolderName);
                string local = Path.Combine(AppPaths.GetLocalRootDirectory(), AppPaths.DataFolderName);
                bool isPortable = string.Equals(directory, portable, StringComparison.OrdinalIgnoreCase);
                if (!isPortable && !string.Equals(directory, local, StringComparison.OrdinalIgnoreCase)) return;
                using (DataFileGuard.PinExistingDirectory(directory))
                {
                    AppPaths.IsPortable = isPortable;
                    LogService.ResetLogFiles();
                    _log = new LogService();
                }
            }
            catch { /* 日志不可用不改变锁归属、进程等待或恢复判据。 */ }
        }

        // 仅接受规范值，绝不回显任意环境变量、命令行文本或任务内容。
        // 进入这里证实参数已解析，不等于已核实目标，更不等于恢复成功。
        private static void RecordStart(Options options)
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable(TraceVariable);
                string trace = raw != null && raw.Length == 32 && Guid.TryParseExact(raw, "N", out Guid id)
                    ? id.ToString("N") : "none";
                string utc = TryReadStart(options.StartTimeUtc, out DateTime start)
                    ? start.ToString("o", CultureInfo.InvariantCulture) : "unknown";
                _context = "trace=" + trace + " targetPid=" + options.Pid + " targetUtc=" + utc;
                using (Process self = Process.GetCurrentProcess())
                {
                    string created = "unknown";
                    try { created = self.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture); }
                    catch { /* 无法查询创建时间不应抹掉启动事实。 */ }
                    _log?.WriteLog("WD.START " + _context + " watchdogPid=" + self.Id + " watchdogUtc=" + created, LogService.ErrorLevel.Info);
                }
            }
            catch { /* 自证失败不阻止核实和等待。 */ }
        }

        // 只认当前模式目录中产品写出的扁平字符串对象。不在已撤销的便携根建目录，
        // 不根据旧备份或路径里的文本猜状态；状态只作诊断，不改变锁判据。
        private static string ReadJobStateForLog(string directory)
        {
            try
            {
                string path = Path.Combine(directory, "TaskState.json");
                if (!File.Exists(path)) return null;
                string content;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (file.Length > 65536) return null;
                    using (var reader = new StreamReader(file, _utf8NoBom)) content = reader.ReadToEnd();
                }

                // 匹配完整的顶层键值对，跳过字符串内的转义引号；不在任意子串中搜索 JobState。
                const string str = @"""(?:[^""\\\x00-\x1f]|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""";
                const string pair = @"(?<key>" + str + @")\s*:\s*(?<value>" + str + @")";
                var fields = Regex.Match(content, @"\A\s*\{\s*" + pair + @"(?:\s*,\s*" + pair + @")*\s*\}\s*\z",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                var keys = fields.Groups["key"].Captures;
                string state = null;
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i].Value != "\"JobState\"") continue;
                    if (state != null) return null; // 重复键不作收尾或异常的证据。
                    string value = fields.Groups["value"].Captures[i].Value;
                    state = value.Substring(1, value.Length - 2); // 只去掉两端引号，空串与缺键不同。
                }
                return state;
            }
            catch { return null; } // 读取失败不证明任务已收尾或未完成。
        }

        private static void RecordMissingLock(Options options)
        {
            try
            {
                string directory = PrimaryDirectory(options, out _);
                string state = ReadJobStateForLog(directory);

                // 其它实例持锁、目录占位或无法确认缺失时，不能声称「没有锁」。
                try { File.GetAttributes(Path.Combine(directory, "job.lock")); return; }
                catch (FileNotFoundException) { /* 仅此异常确认 job.lock 不存在，继续记录无锁退出。 */ }
                BindDataDirectory(directory);
                if (state == "active" || state == "cleaning")
                    _log?.WriteLog("WD.NO_LOCK " + _context + " state=" + state
                        + " lock=absent 看门狗已确认主进程退出，任务尚未收尾却缺少 job.lock，不启动恢复", LogService.ErrorLevel.Warning);
                else if (state == "done" || state == string.Empty)
                    _log?.WriteLog("WD.EXIT reason=normal " + _context + " state=" + (state == "done" ? "done" : "empty")
                        + " lock=absent 看门狗确认主进程已正常结束，无待恢复的任务残留", LogService.ErrorLevel.Info);
                else
                    _log?.WriteLog("WD.EXIT reason=state-unverified " + _context
                        + " state=unknown lock=absent 看门狗已确认主进程退出，任务状态不可核实，不启动恢复", LogService.ErrorLevel.Info);
            }
            catch { /* 未确认缺锁，不报告无锁退出。 */ }
        }
        #endregion
    }
}
#endif
