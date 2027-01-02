using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    // 只标记本程序创建的任务异常，保留原对象及其业务日志。显示时重新查当前词典，
    // 自有模板只有无参数和单路径两类；路径统一缩短，不从异常正文反查原因或提取参数。
    internal static class TaskErrors
    {
        private static readonly object DisplayKey = new object();

        internal static T Mark<T>(T error, string resourceKey) where T : Exception
        {
            error.Data[DisplayKey] = resourceKey;
            return error;
        }

        internal static string GetDisplayText(Exception error)
        {
            if (error is PathTooLongException) return FileSystemHelper.PathTooLongMessage;
            return error?.Data[DisplayKey] is string key ? EnumText.GetErrorText(key, null, "[path]") : null;
        }

        internal static string Diagnostic(Exception error) => $"{error.GetType().Name} (0x{error.HResult:X8})";
    }

    /// <summary>
    /// 7z.exe 的唯一调用入口，负责命令行拼装、进程驱动与输出收集。
    /// 组件就绪与恢复校验独立于任务登记；创建任务输出目录必须先通过登记流程。
    /// </summary>
    public class SevenZipService
    {
        #region 常量与进程跟踪
        // 用轮询而非阻塞等待，才能边等边响应取消与超时；杀进程后再给若干次轮询的宽限。
        private const int PollIntervalMs = 100;

        private const int KillGraceIterations = 50;

        // 关闭程序时等待 7z 真正退出的总预算。取 3 秒：正常被 Kill 的进程
        // 通常几十毫秒内就没了，3 秒足够覆盖杀毒/句柄回收造成的迟滞；
        // 再长就会让「关窗口」这个动作明显卡顿，那是更严重的体验问题。
        private const int KillWaitBudgetMs = 3000;

        // 单次命令收尾时首次等待 7z 退出的预算。
        // 必要时请求终止，再按 KillWaitBudgetMs 等待确认。
        private const int ExitWaitBudgetMs = 1500;

        private const int OutputDrainTimeoutMs = 2000;

        // ProcessorCount 至少按 1 算，否则 -mmt0 会被 7-Zip 解释成自动。
        private static readonly int _processorCount = Math.Max(1, Environment.ProcessorCount);

        // -bsp1 让进度走 stdout 而不是原地重绘，解析才有稳定输入；-sccUTF-8 固定字符集，避免中文路径乱码。
        private const string CommonSwitches = "-bsp1 -sccUTF-8";

        /// <summary>
        /// 7-Zip 写分卷时的中间文件后缀：正在写的那一卷叫 <c>x.7z.001.tmp</c>。
        ///
        /// 实测（7-Zip ZS 26.05，<c>-v</c>）：写满一个卷就改名成正式名，
        /// 再开下一个 <c>.tmp</c>。所以运行中的目录里同时存在
        /// 「若干正式卷 + 一个 0 字节的 .tmp」；进程被强杀时那个 .tmp 会留下。
        /// </summary>
        private const string TempVolumeSuffix = ".tmp";

        public static bool SupportsEncryption(ArchiveFormat format)
        {
            return format != ArchiveFormat.Tar;
        }

        #endregion
        #region 进程与资源跟踪
        // 跟踪表让应用能在退出时清理子进程，否则 7z 会变成孤儿进程继续写归档。
        private static readonly List<Process> _runningProcesses = new List<Process>();
        private static readonly object _runningProcessesLock = new object();

        public void KillRunningProcesses()
        {
            KillAllRunningProcesses();
        }

        /// <summary>
        /// 终止所有仍在运行的 7z 进程，并**等待**它们真正退出。
        ///
        /// 审查报告 P1-3：原先这里只发 Kill 请求就立刻清空跟踪表。Kill() 是
        /// 「请求终止」，不等于进程已经没了 —— 程序随后退出时，短时间窗口内
        /// 仍可能有 7z.exe 在写盘。那种孤儿进程会占到文件句柄，让半成品目录
        /// 删不掉，用户看到的是「关掉了程序但文件被占用」。
        ///
        /// 现在的做法：
        ///   1. 对每个跟踪的进程发 Kill；
        ///   2. 逐个 WaitForExit，总等待时间受 <see cref="KillWaitBudgetMs"/> 限制；
        ///   3. 仍未确认退出的记一条警告日志（含 PID），但不阻塞退出流程；
        ///   4. 无论是否确认退出都 Dispose，释放句柄。
        ///
        /// 不无限等待是有意的：这是程序关闭路径，卡死比留一个孤儿更糟。
        /// </summary>
        public static void KillAllRunningProcesses()
        {
            List<Process> snapshot;
            lock (_runningProcessesLock)
            {
                snapshot = new List<Process>(_runningProcesses);
                _runningProcesses.Clear();
            }

            if (snapshot.Count == 0) return;

            // 先保存身份并全部发请求，再按同一单调时钟预算等待。进程对象失效不能当成已退出。
            var ids = new int[snapshot.Count];
            var requests = new string[snapshot.Count];
            for (int i = 0; i < snapshot.Count; i++)
            {
                Process process = snapshot[i];
                if (process == null) continue;
                ids[i] = SafeGetProcessId(process);
                requests[i] = RequestTermination(process);
            }

            var killWatch = Stopwatch.StartNew();
            for (int i = 0; i < snapshot.Count; i++)
            {
                Process process = snapshot[i];
                if (process == null || requests[i] == "exited") continue;
                int remaining = (int)Math.Max(0L, KillWaitBudgetMs - killWatch.ElapsedMilliseconds);
                try
                {
                    if (!process.HasExited && !process.WaitForExit(remaining))
                        ReportUnconfirmedExit(ids[i], requests[i], "timeout");
                }
                catch
                {
                    ReportUnconfirmedExit(ids[i], requests[i], "observation-failed");
                }
            }

            // 释放句柄：不 Dispose 会让 Process 对象持有已退出进程的内核句柄，
            // 关闭路径上泄漏句柄没有意义。
            foreach (var p in snapshot)
            {
                try { p?.Dispose(); } catch { /* 释放失败无碍，进程即将随程序结束 */ }
            }
        }

        private static string RequestTermination(Process process)
        {
            try
            {
                if (process.HasExited) return "exited";
                process.Kill();
                return "requested";
            }
            catch { return "request-failed"; }
        }

        private static void ReportUnconfirmedExit(int pid, string request, string reason)
        {
            // 不带命令行或异常原文。后台尽力记录，日志占用不得拖住关闭流程。
            string message = $"[Auto7z] 7-Zip PID {pid}: exit unconfirmed; termination={request}; {reason}";
            try
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { new LogService().WriteLog(message, LogService.ErrorLevel.Warning); }
                    catch { /* 日志失败不影响退出。 */ }
                });
            }
            catch { /* 运行时已关闭线程池时不再阻塞等待。 */ }
        }

        private static bool ConfirmCommandExit(Process process, int pid, CommandResult result)
        {
            string request = "not-requested";
            try
            {
                if (process.HasExited || process.WaitForExit(ExitWaitBudgetMs)) return true;
                request = RequestTermination(process);
                if (request == "exited" || process.WaitForExit(KillWaitBudgetMs)) return true;

                ReportUnconfirmedExit(pid, request, "timeout");
                result.Error = new TimeoutException(EnumText.GetErrorText("Err_ProcessStillAlive",
                    "未能确认 7-Zip 进程已退出：PID {0}", pid));
            }
            catch (Exception ex)
            {
                ReportUnconfirmedExit(pid, request, "observation-failed");
                if (result.Error == null) result.Error = ex;
            }
            result.Succeeded = false;
            return false;
        }

        // 注册、注销可能与关闭时访问进程集合并发，必须加锁。
        private static void TrackProcess(Process process)
        {
            lock (_runningProcessesLock)
            {
                _runningProcesses.Add(process);
            }
        }

        private static void UntrackProcess(Process process)
        {
            lock (_runningProcessesLock)
            {
                _runningProcesses.Remove(process);
            }
        }
        #endregion

        #region 组件部署
        public static string ComponentsDirectory => SevenZipComponents.ComponentsDirectory;
        public static string SevenZipExePath => SevenZipComponents.SevenZipExePath;
        public static string SevenZipDllPath => SevenZipComponents.SevenZipDllPath;

        /// <summary>
        /// 只检查两个组件文件是否存在，不校验大小与可执行性。
        /// </summary>
        public bool CheckComponentsExist()
        {
            try
            {
                return File.Exists(SevenZipExePath) && File.Exists(SevenZipDllPath);
            }
            catch
            {
                return false;
            }
        }

        public bool EnsureComponents(out Exception error)
        {
            return SevenZipComponents.EnsureComponents(out error);
        }
        #endregion

        #region 压缩命令拼装

        /// <summary>
        /// 生成一条或两条压缩命令，返回多条时调用方必须按顺序执行。
        /// </summary>
        public List<string> BuildCompressCommands(string[] sourcePaths, AppConfig config, string outputArchivePath)
        {
            var commands = new List<string>();
            if (sourcePaths == null || sourcePaths.Length == 0) return commands;
            if (string.IsNullOrWhiteSpace(outputArchivePath)) return commands;
            if (config == null) return commands;

            // 先转成绝对路径，避免源路径的解析依赖 7z.exe 的工作目录。
            var quotedSources = sourcePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Quote(Path.GetFullPath(p)))
                .ToList();
            if (quotedSources.Count == 0) return commands;

            return BuildCompressCommandsCore(quotedSources, config, outputArchivePath);
        }

        // 只在执行首步会超出 CreateProcess 限制时创建共享清单。公开预览不持有资源。
        internal List<string> BuildTaskCompressCommands(string[] sources, AppConfig config, string archivePath,
            out IDisposable inputList)
        {
            inputList = null;
            var commands = BuildCompressCommands(sources, config, archivePath);
            // 可执行文件两侧引号、分隔空格和终止空字符也占长度。
            if (commands.Count == 0 || (long)SevenZipExePath.Length + commands[0].Length + 4 <= 32767)
                return commands;

            // 随附的 7-Zip 支持 -i#映射名:字节数:事件名。同步等待进程，回执事件留空，末尾冒号不能省。
            // 不创建路径文件：即使父进程来不及执行 finally，最后一个句柄/视图释放时映射也会消失。
            var paths = sources.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath).ToArray();
            int byteCount = sizeof(char);
            foreach (string path in paths) byteCount = checked(byteCount + (path.Length + 1) * sizeof(char));

            string name = "Auto7zInputs" + Guid.NewGuid().ToString("N");
            var mapping = MemoryMappedFile.CreateNew(name, byteCount);
            inputList = mapping; // 写入中途失败也由调用方的 finally 释放。
            using (var view = mapping.CreateViewStream(0, byteCount, MemoryMappedFileAccess.Write))
            using (var writer = new StreamWriter(view, new UnicodeEncoding(false, false, true)))
            {
                // UTF-16LE，无 BOM。首个 NUL 为协议标记，每条绝对路径各以 NUL 结束。
                writer.Write('\0');
                foreach (string path in paths)
                {
                    writer.Write(path);
                    writer.Write('\0');
                }
            }
            string listArgument = "-i#" + name + ":" + byteCount.ToString(CultureInfo.InvariantCulture) + ":";
            return BuildCompressCommandsCore(new List<string> { listArgument }, config, archivePath);
        }

        private List<string> BuildCompressCommandsCore(List<string> quotedSources, AppConfig config, string outputArchivePath)
        {
            var commands = new List<string>();
            // 7-Zip 无法一步产出 .tar.zst，只能先打 tar 再压 zstd，因此这里返回两条命令。
            if (config.Format == ArchiveFormat.Tar && config.Zstd)
            {
                string tarPath = BuildIntermediateTarPath(outputArchivePath);
                // 中间 tar 不套通用开关：密码、分卷、字典只对最终容器有意义，
                // 加到中间文件上要么被忽略，要么直接让第一步失败。
                commands.Add(BuildSingleCompressCommand("tar", quotedSources, tarPath, config, applyGenericSwitches: false));
                commands.Add(BuildZstdStepCommand(tarPath, outputArchivePath));
                return commands;
            }

            string formatValue = ArchiveFormatMap.ToSwitchValue(config.Format);
            commands.Add(BuildSingleCompressCommand(formatValue, quotedSources, outputArchivePath, config, applyGenericSwitches: true));
            return commands;
        }

        public static string BuildIntermediateTarPath(string outputArchivePath)
        {
            if (string.IsNullOrWhiteSpace(outputArchivePath)) return outputArchivePath;

            // 复合后缀 .tar.zst 只剥掉 .zst；其余用 ChangeExtension 改成 .tar。
            if (outputArchivePath.EndsWith(".tar.zst", StringComparison.OrdinalIgnoreCase))
            {
                return outputArchivePath.Substring(0, outputArchivePath.Length - ".zst".Length);
            }

            return Path.ChangeExtension(outputArchivePath, ".tar");
        }

        private string BuildSingleCompressCommand(string formatValue,
            List<string> quotedSources, string outputArchivePath, AppConfig config,
            bool applyGenericSwitches)
        {
            var sb = new StringBuilder();
            sb.AppendFormat("a -aoa -y {0} -t{1} {2}", CommonSwitches, formatValue, Quote(outputArchivePath));

            foreach (var source in quotedSources)
            {
                sb.Append(' ').Append(source);
            }

            if (!applyGenericSwitches) return sb.ToString();

            // 空密码等同未设置密码；tar 不支持加密，两种情况都不应下发 -p。
            bool hasPassword = !string.IsNullOrEmpty(config.Password);
            if (hasPassword && SupportsEncryption(config.Format))
            {
                // 已知取舍：密码以 `-p<明文>` 形式出现在 7z.exe 的命令行里，
                // 同机器上的其他进程（任务管理器、WMI、Process Explorer）能看到它。
                //
                // 这不是"忘了做安全"，而是 7-Zip 命令行接口的现实：它支持从 stdin
                // 读密码（收到 "Enter password:" 提示时写入），但那条路径要求边读输出
                // 边喂输入、且不同版本提示时机不一致，实测在批量任务里很脆弱 ——
                // 失败时会变成"密码没传进去，压缩不带加密地完成了"，那是更坏的结果
                // （用户以为加了密，实际没有）。宁可接受"本机可见"，也不要冒"静默未加密"。
                //
                // 若将来要改：正确的方向是用 7-Zip 的 -p 配合进程创建时清空命令行，
                // 或改用 7z.dll 的 COM/原生接口（本项目已随包 7z.dll）。
                sb.AppendFormat(" -p{0}", Quote(config.Password));
            }

            // -mhe=on 加密的是文件头，没有密码时下发它没有意义。
            if (config.Format == ArchiveFormat.SevenZip)
            {
                if (config.IsEncFileName && hasPassword)
                {
                    sb.Append(" -mhe=on");
                }

                // -ms 是 7z 独有的固实块开关，其他格式没有这个概念。
                sb.Append(config.IsSolidMode ? " -ms=on" : " -ms=off");
            }

            sb.AppendFormat(" -mx={0}", GetCompressionLevelValue(config));

            AppendRuntimeModeSwitches(sb, config);

            AppendVolumeSwitch(sb, config);

            return sb.ToString();
        }

        private string BuildZstdStepCommand(string tarPath, string outputArchivePath)
        {
            return string.Format("a -aoa -y {0} -tzstd {1} {2}", CommonSwitches, Quote(outputArchivePath), Quote(tarPath));
        }


        private static int GetCompressionLevelValue(AppConfig config)
        {
            switch (config.CompressionLevel)
            {
                case CompressionLevelPreset.Store: return 0;
                case CompressionLevelPreset.Ultra: return 9;
                case CompressionLevelPreset.Normal:
                default: return 5;
            }
        }

        #endregion
        #region 运行时开关与线程与字典参数
        private static void AppendRuntimeModeSwitches(StringBuilder sb, AppConfig config)
        {
            sb.AppendFormat(" -mmt{0}", GetThreadCount(config.RuntimeMode));

            // -md 依赖 LZMA 系编码器，只有 7z 容器接受，其他格式下发会被拒绝，所以这里提前返回。
            if (config.Format != ArchiveFormat.SevenZip) return;

            AppendDictionarySwitch(sb, config);
        }

        private static int GetThreadCount(RuntimeModePreset mode)
        {
            switch (mode)
            {
                case RuntimeModePreset.Low: return 1;
                case RuntimeModePreset.High: return _processorCount;
                // 默认模式取一半核心但至少留 2 个，否则双核以下会退化成单线程。
                default: return Math.Max(2, _processorCount / 2);
            }
        }

        private static void AppendDictionarySwitch(StringBuilder sb, AppConfig config)
        {
            int level = GetCompressionLevelValue(config);
            // 存储级别走 Copy 编码器，没有字典概念，此时下发 -md 只会被忽略或报参数错误。
            if (level == 0) return;

            // 只有极限级别才把字典提到高档，否则内存占用会随字典大小线性膨胀。
            bool maximum = level >= 9;
            string dictionary;
            switch (config.RuntimeMode)
            {
                case RuntimeModePreset.Low: dictionary = maximum ? "16m" : "4m"; break;
                case RuntimeModePreset.High: dictionary = maximum ? "64m" : "32m"; break;
                default: dictionary = maximum ? "32m" : "16m"; break;
            }

            sb.Append(" -md").Append(dictionary);
        }
        #endregion

        #region 分卷判定
        /// <summary>分卷大小（配置文本）的解析结果。</summary>
        public enum VolumeSpecState
        {
            /// <summary>未填，或格式本身不支持分卷（tar）。静默不分卷，不是配置问题。</summary>
            Disabled = 0,

            /// <summary>显式填了 0：这是文档约定的「禁用分卷」，合法配置，值得留一条 Info 痕迹。</summary>
            ExplicitlyOff = 1,

            /// <summary>合法且应当尝试分卷，字节值有效。</summary>
            Valid = 2,

            /// <summary>配置值非法：不是纯数字、超出 long、或换算成字节后溢出。按不分卷处理。</summary>
            Invalid = 3
        }

        // 分卷大小以 MB 计，换算成字节必须落在 long 范围内。
        // 乘法溢出可能使后续的体积比较失效，所以先检查上界。
        private const long MaxVolumeMegabytes = long.MaxValue / (1024L * 1024L);

        /// <summary>
        /// 解析分卷大小并算出最终字节值。纯函数：不写日志、不改状态，
        /// 供界面判定、体积预估与命令拼装共用同一套规则。
        ///
        /// 判据顺序即"先算出最终值，再判断这个值是否合法"：
        /// 1) 去掉首尾空白后只接受 ASCII 数字，不接受符号、千分位、小数或内部空白；
        /// 2) 数字能装进 long；
        /// 3) 0 是合法的「禁用分卷」，单独报 <see cref="VolumeSpecState.ExplicitlyOff"/>；
        /// 4) 换算成字节后不溢出 long —— 这一步等价于"算出来放不下就是不合法"。
        /// </summary>
        /// <param name="volumeBytes">Valid 时给出最终的字节数，其余情况为 0。</param>
        public static VolumeSpecState ResolveVolumeSpec(ArchiveFormat format, string volume, out long volumeBytes)
        {
            volumeBytes = 0;

            // tar 是连续字节流，切分后失去可解析结构：无论填什么都按不分卷处理，这不是配置错误。
            if (format == ArchiveFormat.Tar) return VolumeSpecState.Disabled;

            // 未填与"填 0"是两回事：前者是没配置，后者是用户明确关掉了分卷。分开报，日志才有信息量。
            if (string.IsNullOrWhiteSpace(volume)) return VolumeSpecState.Disabled;

            string text = volume.Trim();

            // 仅数字：逐字符判定，避免 NumberStyles 的宽松模式放过 "+5"、"1,000"、"5.5" 之类。
            if (!IsAllDigits(text)) return VolumeSpecState.Invalid;

            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long volumeMb))
            {
                // 全是数字但超出 long 能表示的十进制范围。
                return VolumeSpecState.Invalid;
            }

            // 0 在文档里就是「禁用分卷」的开关值，属合法配置。
            if (volumeMb == 0) return VolumeSpecState.ExplicitlyOff;

            // 先判上界再相乘：这一步就是"算出最终字节值，发现放不下 → 不合法"。
            if (volumeMb > MaxVolumeMegabytes) return VolumeSpecState.Invalid;

            volumeBytes = volumeMb * 1024L * 1024L;
            return VolumeSpecState.Valid;
        }

        private static bool IsAllDigits(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] < '0' || text[i] > '9') return false;
            }

            return true;
        }

        /// <summary>
        /// 仅当配置中的输入总大小估值超过分卷阈值时才追加 -v，不是比较压缩后的实际体积。
        /// 非 Valid 一律不分卷；这里按需追加参数，不写日志，留痕由任务入口处理。
        /// </summary>
        private static void AppendVolumeSwitch(StringBuilder sb, AppConfig config)
        {
            if (ResolveVolumeSpec(config.Format, config.Volume, out long volumeBytes) != VolumeSpecState.Valid)
            {
                return;
            }

            // 总大小未知时分卷数量无法预估，按不分卷处理，界面上的分卷开关也据此禁用。
            if (config.TotalSize <= 0) return;

            if (config.TotalSize <= volumeBytes) return;

            sb.AppendFormat(" -v{0}m", volumeBytes / (1024L * 1024L));
        }
        #endregion


        #region 解压命令与路径识别
        /// <summary>
        /// 拼装解压命令，目标目录不存在时由 7-Zip 自行创建。
        /// </summary>
        public string BuildExtractCommand(string archivePath, string destinationDirectory, AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(destinationDirectory))
                return null;

            var sb = new StringBuilder();
            sb.AppendFormat("x -aoa -y {0} -o{1} {2}", CommonSwitches, Quote(destinationDirectory), Quote(archivePath));

            // tar 不接受 -p，即使配置里存有密码也不能下发，否则整条解压命令会失败。
            if (config != null && !string.IsNullOrEmpty(config.Password) && SupportsEncryption(config.Format))
            {
                sb.AppendFormat(" -p{0}", Quote(config.Password));
            }

            return sb.ToString();
        }

        /// <summary>
        /// 把任意一卷换回它的逻辑名（x.7z.001 / x.7z.002 → x.7z）。
        ///
        /// 分卷有两种叫法：逻辑名（x.7z）与卷名（x.7z.001）。7-Zip 只接受卷名，
        /// 而用户在界面上看到的、拖进来的往往是逻辑名，两边必须能互相换算。
        /// 不是卷名形式的路径原样返回。
        /// </summary>
        public static string GetLogicalArchiveName(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return archivePath;

            // 只剥至少三位的纯数字后缀：x.bin.001 可剥，x.v1.7 不剥；这一步不验证卷集。
            int dot = archivePath.LastIndexOf('.');
            if (dot <= 0 || dot == archivePath.Length - 1) return archivePath;

            if (archivePath.Length - dot - 1 < 3) return archivePath;
            for (int i = dot + 1; i < archivePath.Length; i++)
            {
                if (archivePath[i] < '0' || archivePath[i] > '9') return archivePath;
            }

            return archivePath.Substring(0, dot);
        }

        /// <summary>
        /// 卷号路径需能找到 .001；未带卷号的逻辑路径仅在自身文件不存在时尝试查找 .001。
        ///
        /// 中间卷与末卷同样是分卷的一部分：用户从资源管理器里多选时，
        /// 送进来的可能压根不是首卷，只认 .001 会把它们当成普通文件。
        /// </summary>
        public static bool IsSplitArchive(string archivePath)
        {
            return TryResolveSplit(archivePath, out _);
        }

        internal static bool TryResolveSplit(string path, out string first)
        {
            first = path;
            if (string.IsNullOrWhiteSpace(path)) return false;
            string logical = GetLogicalArchiveName(path);
            if (logical == path && File.Exists(path)) return false;
            string candidate = logical + ".001";
            if (!File.Exists(candidate)) return false;
            first = candidate;
            return true;
        }

        /// <summary>
        /// 取这套分卷的首卷：7-Zip 只认 .001，给它中间卷会直接失败。
        ///
        /// 无论进来的是逻辑名还是任意一卷，都统一指回首卷；
        /// 首卷不在时原样返回；调用方还需判断该路径能否使用。
        /// </summary>
        public static string ResolveFirstVolumePath(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return archivePath;

            string logical = GetLogicalArchiveName(archivePath);
            string firstVolume = logical + ".001";

            if (File.Exists(firstVolume)) return firstVolume;

            // 首卷不在时不猜，保留输入路径。
            return archivePath;
        }

        #endregion
        #region 压缩 tar 判定
        /// <summary>
        /// 判断是否为压缩过的 tar，这类文件是两层容器，不能靠单一 -t 硬指定格式。
        /// </summary>
        public static bool IsCompressedTar(string archivePath)
        {
            return ArchiveFormatMap.TryGetCompressedTar(GetLogicalArchiveName(archivePath), out _, out _);
        }

        /// <summary>
        /// 把「一套分卷」归并成一条输入：同一逻辑名下的多卷只留首卷。
        ///
        /// 自动模式一次拿到的常常是整套分卷（资源管理器多选）。逐条判断的话，
        /// 只有首卷认得出是压缩包，其余卷会掉进压缩分支被重新压一遍 ——
        /// 既解不开原包，又多出一堆垃圾产物。所以分卷必须按「套」聚合。
        ///
        /// 找到首卷时，无论先传入 .001 还是 .007 都归到首卷；无法归并时保留原路径。
        /// 同一套出现多次时只保留第一次出现的位置，其余丢弃。
        /// </summary>
        public static List<string> CollapseSplitVolumes(IEnumerable<string> paths)
        {
            var result = new List<string>();
            if (paths == null) return result;

            // 已归并卷集的首卷路径，忽略大小写去重。
            var seenSets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                if (!TryResolveSplit(path, out string first) || seenSets.Add(first)) result.Add(first);
            }

            return result;
        }

        #endregion
        #region 命令行参数转义
        private static string NullArgumentError =>
            EnumText.GetErrorText("Err_SevenZipNullArgument", "7-Zip 命令行参数不能包含空字符（U+0000）。");

        private static string Quote(string value)
        {
            // 空值也产出 ""，否则命令行里会少一个位置参数，后面的开关全部错位。
            if (string.IsNullOrEmpty(value)) return "\"\"";
            // Windows 命令行以 NUL 结尾，无法转义。错误中不得带入密码等参数原文。
            if (value.IndexOf('\0') >= 0) throw TaskErrors.Mark(new ArgumentException(NullArgumentError), "Err_SevenZipNullArgument");

            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            // 反斜杠必须成对翻倍：以反斜杠结尾的目录路径会把后面的引号转义掉，
            // 参数边界一旦消失，紧随其后的开关就会被吞进路径里。
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                int backslashCount = 0;
                while (i < value.Length && value[i] == '\\')
                {
                    backslashCount++;
                    i++;
                }

                if (i == value.Length)
                {
                    sb.Append('\\', backslashCount * 2);
                    break;
                }

                if (value[i] == '"')
                {
                    sb.Append('\\', backslashCount * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashCount);
                    sb.Append(value[i]);
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
        #endregion


        #region 进程启动与标准输入关闭
        /// <summary>
        /// 执行 7z.exe 并收集两路输出。启动前检测到取消就返回；运行中取消或超时则尝试终止。
        /// </summary>
        /// <param name="arguments">已拼装好的命令行参数。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="timeout">超时时长，为 null 表示不限时。</param>
        /// <returns>本次调用的结果。</returns>
        public CommandResult ExecuteCommand(string arguments, Action<int> progress, CancellationToken cancellationToken, TimeSpan? timeout = null)
        {
            return ExecuteCore(arguments, progress, cancellationToken, timeout, null);
        }

        internal CommandResult ExecuteCompression(string arguments, Action<int> progress,
            CancellationToken token, string directory)
        {
            return ExecuteCore(arguments, progress, token, null, TaskStateService.ObserveArchive(directory));
        }

        private CommandResult ExecuteCore(string arguments, Action<int> progress,
            CancellationToken cancellationToken, TimeSpan? timeout, ArchiveReceipt receipt)
        {
            var result = new CommandResult();

            if (cancellationToken.IsCancellationRequested)
            {
                result.Cancelled = true;
                return result;
            }

            if (string.IsNullOrWhiteSpace(arguments))
            {
                result.Error = new ArgumentException(EnumText.GetErrorText("Err_EmptyCommand", "命令行为空"));
                return result;
            }
            // 公开调用方也可以直接传入未经过 Quote 的整条命令。
            if (arguments.IndexOf('\0') >= 0)
            {
                result.Error = new ArgumentException(NullArgumentError);
                return result;
            }

            string exePath = SevenZipExePath;
            if (!File.Exists(exePath))
            {
                result.Error = new FileNotFoundException(EnumText.GetErrorText("Err_SevenZipExeMissing", "未找到 7z.exe：{0}", exePath), exePath);
                return result;
            }

            Process process = new Process();
            bool started = false;
            int processId = -1;
            var output = new CommandOutput(progress);

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = SevenZipExePath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false)
                };

                process.StartInfo = startInfo;
                var registerChild = TaskStateService.CaptureChildRegistration(cancellationToken);
                process.Start();
                started = true;
                processId = SafeGetProcessId(process);
                TrackProcess(process);
                new LogService().WriteLog(
                    EnumText.GetErrorText("Log_SevenZipStarted", "7-Zip 子进程已启动"), LogService.ErrorLevel.Info);

                // 立刻关闭 stdin：7z 只在需要输入时才读它，保持打开会让进程停在等待输入而不退出。
                try { process.StandardInput.Close(); } catch { /* 有意忽略：进程可能已自行退出，关不上不影响读取输出 */ }

                process.OutputDataReceived += (sender, e) => output.OnOutput(e.Data);
                process.ErrorDataReceived += (sender, e) => output.OnError(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // 先启动双路排空；只为本次 Start 返回的子进程登记身份，不记录命令参数。
                registerChild?.Invoke(process);

                // WaitForProcess 负责轮询、取消与超时；异常捕获及最终退出确认仍在外层。
                WaitForProcess(process, result, cancellationToken, timeout, output.Drained, receipt);
            }
        #endregion
        #region 异常捕获与句柄收尾
            catch (Exception ex)
            {
                result.Error = ex;
                result.Succeeded = false;
            }
            // 无论成败都要取输出、注销跟踪并释放句柄，否则句柄会随每次调用累积。
            finally
            {
                output.CopyTo(result);
                UntrackProcess(process);
                try
                {
                    if (started && ConfirmCommandExit(process, processId, result))
                    {
                        new LogService().WriteLog(
                            EnumText.GetErrorText("Log_SevenZipFinished",
                                "7-Zip 子进程已结束：exit={0}, cancelled={1}, timedOut={2}, outputTruncated={3}",
                                result.ExitCode, result.Cancelled, result.TimedOut, result.OutputTruncated), LogService.ErrorLevel.Info);
                    }
                }
                finally
                {
                    try { process.Dispose(); } catch { /* 句柄可能已被回收。 */ }
                }
            }

            return result;
        }
        #endregion


        #region 进程等待与收尾
        /// <summary>
        /// 轮询等待进程退出，期间响应取消与超时，退出后再等输出排空。
        /// </summary>
        private void WaitForProcess(Process process, CommandResult result,
            CancellationToken cancellationToken, TimeSpan? timeout,
            Task outputDrained, ArchiveReceipt receipt)
        {
            var elapsed = Stopwatch.StartNew();
            bool killIssued = false;
            int iterationsAfterKill = 0;

            // 用带超时的轮询而不是阻塞 WaitForExit，否则等待期间既响应不了取消也判断不了超时。
            while (!process.WaitForExit(PollIntervalMs))
            {
                if (cancellationToken.IsCancellationRequested && !killIssued)
                {
                    killIssued = true;
                    result.Cancelled = true;
                    TryKill(process);
                }

                if (!killIssued && timeout.HasValue && elapsed.Elapsed >= timeout.Value)
                {
                    killIssued = true;
                    result.TimedOut = true;
                    TryKill(process);
                }

                if (!killIssued) receipt?.Observe(process);

                // 杀掉后仍会有短暂残留，超过宽限次数说明强杀没生效，只能带着错误返回。
                if (killIssued && ++iterationsAfterKill > KillGraceIterations)
                {
                    result.Error = new TimeoutException(EnumText.GetErrorText("Err_ProcessNotExited", "7-Zip 进程未能在取消后退出"));
                    break;
                }
            }

            // 子进程退出不代表输出回调已跑完；只对两路 EOF 的组合任务做有界等待。
            result.OutputTruncated = !HasExited(process) || !outputDrained.Wait(OutputDrainTimeoutMs);

            // 退出码取不到时是 -1，由下面的成功判定统一归为失败。
            result.ExitCode = SafeGetExitCode(process);

            result.Succeeded = !result.Cancelled
                               && !result.TimedOut
                               && (result.ExitCode == 0 || result.ExitCode == 1);
        }


        private static bool HasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch
            {
                return false; // 观察失败不是已经退出。
            }
        }

        private static int SafeGetExitCode(Process process)
        {
            try
            {
                return process.HasExited ? process.ExitCode : -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 去掉路径末尾的分隔符，但**保留根目录自身的那个**。
        ///
        /// `C:\`        → `C:\`   （盘符根不能变成 `C:`，那是「当前目录在 C 盘」的意思）
        /// `C:\a\`      → `C:\a`
        /// `\\srv\share\` → `\\srv\share`
        /// </summary>
        /// <param name="path">已规范化的绝对路径。</param>
        /// <returns>去掉末尾多余分隔符的路径。</returns>
        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;

            string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0) return path;

            // `C:` 这种形态要补回分隔符，否则语义从「C 盘根」变成「C 盘当前目录」。
            if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + Path.DirectorySeparatorChar;

            return trimmed;
        }

        #endregion
        #region 路径与进程号安全工具
        /// <summary>
        /// <paramref name="candidate"/> 是否位于 <paramref name="root"/> **内部**（不含等于）。
        ///
        /// 这是全类唯一的路径包含判断，处理了这几类边界：
        ///   · 磁盘根目录（`C:\`）—— 早先 `root + 分隔符` 会拼出 `C:\\`，判定失效
        ///   · UNC 共享根（`\\server\share`）
        ///   · 末尾多余分隔符
        ///   · 大小写差异
        ///   · 前缀相同但不同层级（`C:\a` 与 `C:\ab` 不算包含）
        ///
        /// 调用方须先各自 `Path.GetFullPath`。
        /// </summary>
        /// <param name="candidate">待判断的路径。</param>
        /// <param name="root">容器路径。</param>
        /// <returns>candidate 在 root 内部时返回 true。</returns>
        private static bool IsPathInside(string candidate, string root)
        {
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root)) return false;

            string c = TrimTrailingSeparators(candidate);
            string r = TrimTrailingSeparators(root);

            // 相等不算「在内部」。
            if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return false;

            // 两侧规整尾部分隔符并保留根目录形式。
            // 只为根路径 r 按需补一个分隔符，再检查候选路径 c 的前缀。
            string prefix = r.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? r
                : r + Path.DirectorySeparatorChar;

            return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>取进程 PID，失败时返回 -1。只用于日志与错误信息。</summary>
        private static int SafeGetProcessId(Process process)
        {
            try
            {
                return process.Id;
            }
            catch
            {
                return -1;
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch
            {
                // 进程可能已退出
            }
        }
        #endregion


        #region 输出目录准备
        /// <summary>
        /// 为真实压缩任务准备目录：登记过程中创建目录并写入 owner 标记，登记成功后才返回目录。
        /// 混合选择文件与目录时必须传入所有输入项，避免漏判自包含。登记失败不得启动 7-Zip。
        /// </summary>
        public bool TryPrepareCompressOutputForTask(string outputPath, IReadOnlyList<PendingFile> items,
            TaskFolderContext? folderContext, string archiveFormat,
            out string outputDirectory, out Exception error)
        {
            return TryPrepareCompressOutputCore(outputPath, items, folderContext,
                archiveFormat, null, out outputDirectory, out error);
        }

        internal bool TryPreparePlannedOutput(string outputPath, IReadOnlyList<PendingFile> items,
            TaskFolderContext folderContext, string archiveFormat, string archiveName,
            out string outputDirectory, out Exception error)
        {
            return TryPrepareCompressOutputCore(outputPath, items, folderContext,
                archiveFormat, archiveName, out outputDirectory, out error);
        }

        private bool TryPrepareCompressOutputCore(string outputPath, IReadOnlyList<PendingFile> items,
            TaskFolderContext? folderContext, string archiveFormat, string archiveName,
            out string outputDirectory, out Exception error)
        {
            error = null;
            outputDirectory = null;

            if (items == null || items.Count == 0 || items[0] == null)
            {
                error = TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_NoCompressInput", "没有可压缩的输入")), "Err_NoCompressInput");
                return false;
            }

            PendingFile firstItem = items[0];

            // 用户可能选的是目录，也可能直接选了一个已存在的归档文件，两种都要归一到目录。
            string candidate = FileSystemHelper.NormalizeDirectoryPath(outputPath);

            if (FileSystemHelper.IsExistingFile(candidate))
            {
                candidate = FileSystemHelper.GetDirectoryNameLongPathSafe(candidate);
            }

            // 输出目录若落在**任意一个**待压缩目录内部，7z 会把正在写入的归档再压进自己，
            // 轻则体积暴涨，重则把输出目录越滚越大直到失败。
            //
            // 这里必须逐个检查全部输入，而不是只看 items[0]：混合选择「一个文件 + 一个目录」时，
            // 若第一个是普通文件、输出目录恰在第二个目录内部，只查第一个就完全发现不了，
            // 结果就是归档被压进自己。这类自包含在支持多选的工具里很容易踩到。
            string candidateFull = string.IsNullOrWhiteSpace(candidate) ? null : Path.GetFullPath(candidate);
            foreach (PendingFile item in items)
            {
                if (item == null || !item.IsDirectory) continue;

                string sourceFull = Path.GetFullPath(item.Path);

                // **不能用 `sourceFull + 分隔符` 做前缀判断。**
                //
                // 源是磁盘根目录时（`C:\`），`Path.GetFullPath` 返回的字符串**已经**以
                // 分隔符结尾，再拼一个就变成 `C:\\` —— 而实际候选 `C:\Auto7zOutput`
                // 并不以 `C:\\` 开头，判定为「不在源内」，自包含检查被整个绕过。
                // 实测确认：
                //     源=C:\  候选=C:\Auto7zOutput  prefix=C:\\  StartsWith=False
                //
                // 统一走 IsPathInside：规整两侧路径，保留根分隔符，再比较目录前缀。
                bool candidateInsideSource = candidateFull != null
                    && IsPathInside(candidateFull, sourceFull);
                bool candidateIsSource = candidateFull != null
                    && string.Equals(TrimTrailingSeparators(candidateFull),
                                     TrimTrailingSeparators(sourceFull),
                                     StringComparison.OrdinalIgnoreCase);

                if (string.IsNullOrWhiteSpace(candidate) || candidateInsideSource || candidateIsSource)
                {
                    // 只在需要改道时取父目录。盘符根无父，不能因此跳过相等或包含检查。
                    candidate = FileSystemHelper.GetDirectoryNameLongPathSafe(TrimTrailingSeparators(sourceFull));
                    if (string.IsNullOrWhiteSpace(candidate))
                    {
                        error = TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_UnknownOutputDir", "无法确定输出目录")), "Err_UnknownOutputDir");
                        return false;
                    }
                    candidateFull = Path.GetFullPath(candidate);
                }
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                candidate = FileSystemHelper.GetDirectoryNameLongPathSafe(firstItem.Path);
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                error = TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_UnknownOutputDir", "无法确定输出目录")), "Err_UnknownOutputDir");
                return false;
            }

            if (!Directory.Exists(candidate))
            {
                error = TaskErrors.Mark(new DirectoryNotFoundException(EnumText.GetErrorText("Err_OutputDirNotFound", "输出目录不存在：{0}", candidate)), "Err_OutputDirNotFound");
                return false;
            }

            if (!FileSystemHelper.IsWithinFilesystemBoundary(candidate, candidate)
                || !FileSystemHelper.IsDirectoryWritable(candidate))
            {
                error = TaskErrors.Mark(new UnauthorizedAccessException(EnumText.GetErrorText("Err_OutputDirNotWritable", "输出目录不可写：{0}", candidate)), "Err_OutputDirNotWritable");
                return false;
            }

            // 每任务一个独立子目录，避免并发任务互相覆盖同名归档。
            // 目录名带上「压的是什么」，让用户在输出目录里一眼能认出来。
            TaskFolderContext context = folderContext
                ?? TaskFolderContext.ForCompress(TryGetPerItemBaseName(firstItem?.Path));

            string safeFolder = Path.Combine(candidate, FileSystemHelper.GenerateTaskFolderName(context));
            if (!TaskStateService.TryRegisterTask(safeFolder, archiveFormat, "Compress", archiveName))
            {
                error = TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_TaskProtectionUnavailable",
                    "无法建立任务崩溃保护，处理已停止。请查看问题日志，并先解决未完成任务或数据目录访问问题。")), "Err_TaskProtectionUnavailable");
                return false;
            }

            outputDirectory = safeFolder;
            return true;
        }

        /// <summary>
        /// 不区分文件与目录：先去掉卷号式后缀，再取不含扩展名的主名，主名为空白时退回原逻辑文件名。
        ///
        /// 分卷（<c>x.7z.001</c>）按逻辑名剥：只剥最后一层会得到 <c>x.7z</c>，
        /// 而用户看到的是「x 这一套包」，多出来的 .7z 只会让目录名更难认。
        /// </summary>
        private static string TryGetPerItemBaseName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            string logical = GetLogicalArchiveName(path);
            string name = Path.GetFileName(logical);
            if (string.IsNullOrWhiteSpace(name)) return null;

            string withoutExtension = Path.GetFileNameWithoutExtension(logical);
            return string.IsNullOrWhiteSpace(withoutExtension) ? name : withoutExtension;
        }

        #endregion

        #region 解压输出目录准备

        /// <summary>
        /// 在归档所在目录下准备目标子目录，仅在任务登记成功后返回。
        ///
        /// <paramref name="folderContext"/> 为 null 时按归档逻辑名自行推导 ——
        /// 产品内的解压路径都显式传上下文：源名要在「分卷归并成首卷」之前取，
        /// 到了建目录这一步手上只剩首卷路径，卷号已经混进名字里了。
        /// </summary>
        public bool TryPrepareExtractOutputForTask(string archivePath, TaskFolderContext? folderContext,
            string archiveFormat, out string destinationDirectory, out Exception error)
        {
            error = null;
            destinationDirectory = null;

            if (string.IsNullOrWhiteSpace(archivePath))
            {
                error = TaskErrors.Mark(new FileNotFoundException(EnumText.GetErrorText("Err_ArchiveNotFound", "压缩文件不存在"), archivePath), "Err_ArchiveNotFound");
                return false;
            }

            // 逻辑名本身可能没有对应文件，存在性检查还需考虑 .001 首卷。
            if (!File.Exists(archivePath) && !File.Exists(archivePath + ".001"))
            {
                error = TaskErrors.Mark(new FileNotFoundException(EnumText.GetErrorText("Err_ArchiveNotFound", "压缩文件不存在"), archivePath), "Err_ArchiveNotFound");
                return false;
            }

            string parent = FileSystemHelper.GetDirectoryNameLongPathSafe(archivePath);
            if (string.IsNullOrWhiteSpace(parent))
            {
                error = TaskErrors.Mark(new ArgumentException(EnumText.GetErrorText("Err_UnknownExtractDir", "无法确定解压目录")), "Err_UnknownExtractDir");
                return false;
            }

            if (!FileSystemHelper.IsWithinFilesystemBoundary(parent, parent)
                || !FileSystemHelper.IsDirectoryWritable(parent))
            {
                error = TaskErrors.Mark(new UnauthorizedAccessException(EnumText.GetErrorText("Err_ExtractDirNotWritable", "压缩文件所在目录不可写：{0}", parent)), "Err_ExtractDirNotWritable");
                return false;
            }

            TaskFolderContext context = folderContext
                ?? TaskFolderContext.ForExtract(TryGetPerItemBaseName(archivePath));

            string safeFolder = Path.Combine(parent, FileSystemHelper.GenerateTaskFolderName(context));
            if (!TaskStateService.TryRegisterExtraction(safeFolder, archiveFormat))
            {
                error = TaskErrors.Mark(new IOException(EnumText.GetErrorText("Err_TaskProtectionUnavailable",
                    "无法建立任务崩溃保护，处理已停止。请查看问题日志，并先解决未完成任务或数据目录访问问题。")), "Err_TaskProtectionUnavailable");
                return false;
            }

            destinationDirectory = safeFolder;
            return true;
        }
        #endregion


        #region 归档命名与产物收集
        /// <summary>
        /// 生成归档的最终路径，同名时自动追加序号，绝不覆盖已有文件。
        /// </summary>
        public string BuildArchiveFilePath(string outputDirectory, string baseName, AppConfig config)
        {
            return FileSystemHelper.MakeUniqueFilePath(outputDirectory, BuildArchiveName(baseName, config));
        }

        internal static string BuildArchiveName(string baseName, AppConfig config)
        {
            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(baseName) ? "Archive" : baseName);
            string extension = ArchiveFormatMap.ToExtension(config.Format);
            // .tar.zst 是复合扩展名，格式映射只给出 .tar，需要再补一段。
            if (config.Format == ArchiveFormat.Tar && config.Zstd)
            {
                extension += ".zst";
            }

            // 归档名和产物目录名一样受「单个组件不超过 255」约束。
            //
            // 目录名放宽到 255 之后，源名可以完整保留，于是基名也跟着变长 ——
            // 一个 250 字符的基名加上 `.tar.zst` 直接越界，建文件会失败。
            // 按预留扩展名等后缀后的余量截基名，完整保留扩展名，
            // 便于 7z 和其他工具按后缀识别格式。
            safeName = TruncateArchiveBaseName(safeName, extension);

            return safeName + extension;
        }

        /// <summary>
        /// 校验清单名相对归档名**多出来的最大字符数**。
        ///
        /// 清单名 = 归档逻辑名 + 算法后缀（`.sha256` / `.sha512-256` / `.blake2b-256` …）。
        /// 按目录中最长的算法后缀预留空间（例如 .blake2b-256 占 12 个字符）。
        /// 若不预留，接近组件长度上限时清单名可能越界。
        ///
        /// **越是贴近上限越容易踩到**，而症状是「压缩成功、`.sha256` 却没生成」：
        /// 用户只看到日志里一行 WARNING，拿到的包却没有校验文件。
        /// </summary>
        private static int ChecksumSuffixRoom
        {
            get
            {
                int longest = 0;
                foreach (HashAlgorithmInfo algorithm in HashAlgorithms.All)
                {
                    foreach (string extension in algorithm.Extensions)
                    {
                        if (extension.Length > longest) longest = extension.Length;
                    }
                }

                // 目录里没有任何算法时按 ".checksum" 兜底，不留 0 让预留失效。
                return longest > 0 ? longest : ".checksum".Length;
            }
        }

        /// <summary>
        /// 按「组件上限 − 扩展名长度」截断归档基名，且不切开代理对。
        ///
        /// 截断留出的余量还要能装下：
        ///   1. <see cref="FileSystemHelper.MakeUniqueFilePath"/> 追加的 " (2)" 之类的重名序号；
        ///   2. 校验清单比归档名多出的算法后缀（见 <see cref="ChecksumSuffixRoom"/>）。
        /// 少留任何一项，都会表现为「第一次能压、第二次压不动」或
        /// 「包压出来了、校验清单没生成」—— 两种都只在贴近上限时才暴露。
        /// </summary>
        private static string TruncateArchiveBaseName(string baseName, string extension)
        {
            if (string.IsNullOrEmpty(baseName)) return baseName;

            // 为重名序号预留 5 个字符，足以容纳带空格和括号的两位数。
            // 三位及以上序号或随机尾巴可能超过这份预留量。
            const int uniqueSuffixRoom = 5;

            int room = FileSystemHelper.MaxPathComponentLength
                - extension.Length
                - uniqueSuffixRoom
                - ChecksumSuffixRoom;
            if (room < 1) room = 1;

            if (baseName.Length <= room) return baseName;

            int cut = room;
            if (char.IsHighSurrogate(baseName[cut - 1]) && cut > 1) cut--;

            return baseName.Substring(0, cut);
        }

        /// <summary>
        /// 判断归档是否已经产出，分卷归档只检查首卷。
        /// </summary>
        public bool ArchiveExists(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath)) return false;
            if (File.Exists(archivePath)) return true;

            if (File.Exists(archivePath + ".001")) return true;

            return false;
        }

        #endregion
        #region 产物文件收集
        // 兼容写盘中间名的既有收集入口；正式清单必须另取完成状态，不能只看列表。
        public List<string> CollectProducedFiles(string archivePath)
        {
            return CollectOutputSet(archivePath, false, CancellationToken.None).Files;
        }

        internal sealed class ProducedFileSet
        {
            internal readonly List<string> Files = new List<string>();
            internal Exception EnumerationError;
            internal int SkippedVolumes;
            internal string VolumeSequenceError;
            internal bool IsComplete => EnumerationError == null && VolumeSequenceError == null
                && SkippedVolumes == 0 && Files.Count > 0;
        }

        internal ProducedFileSet CollectChecksumFiles(string archivePath, CancellationToken token)
        {
            return CollectOutputSet(archivePath, true, token);
        }

        private static ProducedFileSet CollectOutputSet(string archivePath, bool finalOnly, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = new ProducedFileSet();
            if (string.IsNullOrWhiteSpace(archivePath)) return result;
            if (File.Exists(archivePath))
            {
                result.Files.Add(archivePath);
                return result;
            }

            try
            {
                string directory = FileSystemHelper.GetDirectoryNameLongPathSafe(archivePath);
                if (string.IsNullOrWhiteSpace(directory)) throw new DirectoryNotFoundException();
                string prefix = Path.GetFileName(archivePath) + ".";
                // 直接枚举，不能让 Directory.Exists 把访问失败伪装成正常的空目录。
                foreach (string file in Directory.EnumerateFiles(directory, prefix + "*"))
                {
                    token.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(file);
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string suffix = name.Substring(prefix.Length);
                    bool temporary = suffix.EndsWith(TempVolumeSuffix,
                        finalOnly ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                    string number = temporary ? suffix.Substring(0, suffix.Length - TempVolumeSuffix.Length) : suffix;
                    if (number.Length == 0 || !number.All(char.IsDigit)) continue;

                    // 清单只收至少三位 ASCII 正卷号（含 .1000 等）；临时名仍供原入口观察。
                    if (finalOnly && (temporary || number.Length < 3 || number.All(c => c == '0')
                        || number.Any(c => c < '0' || c > '9')))
                    {
                        result.SkippedVolumes++;
                        continue;
                    }
                    result.Files.Add(file);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.EnumerationError = ex; // 保留已见卷；单独报告，不能臆造漏读文件名。
            }
            token.ThrowIfCancellationRequested();
            if (finalOnly && result.EnumerationError == null && result.Files.Count > 0)
            {
                result.VolumeSequenceError = CheckVolumeSequence(result.Files, token);
            }
            return result;
        }

        // 只核对本次枚举到的正式卷，不推断末卷是否丢失，也不改变可读条目或交付判定。
        private static string CheckVolumeSequence(List<string> files, CancellationToken token)
        {
            var seen = new HashSet<int>();
            bool nonCanonical = false;
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                string suffix = Path.GetExtension(file).Substring(1);
                if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                    return EnumText.GetResourceText("Log_ChecksumVolumeOutOfRange", "校验清单不完整：卷号超出可核对范围");
                if (!seen.Add(number))
                    return EnumText.GetResourceText("Log_ChecksumDuplicateVolume", "校验清单不完整：卷号重复");
                if (suffix.Length > 3 && suffix[0] == '0') nonCanonical = true;
            }
            if (nonCanonical)
                return EnumText.GetResourceText("Log_ChecksumVolumeLeadingZeros", "校验清单不完整：卷号有多余的前导零");
            // 唯一正整数集合只需检查到条目数，不按最大卷号分配或遍历。
            for (int i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Contains(i + 1))
                    return EnumText.GetErrorText("Log_ChecksumMissingVolume", "校验清单不完整：缺少分卷 .{0}",
                        (i + 1).ToString("D3", CultureInfo.InvariantCulture));
            }
            return null;
        }

        #endregion
        #region 归档完整性与文件名净化
        public static ArchiveIntegrity CheckArchiveIntegrity(string archivePath)
        {
            return ArchiveVerifier.CheckArchiveIntegrity(archivePath);
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (var ch in name)
            {
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }

            // Windows 不允许文件名以点结尾，去掉尾点后再判空。
            string result = sb.ToString().Trim().TrimEnd('.');
            return result.Length == 0 ? "Archive" : result;
        }
        #endregion


        #region 清理与哈希计算
        /// <summary>
        /// 删除未完成的中间目录，失败时静默忽略。
        /// </summary>
        public void CleanupUnfinished(string directoryPath)
        {
            FileSystemHelper.DeleteDirectoryQuietly(directoryPath);
        }

        /// <summary>
        /// 按文件头魔数判断是否为已知归档，不依赖扩展名。
        /// </summary>
        public bool IsArchiveFile(string filePath)
        {
            return ArchiveFormatMap.DetectByMagic(filePath) != null;
        }

        public long GetSizeInBytes(string path)
        {
            return FileSystemHelper.GetSizeInBytes(path);
        }

        /// <summary>
        /// 体积统计，并回报读不到的子树数量。调用方据此把「统计不完整」如实写进日志 ——
        /// 这个值只用于判断要不要分卷，读失败不该中止压缩，但「少算了」必须能被看见。
        /// </summary>
        public long GetSizeInBytesDetailed(string path, out int skippedDirectoryCount)
        {
            return FileSystemHelper.GetSizeInBytesDetailed(path, out skippedDirectoryCount);
        }


        #endregion


    }
}
