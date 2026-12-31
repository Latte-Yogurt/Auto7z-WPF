using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 通过中继尝试启动外部看门狗进程（<c>Auto7zWatchdog.exe</c>）。
    ///
    /// ## 它补的是哪一段
    ///
    /// 崩溃恢复（<see cref="TaskStateService.CleanupStaleTask"/>）只在**下次启动**时跑。
    /// 用户压了 100 GB、进程被任务管理器结束、然后再也没打开过程序 ——
    /// 那些分卷残片就永远躺在盘上。看门狗补的就是「崩溃之后没人再启动程序」这一段：
    /// 确认主进程退出且命中归属锁时，它尝试拉起主程序执行启动恢复。
    ///
    /// ## 为什么是独立进程而不是进程内线程
    ///
    /// 进程内的任何东西（线程、定时器、Dispatcher 回调）都随进程一起消失。
    /// 上一版曾经用一个 10 分钟的 <c>DispatcherTimer</c> 当兜底，它看起来像看门狗，
    /// 但 <c>TerminateProcess</c> 面前它一行都跑不到。要观察到「进程死了」，
    /// 观察者必须在**另一个进程**里。
    ///
    /// ## 为什么不在进程内留一份「互相检查」的复活逻辑
    ///
    /// 主流程只按一个方向启动看门狗，看门狗只按一个方向拉起恢复实例，
    /// 恢复实例**不启动任何看门狗**。环路在这里断开，见
    /// <see cref="Start"/> 与 <see cref="IsSuppressed"/> 的说明。
    /// </summary>
    public static class WatchdogLauncher
    {
        /// <summary>
        /// 看门狗的定位键，与产品同目录。
        /// 值为看门狗的<b>程序集名</b>（不含扩展名）。
        ///
        /// 刻意<b>不是</b>文件名：文件名是约定，用户改名就失效
        /// （<c>Auto7zWatchdog (1).exe</c>、杀软改名、绿色版解压工具改名）。
        /// 先查约定文件名，未命中时按版本资源的内部名匹配，不读取 CLR 程序集清单。
        ///
        /// 实测：<c>InternalName = AssemblyName + ".exe"</c>，而三个 exe 的
        /// <c>ProductName</c> 都是 <c>Auto7z_WPF</c> —— 所以回退时用 InternalName 区分。
        /// </summary>
        private const string WatchdogAssemblyName = "Auto7zWatchdog";

        /// <summary>
        /// 「本进程不要启动看门狗」的变量。
        ///
        /// 与看门狗侧的常量同名同义：
        ///   · 看门狗拉起恢复实例时设置它；
        ///   · <see cref="Start"/> 在变量非空且不为 0 或读取异常时放弃启动。
        ///
        /// 恢复实例在 Application_Startup 中先于启动点返回；这个变量是额外保障，
        /// 也供测试独立关闭看门狗。
        /// </summary>
        public const string SuppressVariable = "AUTO7Z_NO_WATCHDOG";

        /// <summary>
        /// 本进程是否已占用看门狗的启动名额（包括启动中或中继超时、结果未知）。
        ///
        /// **按进程占位。** 看门狗在确认目标退出后检查任务锁是否匹配，
        /// 与具体是哪个任务无关，所以一个就够；每跑一个任务就再起一个，
        /// 只会让后来的那些在主进程退出后逐个空转一遍。
        /// </summary>
        private static bool _started;
        private static bool _retryPending;

        private static readonly object _syncRoot = new object();

        /// <summary>
        /// 主程序启动时调用，早于任何任务。看门狗等本进程退出后才检查任务锁。
        /// 启动失败不终止主流程；可能短暂等待中继，下次正常启动仍会检查残留。
        /// </summary>
        public static void Start()
        {
            StartCore(false);
        }

        /// <summary>首次 TryLaunch 返回 false 时可补试一次；抑制、缺件和中继等待超时不触发补试。</summary>
        internal static void RetryIfNeeded()
        {
            lock (_syncRoot)
            {
                if (!_retryPending) return;
                _retryPending = false;
            }
            StartCore(true);
        }

        private static void StartCore(bool retry)
        {
            try
            {
                if (IsSuppressed())
                {
                    // 尝试按 Info 记录（受常规日志级别过滤）：排查「为什么没看到看门狗」时，
                    // 这条能直接区分「被抑制」与「启动失败」。
                    Log("看门狗已由环境变量 " + SuppressVariable + " 抑制，本进程不启动看门狗",
                        LogService.ErrorLevel.Info);
                    return;
                }

                string watchdogPath = GetWatchdogPath();
                if (watchdogPath == null)
                {
                    // 部署缺件（用户只拷了主程序）。降级运行是安全的：
                    // 下次启动仍会检查崩溃残留，只是少了「自动再启动」这一层。
                    //
                    // **只写日志，不打扰用户。** 早先这里会记一个状态、让调用方弹
                    // MessageWindow 提醒；实测那个提示会在**每次任务开始前**弹出，
                    // 而看门狗缺失只是少了一层兜底（下次启动仍会检查残留）——
                    // 为它打断用户很恼火，也容易让人误以为任务出了问题。
                    // 静默降级才最不影响使用体验：日志级别允许时可查问题日志。
                    //
                    // 尝试按 Warning 记录两条：
                    //   · 第一条是给排查者看的技术细节（哪个程序集名、该在哪找）；
                    //   · 第二条取 Warn_WatchdogMissing 语言键，说的是「用户能看懂的后果」
                    //     —— 这个键留在三语词典里就是为这条日志准备的，不取用它就成了死键。
                    Log("WD.MISSING 未找到程序集名为 " + WatchdogAssemblyName + " 的看门狗（应与主程序同目录），"
                        + "本次不启动看门狗；崩溃残留仍会在下次启动时清理",
                        LogService.ErrorLevel.Warning);

                    Log(EnumText.GetResourceText(
                            "Warn_WatchdogMissing",
                            "未找到崩溃保护组件（看门狗），程序被强制结束时残留的压缩残片不会自动清理，"
                            + "需要下次启动本程序时才会清理。请确认程序目录完整（应包含 Auto7zWatchdog.exe）。"),
                        LogService.ErrorLevel.Warning);
                    return;
                }

                lock (_syncRoot)
                {
                    if (_started) return;
                    _started = true;
                }

                if (!TryLaunch(watchdogPath))
                {
                    lock (_syncRoot)
                    {
                        _started = false;
                        _retryPending = !retry;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("WD.FAILED 启动看门狗失败：" + FailureDetail(ex) + "；崩溃残留将留待下次启动清理",
                    LogService.ErrorLevel.Warning);
            }
        }

        /// <summary>本进程是否被要求不启动看门狗（见 <see cref="SuppressVariable"/>）。</summary>
        public static bool IsSuppressed()
        {
            try
            {
                string value = Environment.GetEnvironmentVariable(SuppressVariable);
                return !string.IsNullOrEmpty(value) && value != "0";
            }
            catch
            {
                // 读不到变量按「未抑制」处理会让恢复实例也可能起看门狗 —— 那更糟。
                // 但读不到通常意味着环境已经完全不可用，此时任何选择都不会有实际差别；
                // 选保守的一侧：当作被抑制，宁可不启动。
                return true;
            }
        }

        // 中继与监视进程各自提供启动证据。取元数据失败也不能让中继被误判为启动失败。
        private static void RecordRelay(Process relay, string trace, int pid, string started)
        {
            try
            {
                string message = string.Format(CultureInfo.InvariantCulture,
                    "WD.RELAY trace={0} targetPid={1} targetUtc={2} relayPid={3} entry={4}",
                    trace, pid, string.IsNullOrEmpty(started) ? "unknown" : started,
                    relay.Id, Assembly.GetEntryAssembly().GetName().Name);
                new LogService().WriteLog(message, LogService.ErrorLevel.Info);
            }
            catch { /* 日志失败不影响监视。 */ }
        }

        private static string FailureDetail(Exception error)
        {
            return "type=" + error.GetType().Name + " hresult=0x" + error.HResult.ToString("X8", CultureInfo.InvariantCulture);
        }

        private static bool TryLaunch(string watchdogPath)
        {
            string trace = "none";
            try
            {
                // 关掉 Process 句柄不会解除父子关系。只让短命中继创建看门狗，
                // 中继退出后 Windows 仍记录它的 PID，但主进程的存活子树中已没有看门狗。
                // 不指定第三方父进程，也绝不在中继失败时改回直接启动。
                const string command = "/d /e:on /v:on /c start \"\" /b \"!AUTO7Z_WATCHDOG_PATH!\" !AUTO7Z_WATCHDOG_ARGS!";
                string arguments = BuildArguments(out int pid, out string started);
                // cmd 有 8191 字符上限；给固定命令留足空间，宁可报错也不转发截断的路径。
                if (command.Length + watchdogPath.Length + arguments.Length > 8191)
                    throw new PathTooLongException("看门狗启动命令过长");

                var startInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    Arguments = command,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(watchdogPath)
                };
                // /d 禁止 AutoRun；命令本身固定，路径和参数只在元字符解析后延迟展开一次，
                // 保留文件名中的 %、!、^、& 等。仅修改中继的环境，不改主进程环境。
                startInfo.EnvironmentVariables["AUTO7Z_WATCHDOG_PATH"] = watchdogPath;
                startInfo.EnvironmentVariables["AUTO7Z_WATCHDOG_ARGS"] = arguments;
                // 每次尝试独立关联，既不改变六参契约，也不让旧看门狗因未知开关而静默退出。
                trace = Guid.NewGuid().ToString("N");
                startInfo.EnvironmentVariables["AUTO7Z_WATCHDOG_TRACE"] = trace;
                using (Process relay = Process.Start(startInfo))
                {
                    if (relay == null) throw new InvalidOperationException("未能创建看门狗启动中继");
                    RecordRelay(relay, trace, pid, started);
                    // /b 不开新窗口；start 不等待看门狗。只短暂等待中继，超时不能判定
                    // 是否已经创建成功，不能补起第二个看门狗，更不能强杀中继。
                    if (!relay.WaitForExit(1500))
                        Log("WD.TIMEOUT trace=" + trace + " 看门狗启动中继未及时退出，启动结果未知，不重复启动", LogService.ErrorLevel.Warning);
                    else if (relay.ExitCode != 0)
                    {
                        Log("WD.FAILED trace=" + trace + " 看门狗启动中继退出码：" + relay.ExitCode
                            + "；崩溃残留将留待下次启动清理", LogService.ErrorLevel.Warning);
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Log("WD.FAILED trace=" + trace + " 看门狗进程启动失败：" + FailureDetail(ex)
                    + "；崩溃残留将留待下次启动清理",
                    LogService.ErrorLevel.Warning);
                return false;
            }
        }

        /// <summary>
        /// 组装看门狗参数。
        ///
        /// 向看门狗提供六项参数：
        ///   · <c>--pid</c>      我自己是谁
        ///   · <c>--start</c>    我这个 PID 是什么时候起来的（识破 PID 重用）
        ///   · <c>--data</c>     启动时的数据目录（含改道），作为初始日志根
        ///   · <c>--local-data</c> 与 <c>--portable-data</c> 普通与便携模式的候选目录
        ///   · <c>--launcher</c> 崩溃后拉起哪个 exe（就是我自己，不能靠猜）
        ///
        /// 「当前任务」不在其中：看门狗不需要知道是哪个任务。
        /// 确认监视目标已退出且命中归属锁后，看门狗才尝试拉起恢复实例。
        ///
        /// 路径可能含空格，字符串参数仅外包双引号，空值也保留一对引号 ——
        /// 不用 <c>ProcessStartInfo.ArgumentList</c>（.NET Framework 4.7.2 没有它）。
        /// </summary>
        private static string BuildArguments(out int pid, out string started)
        {
            using (var current = Process.GetCurrentProcess()) pid = current.Id;
            started = GetCurrentProcessStartTimeUtc();

            // 启动后仍可切换便携模式。保留 --data，并让同一个看门狗知道两种位置。
            string currentData = AppPaths.DataDirectory;
            string localData = Path.Combine(AppPaths.GetLocalRootDirectory(), AppPaths.DataFolderName);
            string portableData = Path.Combine(AppPaths.GetPortableRootDirectory(), AppPaths.DataFolderName);

            return "--pid " + pid.ToString(CultureInfo.InvariantCulture)
                   + " --start " + Quote(started)
                   + " --data " + Quote(currentData)
                   + " --local-data " + Quote(localData)
                   + " --portable-data " + Quote(portableData)
                   + " --launcher " + Quote(CurrentExecutablePath());
        }

        /// <summary>
        /// 当前进程的启动时间（UTC ISO-8601，"o" 格式）。
        ///
        /// 与 job.lock 第 4 行用同一个格式与同一个来源，看门狗两侧才能按同一条判据比对。
        /// 取不到时保留旧参数形态，由看门狗尝试从同一任务锁补齐；无法核实则不等待。
        /// </summary>
        private static string GetCurrentProcessStartTimeUtc()
        {
            try
            {
                using (var current = Process.GetCurrentProcess())
                {
                    return current.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 崩溃后要拉起的可执行文件：**主程序自己**。
        ///
        /// 不能用 <c>Path.Combine(程序目录, "Auto7z.exe")</c>：两个入口是同源编译的两个 exe
        /// （<c>Auto7z.exe</c> 与 <c>Auto7zGUI.exe</c>），写死文件名会让 GUI 版的用户
        /// 崩溃后被拉起一个命令行版本 —— 那看起来就是「程序自己变了」。
        /// 取当前进程的实际路径，两个入口都正确。
        /// </summary>
        private static string CurrentExecutablePath()
        {
            try
            {
                string path = Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrEmpty(path)) return path;
            }
            catch
            {
                // 单文件发布/影子复制时取不到，退回进程模块路径。
            }

            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    return current.MainModule.FileName;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 在程序目录里查找看门狗，未找到或查询失败返回 null。
        /// 优先约定文件名，未命中时由 <see cref="ExecutableLocator"/> 查版本资源内部名。
        ///
        /// 改名与缺件的处理不同：
        ///   · 改名后若仍能定位，继续尝试启动；
        ///   · 返回 null 时，启动方尝试记两条 Warning 并降级运行。
        /// </summary>
        private static string GetWatchdogPath()
        {
            try
            {
                string directory = AppPaths.GetProgramDirectory();
                if (string.IsNullOrEmpty(directory)) return null;

                return ExecutableLocator.Find(directory, WatchdogAssemblyName);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 给命令行参数加引号。空的也加一对（<c>""</c>）：
        /// 不写的话看门狗那边会把这个开关**后面那个开关的名字**当成它的值。
        /// </summary>
        private static string Quote(string value)
        {
            return "\"" + (value ?? string.Empty) + "\"";
        }

        private static void Log(string message, LogService.ErrorLevel level)
        {
            try
            {
                new LogService().WriteLog(message, level);
            }
            catch
            {
                // 日志失败不影响主流程。
            }
        }
    }
}
