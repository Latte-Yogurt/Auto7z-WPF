using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 任务进行中的状态持久化，用于崩溃后清理残留产物（分卷残片、半截归档）。
    ///
    /// 设计要点（job.lock 为真相源 + JSON 状态机 + 原子写 + 交叉验证）：
    ///
    /// 1. 状态文件 TaskState.json 用扁平键存一个 job 对象（JsonConfig 只支持顶层扁平对象），
    ///    键为 JobId / JobState / JobOutputDir / JobStartedAt / JobArchiveFormat / JobOperation，active 可另带 SevenZipChild；
    /// 2. job.lock 独占创建（CREATE_NEW），新锁依次记录 jobId、PID、任务开始时间和进程启动时间，
    ///    与 JSON 的 JobId 交叉验证，防止「JSON 是旧任务的、锁是新任务的」张冠李戴；
    /// 3. 写 JSON 用同目录暂存文件，尝试持久刷新；目标存在时替换并备份，首次发布用移动；
    /// 4. 加载状态时主文件读不出则回退 .bak；两者都读不出时不据此删除产物；
    /// 5. 跨进程用命名互斥体串行化「开始任务 / 结束任务 / 启动恢复」三段临界区；
    /// 6. 恢复时按锁中的 PID 和可用的进程启动时间判定存活；判为存活时跳过产物清理，
    ///    避免第二个实例启动时误删第一个实例正在写入的任务目录。
    ///
    /// 正常收尾由 active 转 done；崩溃恢复可先写 cleaning。复核 done 后可尝试摘除匹配标记、清锁；done 不证明交付。
    /// </summary>
    public static class TaskStateService
    {
        private const string StateFileName = "TaskState.json";
        private const string StateBackupFileName = "TaskState.json.bak";
        private const string LockFileName = "job.lock";

        /// <summary>
        /// 产物目录里的**所有权标记**文件名（BUG-04）。
        ///
        /// 它用于核对产物目录与任务 JobId 的关联，而不是靠
        /// 「目录名长得像」来猜。任务收尾时会尝试移除匹配标记，
        /// 但崩溃或移除失败都可能留下标记；
        /// 不能据此认定目录内所有文件都属于本任务。
        /// </summary>
        private const string OwnerMarkerFileName = ".auto7z-owner";

        private const string JobIdKey = "JobId";
        private const string JobStateKey = "JobState";
        private const string JobOutputDirKey = "JobOutputDir";
        private const string JobStartedAtKey = "JobStartedAt";
        private const string JobArchiveFormatKey = "JobArchiveFormat";
        private const string JobOperationKey = "JobOperation";
        private const string ChildReceiptKey = "SevenZipChild";

        private const string StateActive = "active";
        private const string StateCleaning = "cleaning";
        private const string StateDone = "done";

        /// <summary>
        /// 任务收尾等待写入闸的总预算（毫秒），见 <see cref="MarkTaskFinished"/>。
        ///
        /// 取值要同时满足两边：
        ///   · **足够长**：跨过常见的日志 I/O 抖动（磁盘忙、杀软扫描、网络盘瞬时阻塞）
        ///     以及搬迁复制阶段的正常耗时。低于这个量级，「收尾被丢弃」仍会发生。
        ///   · **足够短**：任务结束不该让用户明显等待。3 秒在任务结束这个时点上
        ///     用户基本察觉不到，而又远大于 100ms 这样的抖动。
        ///
        /// 超预算只说明本次未取到闸：向原登记对象发出收尾请求，不越闸改盘。
        /// 进程退出后，后续恢复仍取决于锁、状态和产物判定（见 MarkTaskFinished）。
        /// </summary>
        private const int FinishGateBudgetMs = 3000;

        /// <summary>
        /// 崩溃残留目录的删除总预算（毫秒）。
        ///
        /// 取值要同时满足两边：
        ///   · **足够长**：强杀之后 Windows 回收文件句柄、7z 子进程被终止后释放句柄，
        ///     都可能超过 1 秒（分卷越大、磁盘越忙越明显）。早先固定 5×200ms=1s，
        ///     预算耗尽就放弃，于是残留目录会一直留在盘上 —— 而用户往往不会再次崩溃，
        ///     也就再没有第二次清理机会。
        ///   · **足够短**：这段等待发生在**启动路径**上，用户正等着窗口出来。
        ///
        /// 10 秒是决定是否继续退避重试的阈值；单次等待和删除操作可能使总耗时超过该值。
        /// </summary>
        private const int DeleteRetryBudgetMs = 10000;
        private const int ArchiveRecheckDelayMs = 500;
        private const int StateMutexWaitMs = 1000;
        private const int MaxOwnedLockBytes = 1024;
        private const uint ReadDeleteAccess = FileSystemHelper.GenericRead | FileSystemHelper.DeleteAccess;

        /// <summary>等待写入闸时每次重试之间的退让时间（毫秒）。</summary>
        private const int FinishGateRetrySleepMs = 5;

        /// <summary>
        /// 收尾路径抢状态互斥体的尝试次数（每次 WaitOne 超时设为 1000ms，最多 5 次，另计重试间退让）。
        ///
        /// **为什么收尾不能被一次竞争挡住**：收尾失败时磁盘上可能留下
        /// 「state=active + job.lock + 产物目录里的 .auto7z-owner」——
        /// 正是下次启动眼里的「标准崩溃现场」。若产物被误判为残缺且符合清理条件，
        /// 一份**已经成功交付**的产物和混入目录的其他文件都可能被误删。
        ///
        /// 竞争来源是真实存在的：另一个实例的 CleanupStaleTask 在持锁期间
        /// 可能要等已登记的孤儿进程释放文件句柄，再做完整性判定，
        /// 持锁时间远超一次 WaitOne。
        /// </summary>
        private const int FinishMutexRetryCount = 5;

        /// <summary>收尾重试互斥体时每次之间的退让时间（毫秒）。</summary>
        private const int FinishMutexRetrySleepMs = 50;

        // 跨进程命名互斥体：串行化「开始/结束/恢复」三段，防止两个进程同时读写状态文件。
        private const string MutexName = @"Local\Auto7z_TaskState";

        private static readonly UTF8Encoding _utf8NoBom = new UTF8Encoding(false);

        /// <summary>
        /// **本进程当前登记的任务**，包含原锁凭据、产物目录及发布和收尾状态；无登记时为 null。
        ///
        /// 存在的理由是一条真实的数据丢失路径：`MarkTaskFinished` 没有参数，
        /// 旧实现只能从状态文件里读出「产物目录」再清状态、删标记、删锁。
        /// 而程序允许两个实例并存（`App.xaml.cs` 里交接失败时第二实例会自己接着跑），
        /// 第二实例的 `MarkTaskStarted` 在 `job.lock` 的 CREATE_NEW 处失败 → 它全程没有自己的状态，
        /// 但它收尾时读到的却是**第一个实例**的 active 状态：
        /// 于是它删掉第一个（仍在跑的）任务的 `.auto7z-owner`、把状态改写成 done、删掉对方的锁。
        /// 之后第一个实例若崩溃，其残留目录既无锁也无标记 —— 恢复侧只能保守清理，
        /// 那份残片永远清不掉；反过来，标记被外人删掉也可能让恢复误删别人的目录。
        ///
        /// 现在凭原登记收尾：首次提交 done 前核对原锁和 active 主件；未发布 active 时只尝试撤原锁，已发布 done 时复核原锁和清空后的主件。
        /// </summary>
        private static volatile RegisteredJob _currentJob;
        private static string CurrentContextJobId => _currentJob?.Owner.JobId;

        // ExecuteTask 在实际工作线程内同步执行。作用域不随 ExecutionContext 流向其它线程；
        // 同线程嵌套执行时保存上一层，不能让未登记的内层 finally 拾取外层或其它 VM 的任务。
        [ThreadStatic] private static TaskFinishScope _finishScope;

        internal sealed class TaskFinishScope : IDisposable
        {
            private readonly TaskFinishScope _previous = _finishScope;
            private RegisteredJob _registered;

            internal TaskFinishScope() { _finishScope = this; }
            internal void CaptureRegistration() { _registered = _currentJob; }
            internal bool OwnsCurrentJob => _registered != null && _registered == _currentJob;
            internal void Finish() { TryFinishTask(_registered); }
            public void Dispose() { _finishScope = _previous; }
        }

        // 登记与提交均在状态互斥体内。只有实际进入收尾（或登记失败）才允许重试；
        // 闸/互斥体超时时也只向原对象单向发布请求，绝不能把请求转给后来的任务。
        private sealed class RegisteredJob
        {
            public readonly JobLockSnapshot Owner;
            public readonly string OutputDirectory;
            public readonly bool HasFinishScope = _finishScope != null;
            public readonly int RegistrationThread = Thread.CurrentThread.ManagedThreadId;
            public volatile bool ActivePublished;
            public volatile bool FinishRequested;
            public bool DonePublished;
            public bool Recovered;

            public RegisteredJob(JobLockSnapshot owner, string outputDirectory)
            {
                Owner = owner;
                OutputDirectory = outputDirectory;
            }
        }

        private static string ActiveJobId
        {
            get
            {
                var job = _currentJob;
                return job == null || !job.ActivePublished || job.FinishRequested ? null : job.Owner.JobId;
            }
        }

        // 仅在持有状态互斥体时访问。锁删除可能被短暂占用，保留本进程已写完 done 的凭据。
        private static JobLockSnapshot _finishedLock;

        private static string StateFilePath => Path.Combine(AppPaths.DataDirectory, StateFileName);
        private static string BackupFilePath => Path.Combine(AppPaths.DataDirectory, StateBackupFileName);
        private static string LockFilePath => Path.Combine(AppPaths.DataDirectory, LockFileName);

        #region 对外接口

        /// <summary>任务开始前尝试独占建锁、发布 active 并建立所有权标记。</summary>
        /// <param name="outputDirectory">本任务的产物目录，异常退出后按恢复条件判断是否清理。</param>
        public static void MarkTaskStarted(string outputDirectory)
        {
            MarkTaskStartedWithFormat(outputDirectory, string.Empty, string.Empty);
        }
        /// <summary>按归档格式和操作类型尝试登记任务；此兼容入口不返回登记结果。</summary>
        public static void MarkTaskStartedWithFormat(string outputDirectory, string archiveFormat, string operation)
        {
            // 保留原入口供既有调用方/反射探针兼容；产品处理路径使用 Try 版本并检查结果。
            TryMarkTaskStartedWithFormat(outputDirectory, archiveFormat, operation);
        }

        /// <summary>
        /// 为一个产物目录建立崩溃保护。返回 false 时调用方必须拒绝开始处理。
        /// </summary>
        public static bool TryMarkTaskStartedWithFormat(string outputDirectory, string archiveFormat, string operation)
        {
            return TryRegisterTask(outputDirectory, archiveFormat, operation, null);
        }

        internal static bool TryRegisterTask(string outputDirectory, string archiveFormat, string operation, string archiveName)
        {
            return TryRegisterTaskCore(outputDirectory, archiveFormat, operation, archiveName, false);
        }

        internal static bool TryRegisterExtraction(string outputDirectory, string archiveFormat)
        {
            return TryRegisterTaskCore(outputDirectory, archiveFormat, "Extract", null, true);
        }

        private static bool TryRegisterTaskCore(string outputDirectory, string archiveFormat, string operation,
            string archiveName, bool newExtraction)
        {
            if (archiveName != null && (operation != "Compress" || !IsValidPlan(archiveName)
                || Directory.Exists(outputDirectory))) return false;
            if (string.IsNullOrWhiteSpace(outputDirectory)) return false;

            // 先取写入闸，并把恢复、锁、状态与 owner 标记建立整体罩住。
            if (!MigrationGate.TryEnterWrite())
            {
                LogService_Write(
                    "数据目录搬迁期间无法建立任务崩溃保护，已拒绝启动任务：" + outputDirectory,
                    LogService.ErrorLevel.Warning);
                return false;
            }

            RegisteredJob registering = null;
            IDisposable extractionPin = null;

            try
            {
                using (var mutex = AcquireMutex())
                {
                    if (mutex == null)
                    {
                        LogService_Write(
                            "未能取得状态互斥体，已拒绝启动任务（未建立崩溃保护）：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        return false;
                    }

                    // 在恢复和创建任何保护对象之前检查两侧的现存祖先。创建点仍要重核，
                    // 不能先穿过联接留下锁/标记，再指望收尾时能安全地摘掉它们。
                    string root = AppPaths.DataDirectory;
                    if (!StatePathsSafe(root) || !FileSystemHelper.IsWithinFilesystemBoundary(LockFilePath, root)
                        || !FileSystemHelper.IsWithinFilesystemBoundary(OwnerMarkerPath(outputDirectory), outputDirectory))
                    {
                        LogService_Write("无法核实任务保护路径，已拒绝启动任务", LogService.ErrorLevel.Warning);
                        return false;
                    }

                    // 解压目标若已占用，连恢复也不在本次登记中触发。此检查不能代替后面的独占创建。
                    if (newExtraction && !ConfirmedMissing(outputDirectory)) return false;

                    // 活动任务不能因重复登记而提前结束。尚未确认收尾时也不能退回通用崩溃恢复，
                    // 否则换锁、缺锁或 PID 时间不符可能被当成过期任务清理。
                    var previous = _currentJob;
                    if (previous != null && (!previous.FinishRequested || !TryCommitPendingFinish(previous)))
                    {
                        LogService_Write(previous.FinishRequested
                            ? "上一任务收尾尚未确认，已拒绝启动新任务；请检查 job.lock 和任务状态后重试"
                            : "本进程任务仍在进行，已拒绝重复登记", LogService.ErrorLevel.Warning);
                        return false;
                    }

                    RecoverUnderLock();
                    if (!TryCreateLock(out JobLockSnapshot owner))
                    {
                        LogService_Write(
                            "未能建立 job.lock，已拒绝启动任务（锁可能仍被活动或待清理任务占用）："
                            + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        return false;
                    }

                    _finishedLock = null;
                    registering = new RegisteredJob(owner, outputDirectory);
                    _currentJob = registering;
                    // 持互斥体，在发布 active 前绑定；登记中途失败也只重试本次实际建立的凭据。
                    _finishScope?.CaptureRegistration();
                    string jobId = owner.JobId;

                    // 真实解压在发布 active 前独占创建末级目录。冲突时只能撤回本次锁，
                    // 不能把别人的目录记成可恢复的产物，也不能清理原目录（即使为空）。
                    if (newExtraction)
                    {
                        using (DataFileGuard.PinExistingDirectory(FileSystemHelper.GetDirectoryNameLongPathSafe(outputDirectory)))
                        {
                            if (!CreateDirectoryW(outputDirectory, IntPtr.Zero))
                                throw new IOException("无法独占创建解压目录");
                            extractionPin = DataFileGuard.PinExistingDirectory(outputDirectory);
                        }
                        if (Directory.GetFileSystemEntries(outputDirectory).Length != 0)
                            throw new IOException("新建解压目录已被占用");
                    }

                    // 发布 active 后写归属标记。压缩和兼容入口仍由 WriteOwnerMarker 建目录。
                    registering.ActivePublished = WriteState(StateActive, jobId, outputDirectory, owner.JobStartedAt,
                        archiveFormat, operation);
                    if (!registering.ActivePublished || !MatchesActiveState(registering))
                    {
                        LogService_Write(
                            "任务状态未能持久化，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        registering.FinishRequested = true;
                        if (!registering.ActivePublished) TryCommitPendingFinish(registering);
                        return false;
                    }

                    if (!WriteOwnerMarker(outputDirectory, jobId, archiveName))
                    {
                        LogService_Write(
                            "所有权标记未能持久化，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        // 发布 active 后须提交并复核 done 才尝试撤锁；未确认时保留登记凭据，
                        // 供外层 finally 或下次登记前重试，不假定盘上仍是 active。
                        registering.FinishRequested = true;
                        if (TryCommitPendingFinish(registering) && !newExtraction)
                            TryDeleteEmptyGeneratedDirectory(outputDirectory);
                        return false;
                    }
                    if (!HasOwnerMarker(outputDirectory, jobId))
                    {
                        LogService_Write(
                            "所有权标记写入后复核失败，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        registering.FinishRequested = true;
                        return false;
                    }
                }

                // 仅当程序启动时创建看门狗进程失败，才在首次实建任务后补试一次。
                WatchdogLauncher.RetryIfNeeded();
                return true;
            }
            catch (Exception ex)
            {
                // 还未发布 active 时只回滚本次完整锁；发布后须经过正常的收尾确认。
                if (registering != null)
                {
                    registering.FinishRequested = true;
                    try
                    {
                        using (var mutex = AcquireMutex())
                        {
                            if (mutex == null)
                            {
                                LogService_Write(
                                    "登记失败后无法取得状态互斥体，保留本次锁与状态供收尾/恢复重试：" + outputDirectory,
                                    LogService.ErrorLevel.Warning);
                            }
                            else if (_currentJob == registering)
                            {
                                if (TryCommitPendingFinish(registering) && registering.ActivePublished && !newExtraction)
                                    TryDeleteEmptyGeneratedDirectory(outputDirectory);
                            }
                        }
                    }
                    catch
                    {
                        // 回滚条件无法确认时保留磁盘证据，拒绝继续处理。
                    }
                }

                LogService_Write(
                    "任务崩溃保护建立失败，已拒绝启动任务：" + outputDirectory + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
                return false;
            }
            finally
            {
                extractionPin?.Dispose();
                MigrationGate.ExitWrite();
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr security);

        private static bool IsPersistedJob(string jobId, string stateName, string outputDirectory)
        {
            Dictionary<string, string> state = LoadState();
            return state != null
                && string.Equals(GetValue(state, JobIdKey) ?? string.Empty, jobId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(GetValue(state, JobStateKey) ?? string.Empty, stateName ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(GetValue(state, JobOutputDirKey) ?? string.Empty, outputDirectory ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static void TryMarkRecoveredJobDoneAndReleaseLock(string outputDirectory, string jobId,
            bool removeOwnerMarker = false)
        {
            if (string.IsNullOrEmpty(jobId) || !string.Equals(ReadJobLock()?.JobId, jobId, StringComparison.Ordinal))
            {
                LogService_Write("崩溃恢复：任务锁未匹配或无法核实，未提交 done，未尝试解锁", LogService.ErrorLevel.Warning);
                return;
            }
            bool published;
            try
            {
                published = WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
            }
            catch
            {
                LogService_Write("崩溃恢复：done 写入异常，未尝试解锁", LogService.ErrorLevel.Warning);
                throw;
            }
            // 复核沿用原有的加载规则（可能回退到备份），不能据此声称已提交新一代主件。
            string commit = published ? "本次已写入 done" : "本次未新写 done";
            if (!IsPersistedJob(string.Empty, StateDone, string.Empty))
            {
                LogService_Write("崩溃恢复：" + commit + "；done 复核未通过，未尝试解锁", LogService.ErrorLevel.Warning);
                return;
            }

            // 状态收敛不等于自动取得目录所有权。完整归档/安全保留都只能删除与原任务 JobId 一致的标记。
            if (removeOwnerMarker && HasOwnerMarker(outputDirectory, jobId))
                RemoveOwnerMarker(outputDirectory, jobId);
            string lockResult = !string.Equals(ReadJobLock()?.JobId, jobId, StringComparison.Ordinal)
                ? "任务锁复核未通过，未尝试解锁" : TryDeleteLock();
            LogService_Write("崩溃恢复：" + commit + "；done 复核通过；" + lockResult, LogService.ErrorLevel.Warning);
        }

        private static void TryDeleteEmptyGeneratedDirectory(string outputDirectory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(outputDirectory)) return;
                string name = Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!FileSystemHelper.IsGeneratedFolderName(name)) return;
                if (FileSystemHelper.ExistsAsReparsePoint(outputDirectory)
                    || FileSystemHelper.HasReparsePointAncestor(outputDirectory)) return;

                // 只删空壳；标记创建失败时不能假定现存同名文件属于本任务。
                if (Directory.Exists(outputDirectory)
                    && Directory.GetFileSystemEntries(outputDirectory).Length == 0)
                    Directory.Delete(outputDirectory, false);
            }
            catch
            {
                // 登记失败时不会启动任务；不能安全删除的目录留待人工确认。
            }
        }

        #endregion
        #region 收尾前置：搬迁闸与互斥体
        /// <summary>任务结束（成功/失败/取消）后请求收尾；已发布的任务须提交并复核 done 后才尝试撤锁。</summary>
        public static void MarkTaskFinished()
        {
            if (_finishScope != null)
            {
                _finishScope.Finish();
                return;
            }

            // 保留无作用域调用方及正常待提交重试；不能从域外提前结束正在执行的 VM 任务。
            var job = _currentJob;
            if (job != null && (!job.HasFinishScope || job.FinishRequested)) TryFinishTask(job);
        }

        // 登记成功时绑定原对象；摘要期间可能已有另一个任务登记，两层 finally 都只能重试这一份。
        internal sealed class CompressionFinish
        {
            private readonly RegisteredJob _job;

            internal CompressionFinish(string outputDirectory)
            {
                var job = _currentJob;
                if (job != null && job.OutputDirectory == outputDirectory && job.ActivePublished && !job.FinishRequested)
                    _job = job;
            }

            internal bool TryFinishBeforeChecksum() => TryFinishTask(_job, beforeChecksum: true);

            internal void Retry()
            {
                if (_job != null && _job.FinishRequested) TryFinishTask(_job);
            }
        }

        private static bool TryFinishTask(RegisteredJob job, bool beforeChecksum = false)
        {
            if (job == null || job != _currentJob) return false;

            // **收尾必须收敛，不能因为一次 100ms 的锁竞争就永久放弃。**（P1-B）
            //
            // 这里有两个互相拉扯的要求，两个都不能丢：
            //
            //   ① 拿不到闸时**不能**去改状态与锁（P1-1，RC 阻断项）
            //      搬迁持闸时，TaskState.json 与 job.lock 都属于「正在被搬走的那棵树」。
            //      此时删锁可能留下「active + 无锁」或「锁已被复制走」的假现场，
            //      干扰后续恢复；缺锁时不会据 active 删除产物。
            //
            //   ② 也不能「试一次就拿不到、直接 return」（P1-B）
            //      LogService.WriteLog 在持读锁期间做目录创建 / 打开 / 写入 / 关闭。
            //      若只试一次，磁盘或网络路径短暂卡顿超过 100ms 就可能让收尾被丢弃：
            //      状态停在 active、锁还在、而 PID 随后退出 —— 下次启动
            //      时这组状态可能被视为「崩溃残留」现场，进入产物判定。
            //      一旦误判为残缺且符合清理条件，**已经成功完成**的任务产物也可能被删。
            //
            // 解法：**有界重试**。不是无限等（那会拖住 UI 线程、也可能永远等不到），
            // 而是在一个明确的时间预算内反复尝试，取闸后再尝试取得状态互斥体并核对凭据。
            //
            // 预算取 <see cref="FinishGateBudgetMs"/>：足够跨过常见的日志 I/O 抖动
            // 与搬迁的复制阶段，又不至于让任务结束明显卡顿。
            // 超预算仍未取到闸时，只向原登记对象发布收尾请求，不动磁盘状态与锁。
            // 后续可在本进程重试；进程退出后，RecoverUnderLock 按磁盘证据处理。
            // 所有权标记并非逐文件证明，不能保证误判为残缺时不会误删。
            bool entered = false;

            // 用 Stopwatch 而不是 Environment.TickCount64：
            // .NET Framework 4.7.2 的 Environment 没有 TickCount64（那是 .NET Core 2.0+ 才有）。
            // Stopwatch 单调递增、不受系统时间调整影响，正是这里需要的。
            var budget = System.Diagnostics.Stopwatch.StartNew();

            while (true)
            {
                if (MigrationGate.TryEnterWrite())
                {
                    entered = true;
                    break;
                }

                // 本线程正在搬迁（_suspendDepth > 0）：等下去只会自己等自己，
                // 立即放弃。这是 TryEnterWrite 返回 false 的另一种原因，
                // 与「别人持闸」必须区别对待。
                if (MigrationGate.IsWritingByCurrentThread)
                {
                    job.FinishRequested = true;
                    return false;
                }

                if (budget.ElapsedMilliseconds >= FinishGateBudgetMs) break;

                // 短暂退让后重试。5ms 足以让出 CPU，又不会让重试次数膨胀。
                Thread.Sleep(FinishGateRetrySleepMs);
            }

            if (!entered)
            {
                // 预算耗尽：只更新原对象的内存请求，不越闸改盘（见上面 ①）。
                // 此处不写日志，日志写入同样要取闸。
                job.FinishRequested = true;
                return false;
            }

        #endregion
        #region 状态收敛与降级
            try
            {
                using (var mutex = AcquireMutex(immediate: false, retries: FinishMutexRetryCount))
                {
                    if (mutex != null)
                    {
                        if (_currentJob != job) return false;
                        bool fresh = job.ActivePublished && !job.FinishRequested && !job.Recovered && !job.DonePublished;
                        job.FinishRequested = true;
                        if (beforeChecksum && (!fresh || !HasOwnerMarker(job.OutputDirectory, job.Owner.JobId)
                            || FileSystemHelper.HasReparsePointAncestor(StateFilePath)
                            || GetValue(TryParse(StateFilePath), JobOperationKey) != "Compress")) return false;
                        if (!TryCommitPendingFinish(job))
                        {
                            LogService_Write("任务收尾未能确认锁身份或状态，保留凭据供重试", LogService.ErrorLevel.Warning);
                            return false;
                        }
                        // 普通收尾允许摘标或解锁暂未成功；只有确认本代已提交、原锁及标记已退才放行摘要。
                        return !beforeChecksum || (job.DonePublished && _finishedLock == null
                            && ConfirmedMissing(LockFilePath) && ConfirmedMissing(OwnerMarkerPath(job.OutputDirectory)));
                    }
                    // **拿不到互斥体时不能什么都不做。**
                    //
                    // 早先这里直接 return，磁盘上留下的是
                    //   TaskState.json = active、job.lock 在、产物目录里 .auto7z-owner 在
                    // —— 正是下次启动眼里的「标准崩溃现场」，
                    // 于是一份**已经成功交付**的产物会被 DeleteOutputDirectory 精确删掉。
                    //
                    // 退而求其次：核对原锁、active 主件和标记后只尝试摘标。仍保留内存请求，
                    // 可在外层 finally 或登记前重试；崩溃恢复确认缺标时仍可能按顶层文件名清理。
                    job.FinishRequested = true;
                    DetachOwnershipMarkerForCurrentJob(job);
                }
            }
            catch (Exception ex)
            {
                job.FinishRequested = true;
                LogService_Write("任务收尾异常，保留未确认的凭据供重试；退出后将按磁盘状态恢复：" + ex.Message,
                    LogService.ErrorLevel.Warning);
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
            return false;
        }

        private static bool ConfirmedMissing(string path)
        {
            if (FileSystemHelper.HasReparsePointAncestor(path)) return false;
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return true; }
            return false;
        }

        // 本进程登记任务的收尾复核只以主文件为准：旧 .bak 中也可能正好有 active，或上一次空 JobId 的 done。
        private static bool MatchesActiveState(RegisteredJob job)
        {
            if (FileSystemHelper.HasReparsePointAncestor(StateFilePath)) return false;
            var state = TryParse(StateFilePath);
            return GetValue(state, JobStateKey) == StateActive
                && GetValue(state, JobIdKey) == job.Owner.JobId
                && GetValue(state, JobStartedAtKey) == job.Owner.JobStartedAt
                && GetValue(state, JobOutputDirKey) == job.OutputDirectory;
        }

        private static bool IsClearedPrimary(string expectedState)
        {
            if (FileSystemHelper.HasReparsePointAncestor(StateFilePath)) return false;
            var state = TryParse(StateFilePath);
            return GetValue(state, JobStateKey) == expectedState && GetValue(state, JobIdKey) == string.Empty
                && GetValue(state, JobStartedAtKey) == string.Empty && GetValue(state, JobOutputDirKey) == string.Empty;
        }

        // 持写入闸 + 状态互斥体调用。凭据来自 CREATE_NEW 时实际写出的四行，不从重试时的盘面补造。
        private static bool TryCommitPendingFinish(RegisteredJob job)
        {
            if (job != _currentJob || !job.FinishRequested) return false;
            // 已建锁但 active 没有发布，登记没有启动任何工作。撤锁失败也要保留重试凭据。
            if (!job.ActivePublished)
            {
                if (!TryReleaseOwnedLock(job.Owner)) return false;
                _currentJob = null;
                return true;
            }
            if (job.Recovered)
            {
                // 本进程显式恢复过的过期任务：不再写状态、删锁或碰交付目录。
                _currentJob = null;
                return true;
            }

            try { return CommitPublishedJob(job); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                LogService_Write("任务收尾读写失败，保留凭据供重试：" + ex.Message, LogService.ErrorLevel.Warning);
                return false;
            }
        }

        private static bool CommitPublishedJob(RegisteredJob job)
        {
            if (FileSystemHelper.HasReparsePointAncestor(LockFilePath)) return false;
            // 提交期间拒绝换写/删除，但允许已有只读者；后者可能暂时阻止最后的解锁。
            using (var file = File.Open(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!MatchesOwnedLock(file, job.Owner)) return false;
                if (!job.DonePublished)
                {
                    if (!MatchesActiveState(job) || FileSystemHelper.HasReparsePointAncestor(BackupFilePath)) return false;
                    job.DonePublished = WriteState(StateDone, string.Empty, string.Empty, string.Empty);
                }
                // 已替换主文件但回读暂不可用：保留发布凭据，下次只复核，不靠匿名 done 猜测归属。
                if (!job.DonePublished || !IsClearedPrimary(StateDone)) return false;

                _finishedLock = job.Owner;
                _currentJob = null;
                if (HasOwnerMarker(job.OutputDirectory, job.Owner.JobId))
                    RemoveOwnerMarker(job.OutputDirectory, job.Owner.JobId);
            }
            if (TryReleaseOwnedLock(job.Owner)) _finishedLock = null;
            return true;
        }

        /// <summary>
        /// 收尾未能拿到互斥体时的降级处理：核验后**只**尝试摘掉本进程那个任务的所有权标记。
        ///
        /// 为什么不退一步去写状态：状态文件的写入同样要互斥体保护，
        /// 拿不到就写可能与其他提交冲突。而标记只是一个「归属证据」文件，
        /// 删它是幂等的、也不改变任务本身的状态。
        ///
        /// 这一步用于降低收尾中断后整目录误删的风险；即使成功摘标，
        /// 恢复判为残缺且确认缺标时仍可能按顶层文件名清理。
        /// </summary>
        #endregion
        #region 收尾降级：摘除所有权标记
        private static void DetachOwnershipMarkerForCurrentJob(RegisteredJob job)
        {
            try
            {
                if (_currentJob != job || FileSystemHelper.HasReparsePointAncestor(LockFilePath)) return;
                using (var file = File.Open(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!MatchesOwnedLock(file, job.Owner) || !MatchesActiveState(job)
                        || !HasOwnerMarker(job.OutputDirectory, job.Owner.JobId)) return;
                    RemoveOwnerMarker(job.OutputDirectory, job.Owner.JobId);
                }

                // 摘标是尽力而为；即使成功，也不能保证下次恢复不清理匹配的残片。
                LogService_Write("任务收尾未能取得状态互斥体：已尝试摘除所有权标记，未能确认收尾；"
                    + "请人工核查产物，缺标时仍可能按顶层文件名清理匹配项",
                    LogService.ErrorLevel.Warning);
            }
            catch
            {
                // 降级路径失败时保留收尾请求，不在这里改写任务状态。
            }
        }

        /// <summary>
        /// 启动时调用：检查上次是否有未完成任务，按恢复条件处理残留产物。
        /// 先尝试取得互斥体，拿不到则跳过本次恢复。
        /// </summary>
        #endregion
        #region 启动入口：检查并清理上次残留
        public static void CleanupStaleTask()
        {
            try
            {
                using (var mutex = AcquireMutex(immediate: true))
                {
                    if (mutex == null)
                    {
                        // 未取得互斥体，跳过恢复以避免与其他操作竞争；
                        // 尝试记录「这次没做恢复」，便于用户排查残留。
                        LogService_Write(
                            "另一个实例正在运行，本次启动跳过崩溃残留恢复（残留目录留待下次启动处理）",
                            LogService.ErrorLevel.Info);
                        return;
                    }

                    // 显式恢复不能接管本进程尚待提交的任务。若登记期间盘面 PID 已变，
                    // 仅当该 PID 确定不存在且仍是同一任务时允许按既有过期锁规则收敛。
                    var job = _currentJob;
                    if (job != null)
                    {
                        if (job.FinishRequested || !job.ActivePublished) return;
                        var owner = ReadJobLock();
                        if (owner == null || owner.Pid == job.Owner.Pid
                            || owner.JobId != job.Owner.JobId || owner.JobStartedAt != job.Owner.JobStartedAt
                            || IsSameProcessAlive(owner.Pid, string.Empty) != false || !MatchesActiveState(job)) return;
                    }
                    RecoverUnderLock();
                    if (job != null && (IsClearedPrimary(StateDone) || IsClearedPrimary(string.Empty)))
                    {
                        try { File.GetAttributes(LockFilePath); }
                        catch (FileNotFoundException) { job.Recovered = true; }
                    }
                }
            }
            catch (Exception ex)
            {
                // 清理失败不阻断启动：残留目录只是占点空间，不该让程序起不来。
                // **但必须留痕**：恢复流程本身出错意味着「该清的没清」，
                // 而残留目录里可能就是用户以为已经丢失的那批产物。
                LogService_Write(
                    "崩溃残留恢复流程异常终止，本次未完成收敛：" + ex.Message,
                    LogService.ErrorLevel.Warning);
            }
        }

        #endregion

        #region 锁与进程存活判定

        /// <summary>恢复流程的完整实现，按「锁文件是否存在 → JSON 是否可信 → 状态」逐级判定。</summary>
        private static void RecoverUnderLock()
        {
            CleanupStaleTempFiles();
            bool lockExists;
            try
            {
                var attributes = File.GetAttributes(LockFilePath);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return;
                lockExists = true;
            }
            catch (FileNotFoundException)
            {
                lockExists = false;
            }
            catch (DirectoryNotFoundException)
            {
                lockExists = false;
            }
            catch
            {
                LogService_Write("无法确认任务锁是否存在，暂不恢复", LogService.ErrorLevel.Warning);
                return;
            }
            if (!lockExists && _finishedLock != null)
            {
                // 已确认提交且锁确实不在，不能再凭旧备份清状态。
                _finishedLock = null;
                return;
            }
            Dictionary<string, string> state = LoadState();

            string jobId = GetValue(state, JobIdKey);
            string jobState = GetValue(state, JobStateKey);
            string outputDir = GetValue(state, JobOutputDirKey);

            // **锁探测后，进入状态分流前尝试记录起点。**
            //
            // 现场反馈里最难查的一点是「整个过程没有任何日志」：用户只知道残留还在，
            // 却分不清是「恢复没跑」「判定失败」还是「删除被拒」。
            // 锁探测阶段可能提前返回；走到这里后能否留下这条记录
            // 还取决于日志级别和写入结果。
            //
            // 级别用 Info：正常启动没有残留时也会尝试记录，不该污染问题日志。
            LogService_Write(
                "崩溃恢复开始：lock=" + (lockExists ? "在" : "不在")
                + "，state=" + (string.IsNullOrEmpty(jobState) ? "(空)" : jobState)
                + "，jobId=" + (string.IsNullOrEmpty(jobId) ? "(空)" : jobId)
                + "，产物目录=" + (string.IsNullOrEmpty(outputDir) ? "(空)" : outputDir),
                LogService.ErrorLevel.Info);

            // —— 锁不存在 ——
            if (!lockExists)
            {
                if (jobState == StateActive || jobState == StateCleaning)
                {
                    // 有 active/cleaning 状态却未检出锁：无法交叉验证任务归属。
                    // 不删产物，只尝试清空 job 并记一条告警。
                    LogService_Write("任务状态异常：有未完成任务标记但锁文件缺失，尝试清空状态、保留磁盘文件", LogService.ErrorLevel.Warning);
                    ClearJob();
                    return;
                }

                // 其它状态（包括空或 done）：仅当 jobId 非空时尝试清空状态，不删状态文件。
                if (!string.IsNullOrEmpty(jobId)) ClearJob();
                return;
            }

            // —— 锁存在 ——
            // 不能把读锁失败等同于锁内容缺失，更不能据此撤掉可能仍在使用的锁。
            var jobLock = ReadJobLock();
            if (jobLock == null)
            {
                LogService_Write("崩溃恢复：无法读取 job.lock，保留锁、状态与产物，稍后重试", LogService.ErrorLevel.Warning);
                return;
            }

            string lockJobId = jobLock.JobId;
            int lockPid = jobLock.Pid;
            string lockStartTime = jobLock.ProcessStartTime;

            // GUI 进程仍存活时，不能仅凭 done 或 PID 清锁。必须与本进程完成时的整份凭据相符。
            // 只重试释放锁，不再接触已交付的产物。其他任务仍按下面的存活规则处理。
            var finished = _finishedLock;
            if (finished != null && CurrentContextJobId == null)
            {
                // 即使时间不符也不能落入下方「PID 已重用」的过期清理分支。
                if (IsClearedPrimary(StateDone) && TryReleaseOwnedLock(finished)) _finishedLock = null;
                return;
            }

            // 一次查询区分存活、已退出、无法确认。未知身份不能授权清理。
            bool? alive = IsSameProcessAlive(lockPid, lockStartTime);
            if (alive == true)
            {
                // 按锁中进程身份判为存活：保留任务锁、状态和产物。
                //
                // **留痕（Info）**：这条分支以前完全静默。当用户报告「残留没被清理」时，
                // 「锁里的进程被判定为还活着」与「根本没走到清理」在日志上看起来一模一样。
                // 有这条记录即可区分；例如旧锁没有进程启动时间，PID 被重用时
                // 也可能把无关的进程判为仍存活的锁持有者。
                LogService_Write(
                    "崩溃恢复：锁文件里的进程仍存活（PID=" + lockPid
                    + "），判定为任务正在进行，本次跳过清理并保留产物目录："
                    + (string.IsNullOrEmpty(outputDir) ? "(未记录)" : outputDir),
                    LogService.ErrorLevel.Info);
                return;
            }

            if (!alive.HasValue)
            {
                // 损坏的启动时间不授权删文件；连 PID 是否空闲都不能证明时也不能放行新任务。
                if (lockPid > 0 && IsSameProcessAlive(lockPid, string.Empty) == false)
                    ConservativeCleanup("无法解析进程身份，已确认 PID 不存在");
                else
                    LogService_Write("无法确认任务身份，保留锁、状态与产物，请核对 job.lock", LogService.ErrorLevel.Warning);
                return;
            }

            // 主件与 .bak 均未读得状态：无法定位产物目录，保守清理（不删产物）。
            if (state == null)
            {
                ConservativeCleanup("状态文件与备份均损坏");
                return;
            }

            // jobId 缺失或与锁内容不一致：交叉验证失败，保守清理（不删产物）。
            if (string.IsNullOrWhiteSpace(jobId) || !string.Equals(jobId, lockJobId, StringComparison.Ordinal))
            {
                ConservativeCleanup("任务标识与锁文件不一致");
                return;
            }

            // state=done 是结案记录，不是交付证明。只尝试删锁，不动产物。
            if (jobState == StateDone)
            {
                LogService_Write(
                    "崩溃恢复：状态已是 done，不代表产物完整；只尝试清锁、不动产物"
                    + (string.IsNullOrEmpty(outputDir) ? string.Empty : "：" + outputDir),
                    LogService.ErrorLevel.Info);
                string lockResult = TryDeleteLock();
                LogService_Write("崩溃恢复：" + lockResult, LogService.ErrorLevel.Info);
                return;
            }

        #endregion
        #region 精确清理入口与完整性判定
            // state=active/cleaning 且产物目录有值：先核对接管条件，再按产物判定处理。
            if (jobState == StateActive || jobState == StateCleaning)
            {
                if (!string.IsNullOrWhiteSpace(outputDir))
                {
                    // 本进程仍有登记时不能把自己的活动任务当成过期任务；其余归属和
                    // 目录内容判定交给后续流程；仅恢复确缺标记时可降级按顶层文件名清理。
                    if (_currentJob != null)
                    {
                        RetainForReview(outputDir, jobId);
                        return;
                    }

                    if (!string.Equals(ReadJobLock()?.JobId, jobId, StringComparison.Ordinal)) return;
                    // 若需终止登记的子进程，先用 active 主件复核；备份、损坏或过期凭据不能授权终止。
                    if (!KillOrphanSevenZip(jobLock, state))
                    {
                        RetainForReview(outputDir, jobId);
                        return;
                    }

                    // 判定产物前尝试写入不带子进程回执的 cleaning；此处未检查返回值，不保证已发布。
                    WriteState(StateCleaning, jobId, outputDir, GetValue(state, JobStartedAtKey),
                        GetValue(state, JobArchiveFormatKey), GetValue(state, JobOperationKey));
                    CleanupConfirmedResidue(outputDir, jobLock, jobState,
                        GetValue(state, JobArchiveFormatKey) ?? string.Empty,
                        GetValue(state, JobOperationKey) ?? string.Empty,
                        GetValue(state, JobStartedAtKey) ?? string.Empty);
                    return;
                }

                // 产物目录为空/缺失：无法定位，保守清理。
                ConservativeCleanup("未记录产物目录");
                return;
            }

            // 未知状态：保守清理。
            ConservativeCleanup("未知任务状态：" + (jobState ?? "(空)"));
        }

        #endregion
        #region 确认残片后的处置
        // 身份/子进程安全门拒绝接管时，保留产物，不进入旧判删逻辑，仍尝试提交 done 和清锁。
        private static void RetainForReview(string outputDir, string jobId)
        {
            TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId);
            LogService_Write("崩溃恢复：保留产物供人工检查：" + outputDir, LogService.ErrorLevel.Warning);
        }

        // 仅描述审计时的快照。删除入口仍独立复核，日志不能为删除授权。
        private static string DescribeRecoveryMarker(string outputDir, string jobId)
        {
            if (HasOwnerMarker(outputDir, jobId)) return "标记匹配，复核通过后尝试整目录清理";
            try
            {
                if (FileSystemHelper.HasReparsePointAncestor(outputDir)) return "标记状态无法核实";
                File.GetAttributes(OwnerMarkerPath(outputDir));
                return "标记存在但不匹配或无法核实，不据此降级清理";
            }
            catch (FileNotFoundException) { return "未检出所有权标记，复核确缺时仅尝试顶层文件名清理"; }
            catch { return "标记状态无法核实，不据此降级清理"; }
        }

        // 通过进程检查后，在这里判定完整性；仅残缺时进入 2.5.8 原有判删逻辑。
        // 判定为 Incomplete 后不再要求恢复时重新生成额外收据；旧入口负责
        // owner 核对、确认缺标时的降级和空壳收敛；有标记但不匹配时不降级。
        private static void CleanupConfirmedResidue(string outputDir, JobLockSnapshot owner, string jobState,
            string archiveFormat, string operation, string startedAt)
        {
            string jobId = owner.JobId;
            ProductSetVerdict verdict = JudgeProductSet(outputDir, archiveFormat, operation);
            // 归档刚关闭时可能尚未完成重命名；初判残缺且不能排除归档候选时延迟复核。
            if (verdict == ProductSetVerdict.Incomplete && HasArchiveCandidate(outputDir))
            {
                Thread.Sleep(ArchiveRecheckDelayMs);
                verdict = JudgeProductSet(outputDir, archiveFormat, operation);
            }

            // 只补充崩溃恢复的保留证据；不改变原候选、普通失败/取消或后续清理授权。
            if (verdict == ProductSetVerdict.Incomplete && operation == "Compress")
            {
                verdict = ProtectRenamedArchive(outputDir, archiveFormat);
                if (verdict == ProductSetVerdict.Complete)
                    LogService_Write("崩溃恢复：发现无标准后缀但完整性测试通过的归档，保留产物目录",
                        LogService.ErrorLevel.Warning);
            }

            if (verdict == ProductSetVerdict.Complete)
            {
                LogService_Write(
                    "崩溃恢复：归档判定为完整，保留产物并尝试收尾（状态=" + jobState + "）：" + outputDir,
                    LogService.ErrorLevel.Warning);
                TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                return;
            }

            if (verdict == ProductSetVerdict.Unknown)
            {
                LogService_Write(
                    "崩溃恢复：无法判定产物是否完整（文件可能被其它程序占用或无权限），"
                    + "保留产物目录并尝试收尾；请人工检查该目录：" + outputDir,
                    LogService.ErrorLevel.Warning);
                TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                return;
            }

            // 保留本次复核与处置的关联号，目录作为末尾的诊断文本，不参与判定。
            string recoveryId = Guid.NewGuid().ToString("N");
            LogService_Write(
                "崩溃恢复：recoveryId=" + recoveryId + " stage=decision 产物判定为残缺，准备复核清理条件（状态="
                + jobState + "，锁存在且其进程已退出，" + DescribeRecoveryMarker(outputDir, jobId) + "）。 产物目录=" + outputDir,
                LogService.ErrorLevel.Warning);

            CleanupDisposition disposition = DeleteOutputDirectory(outputDir, jobId);
            // 未检出不证明删除成功；先记录产物处置，再独立记录状态和锁的结果。
            LogService_Write("崩溃恢复：recoveryId=" + recoveryId + " stage=outcome "
                + (disposition == CleanupDisposition.Deleted
                    ? "清理检查后未检出产物目录。"
                    : "产物目录保留或未清理完，请人工检查。") + " 产物目录=" + outputDir, LogService.ErrorLevel.Warning);
            TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
        }

        // 只有完整通过指定格式的 7z t 才提升为 Complete。任何查不清的新增候选都不进入删除。
        // 固定祖先与顶层普通文件，不跟随链接；先核对全部条目，再让 7z 接触可能有邻卷的目录。
        private static ProductSetVerdict ProtectRenamedArchive(string directory, string archiveFormat)
        {
            const int maxEntries = 128, maxTests = 2;
            var budget = Stopwatch.StartNew();
            var files = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!IsSafeOutput(directory) || !FileSystemHelper.IsGeneratedFolderName(Path.GetFileName(directory))
                    || !DataDirectoryMover.SupportsIdentity(directory)) return ProductSetVerdict.Unknown;
                using (DataFileGuard.PinExistingDirectory(directory))
                {
                    foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (files.Count >= maxEntries || budget.ElapsedMilliseconds >= ArchiveVerifier.RecoveryProbeBudgetMs
                            || files.ContainsKey(path) || (File.GetAttributes(path) & (FileAttributes.Directory
                                | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) return ProductSetVerdict.Unknown;
                        DataFileGuard.CheckPath(path, directory);
                        var handle = CreateFileW(path, FileSystemHelper.GenericRead, (uint)FileShare.Read, IntPtr.Zero,
                            FileSystemHelper.OpenExisting, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero);
                        try
                        {
                            DataFileGuard.CheckFile(path, directory, handle);
                            files.Add(path, new FileStream(handle, FileAccess.Read, 262));
                        }
                        catch { handle.Dispose(); throw; }
                    }

                    int tests = 0;
                    var result = ProductSetVerdict.Incomplete;
                    foreach (var entry in files)
                    {
                        if (budget.ElapsedMilliseconds >= ArchiveVerifier.RecoveryProbeBudgetMs) return ProductSetVerdict.Unknown;
                        string name = Path.GetFileName(entry.Key);
                        if (string.Equals(name, OwnerMarkerFileName, StringComparison.OrdinalIgnoreCase)
                            || HasArchiveExtension(name)) continue; // 含两步任务的 .tar 中间件，已走原判据。
                        if (HasVolumeSuffix(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                        {
                            // 不能用孤立卷或尚未发布的文件证明交付，也不因缺卷或纯暂存放行删除。
                            result = ProductSetVerdict.Unknown;
                            continue;
                        }

                        var file = entry.Value;
                        string magic = ArchiveFormatMap.ReadMagic(file);
                        if (magic == null || !HasArchiveExtension("." + magic)) continue;
                        if (magic == "tar" && string.Equals(archiveFormat, "Tar+Zstd", StringComparison.OrdinalIgnoreCase))
                        {
                            // 原名 .tar 已按旧判据排除。改名后不能确认是中间件还是另一份包，不认作成品。
                            result = ProductSetVerdict.Unknown;
                            continue;
                        }
                        if (++tests > maxTests || !GetFileInformationByHandle(file.SafeFileHandle, out TempFileInfo before))
                            return ProductSetVerdict.Unknown;
                        var integrity = ArchiveVerifier.CheckRenamedArchiveIntegrity(entry.Key, magic, budget);
                        DataFileGuard.CheckFile(entry.Key, directory, file.SafeFileHandle);
                        if (!GetFileInformationByHandle(file.SafeFileHandle, out TempFileInfo after)
                            || before.SizeLow != after.SizeLow || before.SizeHigh != after.SizeHigh
                            || before.Write.dwLowDateTime != after.Write.dwLowDateTime
                            || before.Write.dwHighDateTime != after.Write.dwHighDateTime) return ProductSetVerdict.Unknown;
                        if (integrity == ArchiveIntegrity.Intact)
                        {
                            result = ProductSetVerdict.Complete;
                            break;
                        }
                        result = ProductSetVerdict.Unknown;
                    }

                    int count = 0;
                    foreach (string path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (!files.TryGetValue(path, out FileStream file) || ++count > files.Count)
                            return ProductSetVerdict.Unknown;
                        DataFileGuard.CheckFile(path, directory, file.SafeFileHandle);
                    }
                    return count == files.Count && budget.ElapsedMilliseconds < ArchiveVerifier.RecoveryProbeBudgetMs
                        ? result : ProductSetVerdict.Unknown;
                }
            }
            catch { return ProductSetVerdict.Unknown; }
            finally { foreach (var file in files.Values) file.Dispose(); }
        }

        /// <summary>
        /// 保守清理：尝试清空任务状态和清锁，不删产物。
        /// 产物目录由源名、操作标签和令牌组合命名；状态不可用时无法据此确定父目录，
        /// 按命名模式扫描可能误删其他正常任务的目录，因此不按名称搜索或删除产物。
        /// </summary>
        #endregion
        #region 保守清理（无法定位产物时的兜底）
        private static void ConservativeCleanup(string reason)
        {
            LogService_Write("任务残留无法精确清理（" + reason + "），保留产物、尝试清空状态和清锁", LogService.ErrorLevel.Warning);
            ClearJob();
            string lockResult = TryDeleteLock();
            LogService_Write("崩溃恢复：" + lockResult, LogService.ErrorLevel.Warning);
        }

        #endregion

        #region 产物集合完整性判定

        /// <summary>
        /// 产物目录里是否已经有一套**完整可用**的产物。
        ///
        /// **这是 2.5.5 修的崩溃路径数据丢失的核心判据。**
        ///
        /// 背景：v2.5.4 修掉了「压缩完成后取消校验值会删掉归档」，
        /// 但**崩溃**这条路径没跟着改。强杀落在「压缩已完成、正在算校验值」这个窗口时：
        ///   · TaskState 仍是 active、job.lock 还在、所有权标记也在；
        ///   · 但归档已经完整落地（字节齐全、7z 能打开）。
        /// 恢复侧只按「active + 锁 + 进程已死」就整目录删除 ——
        /// 删掉的是一份**已经交付**的成果，与 v2.5.4 缺陷 2 是同一个错误。
        ///
        /// 判据为什么是「7z 自己说它完整」而不是「文件存在」：
        ///   · 文件存在不能证明完整 —— 强杀时正在写的那一卷恰好也是「存在的」；
        ///   · 分卷以首卷为候选，交给归档校验器判断，而不是自己数文件、比大小；
        ///   · 任一候选判为完整即保留；未发现完整候选且重试后仍有未知项时也保留。
        /// 枚举失败时保留。只有判为残缺时才进入后续清理条件核验。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <param name="archiveFormat">归档格式；压缩 Tar+Zstd 时排除 .tar 中间候选。</param>
        /// <param name="operation">任务操作类型，用于区分压缩与其它操作。</param>
        /// <returns>
        /// 三态：<see cref="ProductSetVerdict.Complete"/> 保留；
        /// <see cref="ProductSetVerdict.Incomplete"/> 待核验清理条件；
        /// <see cref="ProductSetVerdict.Unknown"/> **也保留**（查不清就不删）。
        /// </returns>
        private static ProductSetVerdict JudgeProductSet(string outputDirectory, string archiveFormat, string operation)
        {
            if (!IsSafeOutput(outputDirectory)) return ProductSetVerdict.Unknown;
            try
            {
                var attributes = File.GetAttributes(outputDirectory);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return ProductSetVerdict.Unknown;
            }
            catch (DirectoryNotFoundException)
            {
                return ProductSetVerdict.Incomplete;
            }
            catch (FileNotFoundException)
            {
                return ProductSetVerdict.Incomplete;
            }
            catch (Exception)
            {
                return ProductSetVerdict.Unknown;
            }

            List<string> candidates;
            try
            {
                // 7z 可能隐式打开同目录的后续分卷，不能只检查首卷。
                foreach (string path in Directory.EnumerateFileSystemEntries(outputDirectory))
                {
                    if (FileSystemHelper.ExistsAsReparsePoint(path)) return ProductSetVerdict.Unknown;
                }
                candidates = FindArchiveCandidates(outputDirectory);
                if (string.Equals(operation, "Compress", StringComparison.Ordinal)
                    && string.Equals(archiveFormat, "Tar+Zstd", StringComparison.OrdinalIgnoreCase))
                {
                    // Tar+Zstd 是两步压缩：排除扩展名为 .tar 的中间候选，
                    // 不限同名；其余候选仍按通用规则判定。
                    candidates.RemoveAll(path => string.Equals(
                        Path.GetExtension(path), ".tar", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch
            {
                // 目录枚举失败（权限、占用）：查不清 → 保留。
                return ProductSetVerdict.Unknown;
            }

            // 一个归档候选都没有（例如只有 .tmp 或中间 tar）：判为残缺。
            if (candidates.Count == 0) return ProductSetVerdict.Incomplete;

            bool sawUnknown = false;

            // 被杀进程的句柄释放不是瞬时的：进程对象退出后，内核回收句柄、
            // 文件锁解除还可能差几十到几百毫秒。立刻跑 `7z t` 会读到「被占用」，
            // 从而把一个**确定是残片**的目录判成「查不清」而留下。
            //
            // 这里做一次短的退避重试：先立刻判一次（大多数情况已经能判），
            // 查不清才等一会儿再判。最多三轮，总等待约 0.9 秒 ——
            // 相比「残留永远清不掉」这点等待完全值得，又不会让启动明显变慢。
            int[] retryDelaysMs = { 0, 300, 600 };

            foreach (int delay in retryDelaysMs)
            {
                if (delay > 0) Thread.Sleep(delay);

                sawUnknown = false;

                foreach (string candidate in candidates)
                {
                    if (FileSystemHelper.HasReparsePointAncestor(candidate)) return ProductSetVerdict.Unknown;
                    ArchiveIntegrity verdict = ArchiveVerifier.CheckArchiveIntegrity(candidate);

                    if (verdict == ArchiveIntegrity.Intact) return ProductSetVerdict.Complete;
                    if (verdict == ArchiveIntegrity.Unknown) sawUnknown = true;
                }

                // 全部候选都给出了明确结论（要么完整、要么确认损坏）：不必再等。
                if (!sawUnknown) return ProductSetVerdict.Incomplete;
            }

            // 三轮都还有「查不清」的候选：保守保留。
            return ProductSetVerdict.Unknown;
        }

        /// <summary>
        /// 是否有归档候选（.7z / 分卷首卷 / .zip / .tar 等）或无法排除候选。
        ///
        /// 与 <see cref="FindArchiveCandidates"/> 的区别：那个返回全部候选供逐个验证，
        /// 这里只探测首个候选，用于决定「判定为残片时要不要再等一会儿复核」。
        /// 路径检查未通过或枚举失败时也建议复核；
        /// 只有成功枚举且没有候选时才跳过等待。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <returns>有候选或无法确认时返回 true，确认无候选时返回 false。</returns>
        private static bool HasArchiveCandidate(string outputDirectory)
        {
            try
            {
                if (!IsSafeOutput(outputDirectory)) return true;
                using (var candidates = EnumerateArchiveCandidates(outputDirectory).GetEnumerator())
                {
                    return candidates.MoveNext();
                }
            }
            catch
            {
                // 枚举失败时按「有」处理：宁可多重判一次，也不要漏掉复核。
                return true;
            }
        }

        #endregion
        #region 判定结果与归档候选枚举
        /// <summary>
        /// 产物目录的完整性判定结果（见 <see cref="JudgeProductSet"/>）。
        ///
        /// 与 <see cref="ArchiveIntegrity"/> 的区别：那个回答「某个归档文件是否完整」，
        /// 这个聚合目录内多个候选的结论（任一完整即保留）；
        /// 即使判为残缺，也须另核对归属及清理范围。
        /// </summary>
        private enum ProductSetVerdict
        {
            /// <summary>确认有完整产物：保留产物；崩溃恢复收尾时请求移除匹配的标记。</summary>
            Complete,

            /// <summary>没有完整产物：仍要核验归属与登记范围。</summary>
            Incomplete,

            /// <summary>查不清（被占用/无权限/超时）：保留产物供人工检查；崩溃恢复收尾时也请求移除匹配的标记。</summary>
            Unknown
        }

        /// <summary>产物目录处置结果：未检出，或保留/未清完；不证明本次删除成功或已解锁。</summary>
        private enum CleanupDisposition
        {
            Deleted,
            RetainedSafely
        }

        private static readonly string[] _archiveExtensions =
            { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };

        private static bool HasArchiveExtension(string name)
        {
            foreach (string extension in _archiveExtensions)
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static IEnumerable<string> EnumerateArchiveCandidates(string outputDirectory)
        {
            foreach (string file in Directory.EnumerateFiles(outputDirectory))
            {
                string name = Path.GetFileName(file);
                // .git.7z 等是合法产物。仅按末尾扩展名/首卷号选取，标记、清单、
                // .tmp 和续卷均不匹配。保留旧版对无已知扩展名的 .001 首卷的支持。
                if (name.EndsWith(".001", StringComparison.Ordinal) || HasArchiveExtension(name))
                    yield return file;
            }
        }

        // 多轮完整性重试复用同一份候选快照；延时复核则重新枚举。
        private static List<string> FindArchiveCandidates(string outputDirectory)
        {
            return new List<string>(EnumerateArchiveCandidates(outputDirectory));
        }

        #endregion

        #region 状态读写

        private static Dictionary<string, string> LoadState()
        {
            var state = TryParse(StateFilePath);
            if (state != null) return state;

            // 主文件不存在、读取或解析失败：尝试回退 .bak。
            var backup = TryParse(BackupFilePath);
            if (backup != null) return backup;

            return null;
        }

        private static Dictionary<string, string> TryParse(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string text = File.ReadAllText(path, _utf8NoBom);
                return JsonConfig.Parse(text);
            }
            catch
            {
                return null;
            }
        }

        private static string GetValue(Dictionary<string, string> state, string key)
        {
            if (state == null) return null;
            return state.TryGetValue(key, out string value) ? value : null;
        }

        private static bool WriteState(string jobState, string jobId, string outputDirectory, string startedAt,
            string archiveFormat = null, string operation = null, string childReceipt = null)
        {
            var entries = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>(JobIdKey, jobId ?? string.Empty),
                new KeyValuePair<string, string>(JobStateKey, jobState ?? string.Empty),
                new KeyValuePair<string, string>(JobOutputDirKey, outputDirectory ?? string.Empty),
                new KeyValuePair<string, string>(JobStartedAtKey, startedAt ?? string.Empty),
                new KeyValuePair<string, string>(JobArchiveFormatKey, archiveFormat ?? string.Empty),
                new KeyValuePair<string, string>(JobOperationKey, operation ?? string.Empty)
            };
            var isBoolean = new List<bool> { false, false, false, false, false, false };
            // 可选扁平字段：旧读者忽略；新任务、清理中和 done 不继承先前命令的凭据。
            if (jobState == StateActive && childReceipt != null)
            {
                entries.Add(new KeyValuePair<string, string>(ChildReceiptKey, childReceipt));
                isBoolean.Add(false);
            }

            return WriteStateAtomic(entries, isBoolean);
        }

        #endregion
        #region 状态原子写入与临时文件清理
        private static void ClearJob()
        {
            // 尝试写一份「全空」的合法状态；此处不检查本次是否新写。
            WriteState(jobState: string.Empty, jobId: string.Empty,
                outputDirectory: string.Empty, startedAt: string.Empty);
        }

        // 原子写：同目录 .tmp.PID 暂存并尝试持久刷新；已有目标用 File.Replace 并备份 .bak，首次发布用 File.Move。
        // true 只表示本次确实完成替换/移动。跳过写入不能证明匿名 done 属于本次提交。
        private static bool WriteStateAtomic(List<KeyValuePair<string, string>> entries, List<bool> isBoolean)
        {
            // **搬迁期间不写任务状态**（BUG-01 / BUG-03）。
            //
            // TaskState.json 与 job.lock 都是被搬迁的对象。搬迁期间本来就不该有任务在跑
            // （模式切换是用户主动操作，此时没有压缩/解压在进行），
            // 这里仍须拒绝未取闸的写入，避免把状态写进一个
            // 「已复制、未删除」的窗口，留下两边不一致的残留。
            //
            // 用持锁而不是布尔判断：判完到落盘之间搬迁可能已经开始。
            // 调用方（MarkTaskStarted）通常已经持闸，那时这里只是加一层重入深度。
            //
            // 未取闸返回 false，由调用方处理：例如登记依赖 active 发布成功，
            // 本进程收尾也不能把跳写当作已发布 done。
            if (!MigrationGate.TryEnterWrite()) return false;

            try
            {
                string allowedRoot = AppPaths.DataDirectory;
                string target = Path.Combine(allowedRoot, StateFileName);
                string backup = Path.Combine(allowedRoot, StateBackupFileName);
                string tmp = StateTempPath(target);
                if (!StatePathsSafe(allowedRoot)) throw new UnauthorizedAccessException("无法核实任务状态写入路径");

                string content = JsonConfig.Build(entries, isBoolean);

                // **内容没变就不写**（与 ConfigService.WriteConfigAtomically 同一判据）。
                //
                // MarkTaskStarted / MarkTaskFinished / ClearJob 等路径都可能尝试写状态。
                // 例如 ClearJob 重复清空时，目标文本可能已经与磁盘内容一致。
                // 若仍替换，会把 `.bak` 轮换为与新主件文本相同的副本，
                // 上一份**真正不同**的状态被空操作挤掉，
                // 而 `.bak` 恰恰是崩溃恢复的第二级数据源（LoadState 的回退目标）。
                //
                // 同文时跳过替换，不轮换备份；返回 false，不作为本次发布凭据。
                if (File.Exists(target) && ContentEquals(target, content)) return false;

                using (DataFileGuard.PinDirectory(allowedRoot, allowedRoot))
                using (var identity = OpenStateTemp(tmp, allowedRoot, out bool created))
                {
                    try
                    {
                        // 身份句柄不请求数据访问，可跨越独占写和替换。按名独占重开后，
                        // 必须核对仍是同一对象，再通过独占句柄截断。
                        TempFileInfo original = CheckStateTemp(identity, tmp, allowedRoot);
                        const uint genericWrite = 0x40000000;
                        using (var handle = CreateFileW(tmp, genericWrite, 0, IntPtr.Zero, FileSystemHelper.OpenExisting,
                            FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero))
                        {
                            CheckStateTemp(handle, tmp, allowedRoot, original);
                            using (var fs = new FileStream(handle, FileAccess.Write))
                            {
                                byte[] bytes = _utf8NoBom.GetBytes(content);
                                fs.SetLength(0);
                                fs.Write(bytes, 0, bytes.Length);
                                fs.Flush();
                                try { fs.Flush(true); }
                                catch (IOException) { /* 刷盘遇 IO 异常仍可尝试发布。 */ }
                            }
                        }

                        if (!StatePathsSafe(allowedRoot)) throw new UnauthorizedAccessException("无法核实任务状态发布路径");
                        using (var current = OpenStateIdentity(tmp, FileSystemHelper.OpenExisting))
                        {
                            CheckStateTemp(current, tmp, allowedRoot, original);
                            if (File.Exists(target)) File.Replace(tmp, target, backup, ignoreMetadataErrors: true);
                            else File.Move(tmp, target);
                        }
                    }
                    catch
                    {
                        if (created) TryDeleteStateTemp(tmp, allowedRoot, identity);
                        throw;
                    }
                }
                return true;
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
        }

        private static string StateTempPath(string target)
        {
            using (var process = Process.GetCurrentProcess())
                return target + ".tmp." + process.Id.ToString(CultureInfo.InvariantCulture);
        }

        private static bool StatePathsSafe(string root)
        {
            string target = Path.Combine(root, StateFileName);
            return string.Equals(root, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)
                && FileSystemHelper.IsWithinFilesystemBoundary(target, root)
                && FileSystemHelper.IsWithinFilesystemBoundary(Path.Combine(root, StateBackupFileName), root)
                && FileSystemHelper.IsWithinFilesystemBoundary(StateTempPath(target), root);
        }

        private static SafeFileHandle OpenStateIdentity(string path, uint disposition)
        {
            const uint shareAll = (uint)(FileShare.ReadWrite | FileShare.Delete);
            return CreateFileW(path, 0, shareAll, IntPtr.Zero, disposition, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero);
        }

        private static SafeFileHandle OpenStateTemp(string path, string root, out bool created)
        {
            const uint createNew = 1;
            const int fileExists = 80, alreadyExists = 183;
            if (!StatePathsSafe(root)) throw new UnauthorizedAccessException("无法核实任务状态写入路径");
            var handle = OpenStateIdentity(path, createNew);
            created = !handle.IsInvalid;
            if (created) return handle;
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error != fileExists && error != alreadyExists) throw new IOException("无法新建任务状态暂存文件");
            // PID 可重用。只允许核实过的单链接普通文件重试，失败不能认领或删除它。
            return OpenStateIdentity(path, FileSystemHelper.OpenExisting);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

        private static TempFileInfo CheckStateTemp(SafeFileHandle file, string path, string root, TempFileInfo? original = null)
        {
            if (file.IsInvalid || !GetFileInformationByHandle(file, out TempFileInfo info)
                || info.Links != 1 || info.Volume == 0 || (info.IndexHigh | info.IndexLow) == 0
                || (info.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0
                || !FileSystemHelper.IsWithinFilesystemBoundary(path, root))
                throw new IOException("无法核实任务状态暂存对象");

            if (original.HasValue && (info.Volume != original.Value.Volume || info.IndexHigh != original.Value.IndexHigh
                || info.IndexLow != original.Value.IndexLow)) throw new IOException("任务状态暂存对象已变更");

            string expected = Path.GetFullPath(path);
            if (!expected.StartsWith(@"\\?\", StringComparison.Ordinal))
                expected = expected.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + expected.Substring(2) : @"\\?\" + expected;
            var actual = new StringBuilder(expected.Length + 1);
            if (GetFinalPathNameByHandleW(file, actual, (uint)actual.Capacity, 0) != expected.Length
                || !string.Equals(actual.ToString(), expected, StringComparison.OrdinalIgnoreCase))
                throw new IOException("无法核实任务状态暂存文件的实际路径");
            return info;
        }

        /// <summary>
        /// 磁盘状态解码后的文本是否与 <paramref name="content"/> 按序号相等。
        ///
        /// 比较最终落盘文本，不比较原始字节；
        /// 读不出来时返回 false（宁可多写一次，也不要因为读失败而跳过写入）。
        /// </summary>
        private static bool ContentEquals(string path, string content)
        {
            try
            {
                string existing = File.ReadAllText(path, _utf8NoBom);
                return string.Equals(existing, content, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        #endregion
        #region 状态暂存回收

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint QueryDosDevice(string name, StringBuilder target, int length);

        private static void CleanupStaleTempFiles()
        {
            try
            {
                if (!MigrationGate.TryEnterWrite()) return;
                try
                {
                    // 只有本机 PID 能说明文件归属。共享盘、映射盘和不明根不做回收。
                    string root = AppPaths.DataDirectory;
                    string drive = Path.GetPathRoot(root);
                    if (string.IsNullOrEmpty(drive) || drive.Length != 3 || drive[1] != ':'
                        || !string.Equals(root, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) return;
                    DriveType type = new DriveInfo(drive).DriveType;
                    if (type != DriveType.Fixed && type != DriveType.Removable) return;
                    // SUBST 也可能报告 Fixed，但指向的目录不在盘符可见的祖先链上。
                    var device = new StringBuilder(512);
                    if (QueryDosDevice(drive.Substring(0, 2), device, device.Capacity) == 0
                        || !device.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return;
                    if (!FileSystemHelper.IsWithinFilesystemBoundary(root, root) || !Directory.Exists(root)) return;

                    const string prefix = StateFileName + ".tmp.";
                    int currentPid;
                    using (var process = Process.GetCurrentProcess()) currentPid = process.Id;
                    foreach (string path in Directory.EnumerateFiles(root, prefix + "*", SearchOption.TopDirectoryOnly))
                    {
                        string name = Path.GetFileName(path);
                        if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                        string suffix = name.Substring(prefix.Length);
                        if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                            || pid <= 0 || pid == currentPid || suffix != pid.ToString(CultureInfo.InvariantCulture)) continue;
                        // 不抢活写者的文件句柄；持有候选对象后还要再确认 PID 没被重用。
                        if (IsSameProcessAlive(pid, string.Empty) != false) continue;
                        TryDeleteStateTemp(path, root, null, pid);
                    }
                }
                finally { MigrationGate.ExitWrite(); }
            }
            catch (Exception ex)
            {
                LogService_Write("任务状态暂存回收未完成：" + ex.Message, LogService.ErrorLevel.Warning);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TempFileInfo
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out TempFileInfo info);

        // 按名打开一次，此后只对同一个独占句柄核对身份和置删除标志。占用时留待下次。
        private static void TryDeleteStateTemp(string path, string allowedRoot, SafeFileHandle created, int stalePid = 0)
        {
            try
            {
                if (!FileSystemHelper.IsWithinFilesystemBoundary(path, allowedRoot)) return;
                using (var handle = CreateFileW(path, ReadDeleteAccess, 0, IntPtr.Zero,
                    FileSystemHelper.OpenExisting, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero))
                {
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out TempFileInfo info)
                        || info.Links != 1 || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return;
                    if (created != null)
                    {
                        // 发布可能已移动原文件；不能对原句柄直接置删除标志，也不能删同名的新文件。
                        CheckStateTemp(handle, path, allowedRoot, CheckStateTemp(created, path, allowedRoot));
                    }
                    else if (IsSameProcessAlive(stalePid, string.Empty) != false) return;

                    byte remove = 1;
                    if (FileSystemHelper.IsWithinFilesystemBoundary(path, allowedRoot)
                        && !SetFileInformationByHandle(handle, FileSystemHelper.FileDispositionInfo, ref remove, 1))
                        LogService_Write("任务状态暂存删除失败，留待下次回收", LogService.ErrorLevel.Warning);
                }
            }
            catch (Exception ex)
            {
                LogService_Write("任务状态暂存清理失败：" + ex.Message, LogService.ErrorLevel.Warning);
            }
        }

        #endregion

        #region 锁文件

        // 锁文件格式（逐行）：
        //   1. jobId
        //   2. PID
        //   3. 任务开始时间（UTC ISO-8601）
        //   4. **进程启动时间**（UTC ISO-8601）—— P2-02 新增
        //
        // 第 4 行与第 3 行是两件事，不能混用：
        //   · 第 3 行是「这个任务什么时候开始」，用于核对任务凭据；
        //   · 第 4 行是「这个进程什么时候起来的」，辅助识别 PID 重用。
        //
        // Windows 会重用 PID。崩溃重启后若旧 PID 被别的进程占用，
        // 只凭第 2 行可能让恢复逻辑误判「原任务还在跑」，推迟恢复。
        // IsSameProcessAlive 对带有效启动时间的锁还比对第 4 行，允许相差不超过 2 秒。
        private static bool TryCreateLock(out JobLockSnapshot owner)
        {
            owner = null;
            try
            {
                string processStart = GetCurrentProcessStartTimeUtc();
                if (string.IsNullOrEmpty(processStart)) return false;
                string[] lines;
                using (var process = Process.GetCurrentProcess())
                    lines = new[] { Guid.NewGuid().ToString("N"), process.Id.ToString(CultureInfo.InvariantCulture),
                        DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture), processStart };
                string path = LockFilePath;
                if (!FileSystemHelper.IsWithinFilesystemBoundary(path, AppPaths.DataDirectory)) return false;
                // 只给本次独占新建的对象申请删除权；成功时正常关闭，保留四行锁。
                using (var fs = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Delete,
                    FileShare.None, 4096, FileOptions.None))
                {
                    // 写前取句柄，避免出错后再取句柄触发缓冲区刷新。writer 不能关闭它。
                    SafeFileHandle handle = fs.SafeFileHandle;
                    try
                    {
                        using (var writer = new StreamWriter(fs, _utf8NoBom, 1024, true))
                        {
                            foreach (string line in lines) writer.WriteLine(line);
                            writer.Flush();
                        }
                        fs.Flush(true);
                    }
                    catch
                    {
                        // 不按路径重开、不凭空文件认领；无法置删除标志时保留锁，禁止接管。
                        byte remove = 1;
                        if (!SetFileInformationByHandle(handle, FileSystemHelper.FileDispositionInfo, ref remove, 1))
                            LogService_Write("新建任务锁写入失败，未能撤回，请核对 job.lock", LogService.ErrorLevel.Warning);
                        throw;
                    }
                }
                owner = new JobLockSnapshot(lines);
                return true;
            }
            catch (IOException)
            {
                // 建锁、写入或刷新等环节发生 I/O 异常，本次建锁失败。
                // 已有锁只是可能原因，不能据此断定旧锁清理失败。
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool MatchesOwnedLock(FileStream file, JobLockSnapshot owner)
        {
            if (file.Length > MaxOwnedLockBytes || string.IsNullOrEmpty(owner.ProcessStartTime)) return false;
            using (var process = Process.GetCurrentProcess())
            using (var reader = new StreamReader(file, _utf8NoBom, false, 1024, true))
                return process.Id == owner.Pid && GetCurrentProcessStartTimeUtc() == owner.ProcessStartTime
                    && reader.ReadLine() == owner.JobId && reader.ReadLine() == owner.Pid.ToString(CultureInfo.InvariantCulture)
                    && reader.ReadLine() == owner.JobStartedAt && reader.ReadLine() == owner.ProcessStartTime
                    && reader.ReadLine() == null;
        }

        // 校验与删除必须指向同一个对象，不能核对旧文件后按路径删除一把新锁。
        private static bool TryReleaseOwnedLock(JobLockSnapshot owner)
        {
            try
            {
                if (FileSystemHelper.HasReparsePointAncestor(LockFilePath)) return false;
                using (var handle = CreateFileW(LockFilePath, ReadDeleteAccess, (uint)FileShare.Read, IntPtr.Zero,
                    FileSystemHelper.OpenExisting, FileSystemHelper.FileFlagOpenReparsePoint, IntPtr.Zero))
                {
                    if (handle.IsInvalid) return false;
                    using (var file = new FileStream(handle, FileAccess.Read))
                    {
                        byte remove = 1;
                        return MatchesOwnedLock(file, owner) && SetFileInformationByHandle(handle, FileSystemHelper.FileDispositionInfo, ref remove, 1);
                    }
                }
            }
            catch { return false; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte remove, uint length);

        // 进程身份必须来自同一份锁内容。旧锁没有第四行时仍按 PID 判定。
        private sealed class JobLockSnapshot
        {
            public readonly string JobId;
            public readonly int Pid;
            public readonly string ProcessStartTime;
            public readonly string JobStartedAt;

            public JobLockSnapshot(string[] lines)
            {
                // 旧锁仍按原规则判断存活，但只有完整四行锁可以绑定子进程。
                JobStartedAt = lines.Length == 4 ? lines[2] : null;
                JobId = lines.Length > 0 ? lines[0].Trim() : string.Empty;
                int.TryParse(lines.Length > 1 ? lines[1] : null, out int pid);
                Pid = pid;
                // 第三行是任务开始时间，不是用于识别 PID 重用的进程启动时间。
                ProcessStartTime = lines.Length > 3 ? lines[3].Trim() : string.Empty;
            }
        }

        private static JobLockSnapshot ReadJobLock()
        {
            try
            {
                return new JobLockSnapshot(File.ReadAllLines(LockFilePath, _utf8NoBom));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 当前进程的启动时间（UTC ISO-8601），写进锁文件第 4 行。
        ///
        /// 取不到时返回空串。新登记必须有完整身份；恢复既有旧锁仍保留只比 PID 的兼容分支。
        /// </summary>
        private static string GetCurrentProcessStartTimeUtc()
        {
            try
            {
                using (var process = Process.GetCurrentProcess())
                {
                    return process.StartTime.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                // 极少数情况下读不到 StartTime（受保护进程、权限受限）。
                return string.Empty;
            }
        }

        // 既有反射探针使用这个无参入口，与正式恢复共享同一解析器。
        private static string ReadLockStartTime()
        {
            return ReadJobLock()?.ProcessStartTime ?? string.Empty;
        }

        #endregion
        #region 锁持有进程存活判定
        // null 代表身份不明。只有 GetProcessById 明确报告不存在、已退出或启动时间不符，
        // 才允许按过期任务处理。查询过程中被拒绝不能简化为「进程已死」。
        private static bool? IsSameProcessAlive(int pid, string recordedStartTime)
        {
            if (pid <= 0) return null;
            bool legacy = string.IsNullOrEmpty(recordedStartTime);
            DateTime recorded = default(DateTime);
            if (!legacy && !DateTime.TryParseExact(recordedStartTime, "o", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out recorded)) return null;

            Process owner;
            try
            {
                owner = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch
            {
                return null;
            }

            using (var process = owner)
            {
                try
                {
                    if (process.HasExited) return false;
                    if (legacy) return true;
                    DateTime actual = process.StartTime.ToUniversalTime();
                    double deltaSeconds = Math.Abs((actual - recorded.ToUniversalTime()).TotalSeconds);
                    return deltaSeconds <= 2.0;
                }
                catch
                {
                    return null;
                }
            }
        }

        private static string TryDeleteLock()
        {
            try
            {
                if (!File.Exists(LockFilePath)) return "未检出任务锁，未尝试解锁";
                File.Delete(LockFilePath);
                return File.Exists(LockFilePath) ? "任务锁删除调用已返回，仍检出锁文件" : "任务锁删除调用已返回，未再检出锁文件";
            }
            catch
            {
                // 删不掉留着：下次启动再试，锁文件存在是幂等收敛的信号。
                LogService_Write("任务锁删除失败，留待下次启动重试", LogService.ErrorLevel.Warning);
                return "任务锁删除失败";
            }
        }

        #endregion

        #region 目录所有权标记

        /// <summary>标记文件的完整路径。目录不存在时也能算出来（纯路径拼接）。</summary>
        private static string OwnerMarkerPath(string outputDirectory)
        {
            return Path.Combine(outputDirectory, OwnerMarkerFileName);
        }

        /// <summary>
        /// 前两行保持旧格式。登记时若传入已校验的压缩计划，第三行记录单个归档文件名。
        /// 该计划供归档观测使用；崩溃恢复判为残缺且缺标时才可能按顶层文件名降级，不依赖此计划。
        /// </summary>
        private static bool WriteOwnerMarker(string outputDirectory, string jobId, string archiveName)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrEmpty(jobId)) return false;

            try
            {
                string marker = OwnerMarkerPath(outputDirectory);
                if (!FileSystemHelper.IsWithinFilesystemBoundary(marker, outputDirectory)) return false;
                Directory.CreateDirectory(outputDirectory);

                string content = jobId + "\n"
                    + DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\n";

                if (archiveName != null)
                {
                    if (Directory.GetFileSystemEntries(outputDirectory).Length != 0) return false;
                    content += "archive:" + archiveName + "\n";
                }

                // 完整写入并关闭后才返回成功；任务登记还要复核标记。
                if (!FileSystemHelper.IsWithinFilesystemBoundary(marker, outputDirectory)) return false;
                using (var stream = new FileStream(marker, FileMode.CreateNew,
                    FileAccess.Write, FileShare.Read))
                using (var writer = new StreamWriter(stream, _utf8NoBom))
                {
                    writer.Write(content);
                    writer.Flush();
                    stream.Flush(true);
                }
                return true;
            }
            catch (Exception ex)
            {
                LogService_Write(
                    "产物目录的所有权标记写入失败，任务已拒绝启动："
                    + OwnerMarkerPath(outputDirectory) + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
                return false;
            }
        }


        /// <summary>
        /// 尝试移除产物目录里的所有权标记，供任务收尾和崩溃恢复等路径调用。
        ///
        /// 以传入的产物目录为边界，核对固定标记路径后按任务标识请求移除，不递归或通配删除。
        /// </summary>
        /// <param name="outputDirectory">产物目录，可为 null（此时什么也不做）。</param>
        /// <param name="jobId">请求移除标记时使用的原任务标识。</param>
        private static void RemoveOwnerMarker(string outputDirectory, string jobId)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory)) return;

            try
            {
                string marker = OwnerMarkerPath(outputDirectory);

                // 用边界版（字符串包含 **且** 路径上没有重解析点），不是纯字符串的
                // IsUnderDirectory：产物目录在用户的输出目录下，本身可能就是一条联接，
                // 那时「字符串在目录内」为真、实际删的是外部磁盘上的同名文件。
                //
                // 删除不可逆，这里多花几次属性查询是值得的。
                if (!FileSystemHelper.IsWithinFilesystemBoundary(marker, outputDirectory)) return;

                ArchiveReceipt.RemoveMarker(marker, jobId);
            }
            catch
            {
                // 摘标失败时可能留下标记；后续处理取决于恢复条件，
                // 不保证下次启动时会清理标记或目录。
            }
        }

        /// <summary>
        /// 核对目录的**归属**：它必须带着我们为 <paramref name="jobId"/> 写的标记。
        ///
        /// 这是 BUG-04 的核心。早先只检查「目录名符合随机名格式」，
        /// 而格式是可以被伪造的：状态文件一旦被改写成
        /// `D:\ImportantData\我的资料_压缩文件_aB3dE6gH9jK2mN5p`，
        /// 仅凭名字就会被递归删除 —— 删的是用户的真实数据。
        ///
        /// 名字格式只能说明「长得像」，还须核对任务标记；匹配不证明逐文件归属。
        /// </summary>
        /// <param name="outputDirectory">待核对的目录。</param>
        /// <param name="jobId">调用方传入的任务标识。</param>
        /// <returns>读到匹配的所有权标记时返回 true。</returns>
        private static bool HasOwnerMarker(string outputDirectory, string jobId)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrEmpty(jobId)) return false;

            string marker = OwnerMarkerPath(outputDirectory);

            // 标记文件本身也不能是链接：否则「标记在读、目录在别处」这种构造
            // 会让归属判断失去意义。fail-closed。
            if (FileSystemHelper.HasReparsePointAncestor(marker)) return false;

            try
            {
                if (!File.Exists(marker) || new FileInfo(marker).Length > ArchiveReceipt.MaxOwnerMarkerBytes) return false;

                string[] lines = File.ReadAllLines(marker, _utf8NoBom);
                if (lines == null || lines.Length == 0) return false;

                // 标记首行与传入的 jobId 分别 Trim 后按 Ordinal 比较；这里不另读状态或锁。
                return string.Equals((lines[0] ?? string.Empty).Trim(), jobId.Trim(),
                    StringComparison.Ordinal);
            }
            catch
            {
                // 读不出标记就不能确认匹配；这不等于已确认缺标。
                return false;
            }
        }

        #endregion

        #region 产物归属判定
        private static bool IsSafeOutput(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(directory), directory, StringComparison.OrdinalIgnoreCase)
                    && !FileSystemHelper.HasReparsePointAncestor(directory);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsValidPlan(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                && name.Length <= FileSystemHelper.MaxPathComponentLength && HasArchiveExtension(name);
        }

        // 只有本进程已登记的压缩任务才能观测；不在恢复或其他 7z 命令中补签。
        internal static ArchiveReceipt ObserveArchive(string directory)
        {
            try
            {
                string job = ActiveJobId;
                if (string.IsNullOrEmpty(job) || !IsSafeOutput(directory) || ReadJobLock()?.JobId != job
                    || !IsPersistedJob(job, StateActive, directory) || !DataDirectoryMover.SupportsIdentity(directory))
                    return null;
                string plan = ReadArchivePlan(directory, job);
                if (plan == null || Directory.GetFileSystemEntries(directory).Length != 1) return null;
                return new ArchiveReceipt(OwnerMarkerPath(directory), job, plan);
            }
            catch (Exception)
            {
                // 目录不可核对时不发观测回执；普通失败清理另行核对任务归属和产物状态。
                return null;
            }
        }

        // 有 owner 的失败清理沿用整目录规则；完整性判定耗时，动手前须重核当前任务、主状态和锁。
        private static bool OwnsFailedCompression(RegisteredJob job, string directory)
        {
            if (job == null || job != _currentJob || job.Owner.JobId != ActiveJobId || directory != job.OutputDirectory
                || !IsSafeOutput(directory) || FileSystemHelper.HasReparsePointAncestor(LockFilePath)
                || !MatchesActiveState(job) || !HasOwnerMarker(directory, job.Owner.JobId)) return false;
            using (var file = File.Open(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                return MatchesOwnedLock(file, job.Owner);
        }

        internal static void CleanupFailedCompression(string directory)
        {
            try
            {
                var job = _currentJob;
                if (!OwnsFailedCompression(job, directory)) return;
                var state = TryParse(StateFilePath);
                // 与恢复共用三态判定：有文件不代表写完；无法确认时绝不据此删包。
                ProductSetVerdict verdict = JudgeProductSet(directory, GetValue(state, JobArchiveFormatKey), "Compress");
                if (verdict == ProductSetVerdict.Complete)
                {
                    LogService_Write("压缩命令未成功，已保留测试通过的归档：" + directory, LogService.ErrorLevel.Warning);
                    return;
                }
                if (verdict == ProductSetVerdict.Unknown || !OwnsFailedCompression(job, directory))
                {
                    LogService_Write("压缩未完成，保留未确认归属或完整性的文件，请人工检查：" + directory, LogService.ErrorLevel.Warning);
                    return;
                }
                bool removed = DeleteOutputDirectoryCore(directory, job.Owner.JobId, CleanupOrigin.Ordinary) == CleanupDisposition.Deleted;
                LogService_Write((removed ? "压缩未完成，检查后未检出残片目录：" : "压缩残片未清理完，请人工检查：") + directory,
                    LogService.ErrorLevel.Warning);
            }
            catch (Exception ex)
            {
                LogService_Write("无法核对压缩残片，保留现场：" + ex.Message, LogService.ErrorLevel.Warning);
            }
        }

        private static string ReadArchivePlan(string directory, string jobId)
        {
            if (!HasOwnerMarker(directory, jobId)) return null;
            string[] lines = File.ReadAllLines(OwnerMarkerPath(directory), _utf8NoBom);
            const string prefix = "archive:";
            if ((lines.Length != 3 && lines.Length != 4) || lines[0] != jobId || !lines[2].StartsWith(prefix, StringComparison.Ordinal))
                return null;
            string name = lines[2].Substring(prefix.Length);
            return IsValidPlan(name) ? name : null;
        }

        #endregion
        #region 有限清理
        private enum CleanupOrigin { Ordinary, Crash }
        private enum CleanupScope { Keep, TopLevel, OwnedDirectory }

        private static CleanupScope SelectCleanupScope(CleanupOrigin origin, bool markerExists, bool markerMatches)
        {
            if (markerMatches) return CleanupScope.OwnedDirectory;
            return origin == CleanupOrigin.Crash && !markerExists ? CleanupScope.TopLevel : CleanupScope.Keep;
        }

        // 保留崩溃恢复的两参入口；普通失败/取消不得借用无标记降级。
        private static CleanupDisposition DeleteOutputDirectory(string outputDirectory, string jobId)
        {
            return DeleteOutputDirectoryCore(outputDirectory, jobId, CleanupOrigin.Crash);
        }

        private static CleanupDisposition DeleteOutputDirectoryCore(string outputDirectory, string jobId, CleanupOrigin origin)
        {
            string trimmed = outputDirectory == null ? string.Empty : outputDirectory.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) return CleanupDisposition.Deleted;

            // 两入口都要核对生成目录名；只有崩溃恢复探测为无标记时可降级，存在但不匹配时保留。
            string name = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!FileSystemHelper.IsGeneratedFolderName(name))
            {
                LogService_Write("残留目录名校验失败，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return CleanupDisposition.RetainedSafely;
            }

            if (!Directory.Exists(trimmed)) return CleanupDisposition.Deleted;

            if (FileSystemHelper.ExistsAsReparsePoint(trimmed)
                || FileSystemHelper.HasReparsePointAncestor(trimmed))
            {
                LogService_Write("残留目录路径上存在重解析点，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return CleanupDisposition.RetainedSafely;
            }

            string markerPath = OwnerMarkerPath(trimmed);
            bool markerExists;
            try
            {
                markerExists = File.Exists(markerPath)
                    || Directory.Exists(markerPath)
                    || FileSystemHelper.ExistsAsReparsePoint(markerPath);
            }
            catch
            {
                markerExists = true;
            }

            CleanupScope scope = SelectCleanupScope(origin, markerExists, HasOwnerMarker(trimmed, jobId));
            if (scope != CleanupScope.OwnedDirectory)
            {
                if (scope == CleanupScope.Keep)
                {
                    if (!markerExists) return CleanupDisposition.RetainedSafely;
                    LogService_Write(
                        "残留目录的所有权标记与本次 JobId 不一致，拒绝删除（该目录属于别的任务或已被改动）："
                        + trimmed, LogService.ErrorLevel.Warning);
                    return CleanupDisposition.RetainedSafely;
                }

                LogService_Write(
                    "残留目录没有任何所有权标记，降级为按顶层文件名清理（同名残片或分卷可能被删除）："
                    + trimmed, LogService.ErrorLevel.Warning);
                CleanupOrphanFilesOnly(trimmed);
                return !Directory.Exists(trimmed) ? CleanupDisposition.Deleted : CleanupDisposition.RetainedSafely;
            }

            // 崩溃恢复在判定前按回执情况检查孤儿子进程；普通失败路径复核当前任务归属。
            // 这里不恢复旧版按名称枚举/终止 7z 的危险行为。
            var deleteBudget = Stopwatch.StartNew();
            int attempt = 0;
            int sleepMs = ArchiveReceipt.DeleteRetryInitialMs;
            while (true)
            {
                attempt++;
                DeleteOwnedDirectoryContents(trimmed, jobId);
                if (!Directory.Exists(trimmed)) return CleanupDisposition.Deleted;
                if (deleteBudget.ElapsedMilliseconds >= DeleteRetryBudgetMs) break;
                Thread.Sleep(sleepMs);
                sleepMs = Math.Min(sleepMs * 2, ArchiveReceipt.DeleteRetryMaxMs);
            }

            LogService_Write(
                "残留目录在 " + deleteBudget.ElapsedMilliseconds + "ms 内尝试 " + attempt
                + " 次仍未能删除（可能仍被占用），请人工检查；锁与任务状态另行收尾：" + trimmed,
                LogService.ErrorLevel.Warning);
            return !Directory.Exists(trimmed) ? CleanupDisposition.Deleted : CleanupDisposition.RetainedSafely;
        }

        /// <summary>归属已经核对的目录：先删内容，最后删 owner 和空目录。</summary>
        private static void DeleteOwnedDirectoryContents(string directory, string jobId)
        {
            try
            {
                if (!HasOwnerMarker(directory, jobId) || FileSystemHelper.HasReparsePointAncestor(directory)) return;
                string marker = OwnerMarkerPath(directory);
                foreach (string entry in Directory.GetFileSystemEntries(directory))
                {
                    if (string.Equals(entry, marker, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!FileSystemHelper.IsWithinFilesystemBoundary(entry, directory)
                        || FileSystemHelper.ExistsAsReparsePoint(entry)) continue;
                    try
                    {
                        if (Directory.Exists(entry)) FileSystemHelper.DeleteDirectoryQuietly(entry);
                        else File.Delete(entry);
                    }
                    catch
                    {
                        // 被占用的内容留在目录中，owner 保持在位供下次重试。
                    }
                }

                string[] remaining = Directory.GetFileSystemEntries(directory);
                if (remaining.Length != 1
                    || !string.Equals(remaining[0], marker, StringComparison.OrdinalIgnoreCase)) return;
                if (!HasOwnerMarker(directory, jobId)) return;
                File.Delete(marker);
                try
                {
                    Directory.Delete(directory, false);
                }
                catch
                {
                    if (Directory.Exists(directory) && !WriteOwnerMarker(directory, jobId, null))
                    {
                        LogService_Write(
                            "严重：清理目录失败且无法恢复 .auto7z-owner；目录将被保留并解除过期任务锁，需人工检查："
                            + directory, LogService.ErrorLevel.Error);
                    }
                }
            }
            catch
            {
                // 外层有界重试再次核对归属。
            }
        }

        #endregion
        #region 降级残片识别与清理
        // 崩溃恢复判定产物集为 Incomplete 且缺标时，只按后缀筛选顶层临时文件或分卷，
        // 不递归；无法证明逐文件归属或完整性。清空后才尝试删除空目录壳。
        private static bool CleanupOrphanFilesOnly(string directory)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory);
            }
            catch (Exception ex)
            {
                LogService_Write("降级清理：无法枚举残留目录，保留不动：" + directory + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
                return false;
            }

            int matched = 0;
            int skipped = 0;
            int deleted = 0;
            int failed = 0;
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                if (!IsIncompleteWriteArtifact(name) && !IsSplitArchiveVolumeArtifact(name)) continue;
                matched++;
                if (!FileSystemHelper.IsWithinFilesystemBoundary(file, directory)
                    || FileSystemHelper.ExistsAsReparsePoint(file))
                {
                    skipped++;
                    continue;
                }
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex)
                {
                    failed++;
                    LogService_Write("降级清理：文件删除失败（可能仍被占用）：" + file + "；" + ex.Message,
                        LogService.ErrorLevel.Warning);
                }
            }

            bool onlyIncompleteArtifactsBefore = true;
            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                if (!IsIncompleteWriteArtifact(name) && !IsSplitArchiveVolumeArtifact(name))
                {
                    onlyIncompleteArtifactsBefore = false;
                    break;
                }
            }

            if (failed == 0 && deleted > 0 && onlyIncompleteArtifactsBefore)
            {
                try
                {
                    if (Directory.GetFileSystemEntries(directory).Length == 0)
                    {
                        Directory.Delete(directory, false);
                        LogService_Write("降级清理：目录原本只含未完成写入中间文件，已清空并删除空目录："
                            + directory, LogService.ErrorLevel.Warning);
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    LogService_Write("降级清理：目录已清空但删除空目录失败：" + directory + "；" + ex.Message,
                        LogService.ErrorLevel.Warning);
                }
            }

            LogService_Write(matched > 0
                ? "降级清理：目录 " + directory + "，命中 " + matched + "，保护跳过 " + skipped
                    + "，删除调用返回 " + deleted + "，失败 " + failed
                : "降级清理：目录里没有匹配清理规则的文件（保留不动）：" + directory,
                LogService.ErrorLevel.Warning);
            return false;
        }

        private static bool IsSplitArchiveVolumeArtifact(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string lower = name.ToLowerInvariant();
            if (!HasVolumeSuffix(lower)) return false;
            string archiveName = lower.Substring(0, lower.Length - 4);
            string[] archiveExts = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };
            foreach (string ext in archiveExts)
                if (archiveName.EndsWith(ext, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool IsIncompleteWriteArtifact(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string lower = name.ToLowerInvariant();
            if (!lower.EndsWith(".tmp", StringComparison.Ordinal)) return false;
            string withoutTmp = lower.Substring(0, lower.Length - 4);
            if (HasVolumeSuffix(withoutTmp)) return true;
            string[] archiveExts = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };
            foreach (string ext in archiveExts)
                if (withoutTmp.EndsWith(ext, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool HasVolumeSuffix(string lowerName)
        {
            int dot = lowerName.LastIndexOf('.');
            if (dot < 0) return false;
            string number = lowerName.Substring(dot + 1);
            if (number.Length != 3) return false;
            foreach (char c in number)
                if (c < '0' || c > '9') return false;
            return true;
        }

        #endregion
        #region 孤儿进程清理与日志写入
        // 任务串行执行命令。仅保留最后一次成功登记的子进程，不重新按名称发现进程。
        // FILETIME 是系统创建进程时的原始 100ns 值；不能用任务时间下限代替精确身份。
        private static string BuildChildReceipt(JobLockSnapshot owner, int pid, long created)
        {
            if (owner == null || owner.Pid <= 0 || pid <= 0 || pid == owner.Pid || created <= 0
                || !Guid.TryParseExact(owner.JobId, "N", out _)
                || !DateTime.TryParseExact(owner.ProcessStartTime, "o", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTime parentStart) || parentStart.Kind != DateTimeKind.Utc
                || !DateTime.TryParseExact(owner.JobStartedAt, "o", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTime jobStart) || jobStart.Kind != DateTimeKind.Utc
                || jobStart < parentStart || jobStart.Year < 1601 || created < jobStart.ToFileTimeUtc()) return null;

            return string.Join("|", pid.ToString(CultureInfo.InvariantCulture), created.ToString(CultureInfo.InvariantCulture),
                owner.JobId, owner.Pid.ToString(CultureInfo.InvariantCulture), owner.ProcessStartTime, owner.JobStartedAt);
        }

        private static int RegisteredChildPid(JobLockSnapshot owner, string receipt)
        {
            if (string.IsNullOrEmpty(receipt) || receipt.Length > 192) return 0;
            string[] parts = receipt.Split('|');
            if (parts.Length != 6 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long created)) return 0;
            return receipt == BuildChildReceipt(owner, pid, created) ? pid : 0;
        }

        // 不使用 LoadState 的 .bak 回退来授权进程操作。锁、主状态和目录标记须属于同一活动任务。
        private static Dictionary<string, string> ReadActiveOwner(JobLockSnapshot owner, string jobId)
        {
            if (owner == null || owner.JobId != jobId || string.IsNullOrEmpty(owner.JobStartedAt)
                || FileSystemHelper.HasReparsePointAncestor(LockFilePath)
                || FileSystemHelper.HasReparsePointAncestor(StateFilePath)) return null;
            var state = TryParse(StateFilePath);
            string output = GetValue(state, JobOutputDirKey);
            if (GetValue(state, JobIdKey) != jobId || GetValue(state, JobStateKey) != StateActive
                || GetValue(state, JobStartedAtKey) != owner.JobStartedAt
                || !IsSafeOutput(output) || !HasOwnerMarker(output, jobId)) return null;
            return state;
        }

        // 在 Start 之前绑定本次同步工作线程的登记；日志、回调或重试期间都不能换成新任务。
        internal static Action<Process> CaptureChildRegistration(CancellationToken cancellation)
        {
            var job = _currentJob;
            if (job == null || !CanRegisterChild(job)) return null;
            return process => RecordSevenZipChild(process, job, cancellation);
        }

        private static bool CanRegisterChild(RegisteredJob job)
        {
            return job == _currentJob && job.ActivePublished && !job.FinishRequested
                && job.RegistrationThread == Thread.CurrentThread.ManagedThreadId
                && (job.HasFinishScope ? _finishScope?.OwnsCurrentJob == true : _finishScope == null);
        }

        private static void RecordSevenZipChild(Process process, RegisteredJob job, CancellationToken cancellation)
        {
            string stage = "身份";
            try
            {
                // SafeHandle 由调用者持有；此处不释放、不按 PID 重开。登记失败不妨碍正常压解。
                SafeProcessHandle child = process.SafeHandle;
                var elapsed = Stopwatch.StartNew();
                if (WaitForSingleObject(child, 0) == 0) return;
                string receipt = GetProcessTimes(child, out long created, out _, out _, out _)
                    ? BuildChildReceipt(job.Owner, process.Id, created) : null;
                // 互斥体只即时试取；两次短退让在闸和锁以外，100ms 是重试门槛，不封顶文件 I/O。
                for (int attempt = 0; receipt != null && attempt < 3; attempt++)
                {
                    if (attempt > 0 && (elapsed.ElapsedMilliseconds >= 100 || cancellation.IsCancellationRequested
                        || cancellation.WaitHandle.WaitOne(attempt == 1 ? 10 : 25) || elapsed.ElapsedMilliseconds >= 100)) break;
                    if (WaitForSingleObject(child, 0) == 0) return;
                    // 原有的首尝试不因刚收到取消而跳过；取消只截断后续退让和补写。
                    if (!CanRegisterChild(job)) break;
                    stage = "写入闸";
                    if (!MigrationGate.TryEnterWrite()) break;
                    try
                    {
                        stage = "状态互斥体";
                        using (var mutex = AcquireMutex(immediate: true))
                        {
                            if (mutex == null) continue;
                            stage = "原锁和主状态";
                            if (!CanRegisterChild(job) || (attempt > 0 && cancellation.IsCancellationRequested)
                                || FileSystemHelper.HasReparsePointAncestor(LockFilePath)) break;
                            using (var file = File.Open(LockFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                if (!MatchesOwnedLock(file, job.Owner)) break;
                                var state = ReadActiveOwner(job.Owner, job.Owner.JobId);
                                if (state == null) continue;
                                if (GetValue(state, JobOutputDirKey) != job.OutputDirectory) break;
                                stage = "子进程身份";
                                if (!MatchesChild(child, job.Owner, receipt, SevenZipComponents.SevenZipExePath)
                                    || !CanRegisterChild(job)) break;
                                // 上次发布结果不明时先查 active 主件；不把旧子、备份或同文跳写当本次发布。
                                if (GetValue(state, ChildReceiptKey) == receipt) return;
                                stage = "写入";
                                if (!WriteState(StateActive, job.Owner.JobId, job.OutputDirectory, job.Owner.JobStartedAt,
                                    GetValue(state, JobArchiveFormatKey), GetValue(state, JobOperationKey), receipt)) continue;
                                stage = "回读";
                                var primary = ReadActiveOwner(job.Owner, job.Owner.JobId);
                                if (GetValue(primary, JobOutputDirKey) == job.OutputDirectory
                                    && GetValue(primary, ChildReceiptKey) == receipt) return;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    { /* 临时占用可在原身份下短暂重试；下轮先复核主件。 */ }
                    finally { MigrationGate.ExitWrite(); }
                }
                if (WaitForSingleObject(child, 0) == 0) return;
            }
            catch (Exception) { /* 只记录固定阶段，不输出命令、路径或异常正文。 */ }
            LogService_Write("未能确认 7-Zip 子进程登记（" + stage + "）；缺少回执不能证明进程已退出",
                LogService.ErrorLevel.Warning);
        }

        // true 表示传入状态没有子进程回执（旧任务仍走原有产物判据），或按打开/等待结果判定登记进程已退出。
        // 有登记但无法证明归属、权限不足或结束超时：不继续碰可能仍在写入的产物。
        private static bool KillOrphanSevenZip(JobLockSnapshot owner, Dictionary<string, string> state)
        {
            string receipt = GetValue(state, ChildReceiptKey);
            if (receipt == null) return true;
            try
            {
                int pid = RegisteredChildPid(owner, receipt);
                if (pid == 0 || GetValue(state, JobStateKey) != StateActive
                    || IsSameProcessAlive(owner.Pid, string.Empty) != false) return false;
                using (var current = Process.GetCurrentProcess())
                {
                    if (pid == current.Id) return false;
                }

                using (SafeProcessHandle child = OpenProcess(QueryAndStop, false, pid))
                {
                    if (child.IsInvalid) return Marshal.GetLastWin32Error() == ErrorInvalidParameter;
                    if (WaitForSingleObject(child, 0) == 0) return true;

                    JobLockSnapshot latest = ReadJobLock();
                    var primary = ReadActiveOwner(latest, owner.JobId);
                    if (RegisteredChildPid(latest, receipt) != pid || GetValue(primary, ChildReceiptKey) != receipt
                        || GetValue(primary, JobOutputDirKey) != GetValue(state, JobOutputDirKey)
                        || !MatchesChild(child, latest, receipt, SevenZipComponents.SevenZipExePath)
                        || IsSameProcessAlive(owner.Pid, string.Empty) != false) return false;

                    // 一次 OpenProcess：取证、请求终止和有界等待始终指向同一内核对象。
                    if (!TerminateProcess(child, 1)) return WaitForSingleObject(child, 0) == 0;
                    return WaitForSingleObject(child, ChildExitWaitMs) == 0;
                }
            }
            catch (Exception ex)
            {
                LogService_Write("无法核实或结束登记的 7-Zip 子进程：" + ex.Message, LogService.ErrorLevel.Warning);
                return false;
            }
        }

        private static bool MatchesChild(SafeProcessHandle child, JobLockSnapshot owner, string receipt, string expectedImage)
        {
            if (owner == null || string.IsNullOrEmpty(receipt) || string.IsNullOrEmpty(expectedImage)
                || FileSystemHelper.HasReparsePointAncestor(expectedImage)
                || !GetProcessTimes(child, out long created, out _, out _, out _)) return false;
            int size = Marshal.SizeOf(typeof(ProcessBasicInformation));
            if (NtQueryInformationProcess(child, 0, out ProcessBasicInformation info, size, out int length) != 0
                || length != size || info.ParentPid.ToInt64() != owner.Pid
                || BuildChildReceipt(owner, info.Pid.ToInt32(), created) != receipt) return false;

            var image = new StringBuilder(32768);
            int capacity = image.Capacity;
            return QueryFullProcessImageName(child, 0, image, ref capacity)
                && string.Equals(image.ToString(), expectedImage, StringComparison.OrdinalIgnoreCase)
                && WaitForSingleObject(child, 0) == WaitTimeout;
        }

        // PROCESS_BASIC_INFORMATION 在 x86/x64 下均占六个指针宽度。查询失败或布局不符时拒绝处理，
        // 不退回对系统进程表的按名扫描，也不依赖易与 PID 重用交错的 MainModule 查询。
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1, PebBaseAddress, Reserved2, Reserved3, Pid, ParentPid;
        }

        private const uint QueryAndStop = 0x0400 | 0x0001 | 0x00100000; // QUERY_INFORMATION | TERMINATE | SYNCHRONIZE
        private const uint WaitTimeout = 258;
        private const uint ChildExitWaitMs = 2000;
        private const int ErrorInvalidParameter = 87;

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass,
            out ProcessBasicInformation information, int size, out int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
            out long kernel, out long user);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags,
            StringBuilder image, ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

        private static void LogService_Write(string message, LogService.ErrorLevel level)
        {
            try
            {
                new LogService().WriteLog(message, level);
            }
            catch
            {
                // 日志失败不影响恢复流程。
            }
        }

        #endregion

        #region 互斥体

        /// <summary>
        /// 互斥体的作用域包装：**Dispose 时先 ReleaseMutex、再关句柄**。
        ///
        /// 早先三个调用点都是 `using (var mutex = AcquireMutex())`，
        /// 退出作用域只关句柄、**从不 ReleaseMutex**。Windows 的语义是：
        /// 关闭句柄**不释放所有权**，所有权一直属于那条线程，直到线程退出或对象被销毁。
        /// 只要此刻还有另一个句柄（另一个实例正在 WaitOne），对象就不会销毁 ——
        /// 于是所有者线程已经没有句柄却仍「持有」互斥量，竞争者 `WaitOne(1000)`
        /// 必然超时（不是 AbandonedMutexException，因为所有者线程还活着），
        /// 下面那段「上个主人横死」的恢复分支在这种最常见的争用形态下根本不会触发。
        ///
        /// 后果是竞争失败方在 MarkTaskStarted / MarkTaskFinished / CleanupStaleTask
        /// 里全部**静默放弃**：收尾丢失、崩溃保护建不起来、启动恢复被跳过。
        /// </summary>
        private sealed class MutexScope : IDisposable
        {
            private readonly Mutex _mutex;
            private bool _owned;

            public MutexScope(Mutex mutex)
            {
                _mutex = mutex;
                _owned = true;
            }

            public void Dispose()
            {
                if (_mutex == null) return;

                if (_owned)
                {
                    _owned = false;
                    try
                    {
                        // 必须在关句柄之前显式交还所有权。
                        _mutex.ReleaseMutex();
                    }
                    catch
                    {
                        // 非持有线程调用会抛 ApplicationException；
                        // 那种情况下所有权随线程/对象销毁收敛，关句柄仍然是对的。
                    }
                }

                try { _mutex.Dispose(); } catch { /* 释放失败无碍 */ }
            }
        }

        private static MutexScope AcquireMutex(bool immediate = false, int retries = 1)
        {
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(false, MutexName);

                bool acquired = false;

                // retries > 1：有界重试（收尾路径用）。
                // 单次 WaitOne 失败可能只是刚好撞上一个毫秒级的写入方；
                // 收尾被丢弃可能让产物在后续恢复中被当成崩溃残片清理，
                // 值得在这条路径上多试几次。等待预算由调用方按次数换算，不会无限等。
                int attempts = retries < 1 ? 1 : retries;

                for (int attempt = 0; attempt < attempts && !acquired; attempt++)
                {
                    try
                    {
                        acquired = mutex.WaitOne(immediate ? 0 : StateMutexWaitMs);
                    }
                    catch (AbandonedMutexException)
                    {
                        // 上一个持有者没 ReleaseMutex 就退出了（进程被杀、线程异常终止）。
                        // 关键：这种情况下本线程**已经拿到**互斥体，异常只是通知「上一个主人是横死的」。
                        // 早先这里被外层 catch 一并吞掉、返回 null，于是「清理残留」这条路径
                        // 恰好在上一次崩溃之后最需要它的时候静默失效 —— 锁和 active 状态会一直留在盘上，
                        // 下次启动仍能清（PID 已死），但当次调用完全没做事，且不留任何痕迹。
                        acquired = true;
                    }

                    if (!acquired && attempt + 1 < attempts)
                    {
                        Thread.Sleep(FinishMutexRetrySleepMs);
                    }
                }

                if (!acquired)
                {
                    mutex.Dispose();
                    return null;
                }

                return new MutexScope(mutex);
            }
            catch
            {
                if (mutex != null)
                {
                    try { mutex.Dispose(); } catch { /* 释放失败无碍 */ }
                }
                return null;
            }
        }

        #endregion
    }
}
