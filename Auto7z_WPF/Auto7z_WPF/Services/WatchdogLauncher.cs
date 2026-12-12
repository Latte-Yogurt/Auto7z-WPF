using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 启动并托管外部看门狗进程（<c>Auto7zWatchdog.exe</c>）。
    ///
    /// ## 它补的是哪一段
    ///
    /// 崩溃恢复（<see cref="TaskStateService.CleanupStaleTask"/>）只在**下次启动**时跑。
    /// 用户压了 100 GB、进程被任务管理器结束、然后再也没打开过程序 ——
    /// 那些分卷残片就永远躺在盘上。看门狗补的就是「崩溃之后没人再启动程序」这一段：
    /// 主进程横死时，它把主程序再拉起来一次，让启动恢复照常发生。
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
        /// <summary>看门狗的可执行文件名，与产品同目录。</summary>
        /// <summary>
        /// 看门狗的<b>程序集名</b>（不含扩展名），与产品同目录。
        ///
        /// 刻意<b>不是</b>文件名：文件名是约定，用户改名就失效
        /// （<c>Auto7zWatchdog (1).exe</c>、杀软改名、绿色版解压工具改名）。
        /// 程序集名由 <c>&lt;AssemblyName&gt;</c> 在编译期钉死在 PE 头里，改名改不掉。
        ///
        /// 实测：<c>InternalName = AssemblyName + ".exe"</c>，而三个 exe 的
        /// <c>ProductName</c> 都是 <c>Auto7z_WPF</c> —— 所以只能靠 InternalName 区分。
        /// </summary>
        private const string WatchdogAssemblyName = "Auto7zWatchdog";

        /// <summary>
        /// 「本进程不要启动看门狗」的变量。
        ///
        /// 三道防线里最外面的一道，与看门狗侧的常量同名同义：
        ///   · 看门狗拉起恢复实例时设置它；
        ///   · <see cref="Start"/> 见到它就整体放弃。
        ///
        /// 真正起作用的其实是「只在建锁成功之后才启动看门狗」这条结构约束 ——
        /// 恢复实例压根走不到 <c>MarkTaskStarted</c>。但那条约束依赖调用点不变；
        /// 将来有人把启动挪到 Application_Startup，第一条就断了，这一条还能挡住
        /// 无限进程链。**安全边界上多一道只花一行代码，漏一道就是一串进程。**
        ///
        /// 同一个变量还有第三种用法：测试需要确定性地观察「没有看门狗时」的行为，
        /// 也把它设上。一个变量一个含义 —— 「本进程不起看门狗」，不再分叉。
        /// </summary>
        public const string SuppressVariable = "AUTO7Z_NO_WATCHDOG";

        /// <summary>
        /// 本进程是否已经启动过一个看门狗。
        ///
        /// **一个进程最多一个。** 看门狗的判据是「监视的 PID 死了且盘上还留着锁」，
        /// 与具体是哪个任务无关，所以一个就够；每跑一个任务就再起一个，
        /// 只会让后来的那些在主进程退出后逐个空转一遍。
        /// </summary>
        private static bool _started;

        private static readonly object _syncRoot = new object();

        /// <summary>
        /// 启动看门狗监视本进程。**必须在 <c>MarkTaskStarted</c> 建锁成功之后调用。**
        ///
        /// 放在那里而不是启动路径上，是整套机制能够终止的**唯一原因**：
        /// 只有真正开始干活、且已经在磁盘上留下锁的进程才需要被监视。
        /// 恢复实例（<c>-recover</c>）跑完清理就退出，它从不建锁、从不起看门狗 ——
        /// 于是「主程序 → 看门狗 → 主程序 → 看门狗」这条链在恢复实例处终止。
        ///
        /// 任何一步失败都只记日志、绝不抛：看门狗是兜底，不是主流程的一部分。
        /// 起不来看门狗时程序行为与今天完全一致（下次启动照常清理）。
        /// </summary>
        public static void Start()
        {
            try
            {
                if (IsSuppressed())
                {
                    // 恢复实例走这里。留一条 Info：排查「为什么没看到看门狗」时，
                    // 这条能直接区分「被抑制」与「启动失败」。
                    Log("看门狗已由环境变量 " + SuppressVariable + " 抑制，本进程不启动看门狗",
                        LogService.ErrorLevel.Info);
                    return;
                }

                string watchdogPath = GetWatchdogPath();
                if (watchdogPath == null)
                {
                    // 部署缺件（用户只拷了主程序）。降级运行是安全的：
                    // 崩溃残留仍会在下次启动时被清理，只是少了「自动再启动」这一层。
                    //
                    // **只写日志，不打扰用户。** 早先这里会记一个状态、让调用方弹
                    // MessageWindow 提醒；实测那个提示会在**每次任务开始前**弹出，
                    // 而看门狗缺失只是少了一层兜底（残留仍会在下次启动时清理）——
                    // 为它打断用户很恼火，也容易让人误以为任务出了问题。
                    // 静默降级才最不影响使用体验：需要排查的人去查问题日志即可。
                    //
                    // 写两条：
                    //   · 第一条是给排查者看的技术细节（哪个程序集名、该在哪找）；
                    //   · 第二条取 Warn_WatchdogMissing 语言键，说的是「用户能看懂的后果」
                    //     —— 这个键留在三语词典里就是为这条日志准备的，不取用它就成了死键。
                    Log("未找到程序集名为 " + WatchdogAssemblyName + " 的看门狗（应与主程序同目录），"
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
                if (!TryLaunch(watchdogPath))
                {
                    // 允许下一次任务再试：一次资源紧张导致的启动失败不该永久关闭保护。
                    lock (_syncRoot) { _started = false; }
                }
            }
            catch (Exception ex)
            {
                Log("启动看门狗失败：" + ex.Message + "；崩溃残留将留待下次启动清理",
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

        private static bool TryLaunch(string watchdogPath)
        {
            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = watchdogPath,
                    Arguments = BuildArguments(),
                    UseShellExecute = false,

                    // 看门狗是 WinExe，本来就没有控制台；这里显式写上是为了
                    // 「将来若把它改成 Console 子系统」时不会突然冒出一个黑窗口。
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(watchdogPath)
                };

                using (Process watchdog = Process.Start(startInfo))
                {
                    // **立刻放手，不等它。** 等待会把任务线程拖在这里，
                    // 而且看门狗的运行时长本来就等于主进程剩余的全部生命周期。
                    // 句柄关掉不影响它继续运行 —— 它已经是独立进程了。
                    if (watchdog == null) return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Log("看门狗进程启动失败（" + watchdogPath + "）：" + ex.Message
                    + "；崩溃残留将留待下次启动清理",
                    LogService.ErrorLevel.Warning);
                return false;
            }
        }

        /// <summary>
        /// 组装看门狗参数。
        ///
        /// 全部是「看门狗自己算不出来、只能由被监视方提供」的事实：
        ///   · <c>--pid</c>      我自己是谁
        ///   · <c>--start</c>    我这个 PID 是什么时候起来的（识破 PID 重用）
        ///   · <c>--data</c>     数据目录在哪（job.lock 与日志都在它下面；
        ///                       测试的改道变量也一并生效，不需要额外传参）
        ///   · <c>--launcher</c> 崩溃后拉起哪个 exe（就是我自己，不能靠猜）
        ///
        /// 「当前任务」不在其中：看门狗不需要知道是哪个任务。
        /// 它的判据只有一条 —— 我监视的 PID 死了，而盘上还留着锁。
        ///
        /// 路径可能含空格，所以一律加引号并转义内部的引号自己 ——
        /// 不用 <c>ProcessStartInfo.ArgumentList</c>（.NET Framework 4.7.2 没有它）。
        /// </summary>
        private static string BuildArguments()
        {
            int pid = Process.GetCurrentProcess().Id;

            return "--pid " + pid.ToString(CultureInfo.InvariantCulture)
                   + " --start " + Quote(GetCurrentProcessStartTimeUtc())
                   + " --data " + Quote(AppPaths.DataDirectory)
                   + " --launcher " + Quote(CurrentExecutablePath());
        }

        /// <summary>
        /// 当前进程的启动时间（UTC ISO-8601，"o" 格式）。
        ///
        /// 与 job.lock 第 4 行用同一个格式与同一个来源，看门狗两侧才能按同一条判据比对。
        /// 取不到时返回空串：那时看门狗退回「只比 PID」，
        /// 比因为一句诊断信息缺失就完全不起看门狗要好。
        /// </summary>
        private static string GetCurrentProcessStartTimeUtc()
        {
            try
            {
                return Process.GetCurrentProcess().StartTime
                    .ToUniversalTime()
                    .ToString("o", CultureInfo.InvariantCulture);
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

        /// <summary>看门狗的完整路径；同目录下没有这个文件时返回 null。</summary>
        /// <summary>
        /// 看门狗的完整路径；按<b>程序集名</b>在程序目录里找，找不到返回 null。
        ///
        /// 找不到有两种原因，处置相同（都不启动、日志各写一条）：
        ///   · 看门狗被改名 → <see cref="ExecutableLocator"/> 读 PE 头能找到它；
        ///   · 看门狗真的不在（只拷了主程序、被杀软隔离）→ 找不到，降级运行。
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
