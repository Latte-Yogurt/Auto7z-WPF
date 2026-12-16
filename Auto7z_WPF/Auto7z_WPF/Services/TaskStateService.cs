using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 任务进行中的状态持久化，用于崩溃后清理残留产物（分卷残片、半截归档）。
    ///
    /// 设计要点（job.lock 为真相源 + JSON 状态机 + 原子写 + 交叉验证）：
    ///
    /// 1. 状态文件 TaskState.json 用扁平键存一个 job 对象（JsonConfig 只支持顶层扁平对象，
    ///    故不嵌套），键为 JobId / JobState / JobOutputDir / JobStartedAt；
    /// 2. job.lock 独占创建（CREATE_NEW），内容为 jobId + PID + startedAt，
    ///    与 JSON 的 JobId 交叉验证，防止「JSON 是旧任务的、锁是新任务的」张冠李戴；
    /// 3. 所有写 JSON 都走原子路径：写同目录 .tmp → fsync 落盘 → File.Replace 到目标并备份 .bak；
    /// 4. 读 JSON 失败时回退 .bak；两者都坏则走保守清理（不删任何文件）；
    /// 5. 跨进程用命名互斥体串行化「开始任务 / 结束任务 / 启动恢复」三段临界区；
    /// 6. 恢复时检查锁文件里的 PID 是否还活着：活着说明任务正在进行，跳过清理，
    ///    否则第二个实例启动时会把第一个实例进行中的任务目录误删。
    ///
    /// 状态机：active → （崩溃后）cleaning → done。done 之后只删锁、不动文件。
    /// </summary>
    public static class TaskStateService
    {
        private const string StateFileName = "TaskState.json";
        private const string StateBackupFileName = "TaskState.json.bak";
        private const string LockFileName = "job.lock";

        /// <summary>
        /// 产物目录里的**所有权标记**文件名（BUG-04）。
        ///
        /// 它证明「这个目录是 Auto7z 为某个 JobId 建出来的」，而不是靠
        /// 「目录名长得像」来猜。只在任务进行期间存在：
        /// 正常结束时会删掉，所以用户拿到的产物目录里看不到它；
        /// 崩溃后它会留下，而那种目录本来就是要被清理的残片。
        /// </summary>
        private const string OwnerMarkerFileName = ".auto7z-owner";

        private const string JobIdKey = "JobId";
        private const string JobStateKey = "JobState";
        private const string JobOutputDirKey = "JobOutputDir";
        private const string JobStartedAtKey = "JobStartedAt";
        private const string JobArchiveFormatKey = "JobArchiveFormat";
        private const string JobOperationKey = "JobOperation";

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
        /// 超预算不是失败 —— 那说明搬迁确实在进行中，此时跳过收尾、
        /// 由下次启动的 RecoverUnderLock 收敛是安全的（理由见 MarkTaskFinished）。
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
        /// 10 秒是「退避重试 + 封顶 1s 间隔」下的上限；实际绝大多数情况第一次就删掉了。
        /// </summary>
        private const int DeleteRetryBudgetMs = 10000;

        /// <summary>等待写入闸时每次重试之间的退让时间（毫秒）。</summary>
        private const int FinishGateRetrySleepMs = 5;

        /// <summary>
        /// 收尾路径抢状态互斥体的重试次数（配合 1000ms 的 WaitOne，总预算 5 秒）。
        ///
        /// **为什么收尾不能被一次竞争挡住**：收尾失败时磁盘上留下的是
        /// 「state=active + job.lock + 产物目录里的 .auto7z-owner」——
        /// 正是下次启动眼里的「标准崩溃现场」，一份**已经成功交付**的产物
        /// 会在下次启动被判为崩溃残片精确删除。这是纯数据丢失，且不留日志。
        ///
        /// 竞争来源是真实存在的：另一个实例的 CleanupStaleTask 在持锁期间
        /// 会逐个杀孤儿 7z 进程（每进程 WaitForExit(2000) + 5×200ms 重试），
        /// 持锁时间远超一次 WaitOne。
        /// </summary>
        private const int FinishMutexRetryCount = 5;

        /// <summary>收尾重试互斥体时每次之间的退让时间（毫秒）。</summary>
        private const int FinishMutexRetrySleepMs = 50;

        // 跨进程命名互斥体：串行化「开始/结束/恢复」三段，防止两个进程同时读写状态文件。
        private const string MutexName = @"Local\Auto7z_TaskState";

        private static readonly UTF8Encoding _utf8NoBom = new UTF8Encoding(false);

        /// <summary>
        /// **本进程当前正在记录的那个任务**的 jobId；没有任务时为 null。
        ///
        /// 存在的理由是一条真实的数据丢失路径：`MarkTaskFinished` 没有参数，
        /// 只能从状态文件里读出「产物目录」再清状态、删标记、删锁。
        /// 而程序允许两个实例并存（`App.xaml.cs` 里交接失败时第二实例会自己接着跑），
        /// 第二实例的 `MarkTaskStarted` 在 `job.lock` 的 CREATE_NEW 处失败 → 它全程没有自己的状态，
        /// 但它收尾时读到的却是**第一个实例**的 active 状态：
        /// 于是它删掉第一个（仍在跑的）任务的 `.auto7z-owner`、把状态改写成 done、删掉对方的锁。
        /// 之后第一个实例若崩溃，其残留目录既无锁也无标记 —— 恢复侧只能保守清理，
        /// 那份残片永远清不掉；反过来，标记被外人删掉也可能让恢复误删别人的目录。
        ///
        /// 现在收尾必须持有「本进程建过的 jobId」并与状态文件里的 JobId 一致才动盘。
        /// </summary>
        private static string _currentJobId;

        private static string StateFilePath => Path.Combine(AppPaths.DataDirectory, StateFileName);
        private static string BackupFilePath => Path.Combine(AppPaths.DataDirectory, StateBackupFileName);
        private static string LockFilePath => Path.Combine(AppPaths.DataDirectory, LockFileName);

        #region 对外接口

        /// <summary>任务真正开始前写入：独占建锁 + 原子写 state=active。</summary>
        /// <param name="outputDirectory">本任务的产物目录（随机安全目录），异常退出后要清理的就是它。</param>
        public static void MarkTaskStarted(string outputDirectory)
        {
            MarkTaskStartedWithFormat(outputDirectory, string.Empty, string.Empty);
        }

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
            if (string.IsNullOrWhiteSpace(outputDirectory)) return false;

            // 先取写入闸，并把恢复、锁、状态与 owner 标记建立整体罩住。
            if (!MigrationGate.TryEnterWrite())
            {
                LogService_Write(
                    "数据目录搬迁期间无法建立任务崩溃保护，已拒绝启动任务：" + outputDirectory,
                    LogService.ErrorLevel.Warning);
                return false;
            }

            string pendingJobId = null;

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

                    RecoverUnderLock();
                    if (!TryCreateLock(out string jobId, out string startedAt))
                    {
                        LogService_Write(
                            "未能建立 job.lock，已拒绝启动任务（锁可能仍被活动或待清理任务占用）："
                            + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        return false;
                    }

                    pendingJobId = jobId;
                    _currentJobId = jobId;

                    // 先写 active 状态，再由 WriteOwnerMarker 创建目录并写归属标记。
                    WriteState(StateActive, jobId, outputDirectory, startedAt, archiveFormat, operation);
                    if (!IsPersistedJob(jobId, StateActive, outputDirectory))
                    {
                        LogService_Write(
                            "任务状态未能持久化，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        TryRollbackLockForJob(jobId);
                        _currentJobId = null;
                        return false;
                    }

                    if (!WriteOwnerMarker(outputDirectory, jobId))
                    {
                        LogService_Write(
                            "所有权标记未能持久化，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        // 只在 done 状态确实落盘后撤锁；失败时保留 active+lock，
                        // 让外层 finally/下次启动依照同一 JobId 收敛，不留下无锁假状态。
                        WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                        if (IsPersistedJob(string.Empty, StateDone, string.Empty))
                        {
                            TryRollbackLockForJob(jobId);
                            _currentJobId = null;
                            TryDeleteEmptyGeneratedDirectory(outputDirectory);
                        }
                        return false;
                    }
                    if (!HasOwnerMarker(outputDirectory, jobId))
                    {
                        LogService_Write(
                            "所有权标记写入后复核失败，已拒绝启动任务：" + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        return false;
                    }
                }

                // 只有 active 状态与 owner 标记都已经落盘才启动看门狗。
                WatchdogLauncher.Start();
                return true;
            }
            catch (Exception ex)
            {
                // 登记阶段已创建的锁只在仍能证明属于本次 JobId 时回滚。
                if (!string.IsNullOrEmpty(pendingJobId))
                {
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
                            else if (IsPersistedJob(pendingJobId, StateActive, outputDirectory))
                            {
                                WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                                if (IsPersistedJob(string.Empty, StateDone, string.Empty))
                                {
                                    RemoveOwnerMarker(outputDirectory);
                                    TryRollbackLockForJob(pendingJobId);
                                    _currentJobId = null;
                                    TryDeleteEmptyGeneratedDirectory(outputDirectory);
                                }
                            }
                            else
                            {
                                TryRollbackLockForJob(pendingJobId);
                                _currentJobId = null;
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
                MigrationGate.ExitWrite();
            }
        }

        private static bool IsPersistedJob(string jobId, string stateName, string outputDirectory)
        {
            Dictionary<string, string> state = LoadState();
            return state != null
                && string.Equals(GetValue(state, JobIdKey) ?? string.Empty, jobId ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(GetValue(state, JobStateKey) ?? string.Empty, stateName ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(GetValue(state, JobOutputDirKey) ?? string.Empty, outputDirectory ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryMarkRecoveredJobDoneAndReleaseLock(string outputDirectory, string jobId,
            bool removeOwnerMarker = false)
        {
            WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
            if (!IsPersistedJob(string.Empty, StateDone, string.Empty))
            {
                LogService_Write(
                    "崩溃恢复：无法持久化 done 状态，保留 job.lock 供下次恢复；目录：" + outputDirectory,
                    LogService.ErrorLevel.Warning);
                return false;
            }

            // 状态收敛不等于自动取得目录所有权。完整归档/安全保留都只能删除与原任务 JobId 一致的标记。
            if (removeOwnerMarker && HasOwnerMarker(outputDirectory, jobId))
                RemoveOwnerMarker(outputDirectory);
            TryDeleteLock();
            return true;
        }

        private static void TryRollbackLockForJob(string jobId)
        {
            try
            {
                if (string.Equals(ReadLockJobId(), jobId, StringComparison.Ordinal))
                    TryDeleteLock();
            }
            catch
            {
                // 只回滚可证明由本次建立的锁。
            }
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
        /// <summary>任务结束（成功/失败/取消）后调用：原子写 state=done，再删锁。</summary>
        public static void MarkTaskFinished()
        {
            // **收尾必须收敛，不能因为一次 100ms 的锁竞争就永久放弃。**（P1-B）
            //
            // 这里有两个互相拉扯的要求，两个都不能丢：
            //
            //   ① 拿不到闸时**不能**去改状态与锁（P1-1，RC 阻断项）
            //      搬迁持闸时，TaskState.json 与 job.lock 都属于「正在被搬走的那棵树」。
            //      此时删锁会留下「active + 无锁」或「锁已被复制走」的假现场，
            //      下次启动会按崩溃删除用户已生成的产物。
            //
            //   ② 也不能「试一次就拿不到、直接 return」（P1-B）
            //      LogService.WriteLog 在持读锁期间做目录创建 / 打开 / 写入 / 关闭。
            //      磁盘或网络路径短暂卡顿超过 100ms，收尾就会被**静默丢弃**：
            //      状态停在 active、锁还在、而 PID 随后退出 —— 下次启动
            //      正是一个标准的「崩溃残留」现场，产物会被 DeleteOutputDirectory 清掉。
            //      一次普通的日志 I/O 抖动，就足以让**已经成功完成**的任务产物消失。
            //
            // 解法：**有界重试**。不是无限等（那会拖住 UI 线程、也可能永远等不到），
            // 而是在一个明确的时间预算内反复尝试，任何一次成功就完整做完收尾。
            //
            // 预算取 <see cref="FinishGateBudgetMs"/>：足够跨过常见的日志 I/O 抖动
            // 与搬迁的复制阶段，又不至于让任务结束明显卡顿。
            // 超预算仍未取到闸 —— 说明搬迁正在进行中，此时返回是安全的：
            // 搬迁结束后下一次启动的 RecoverUnderLock 会按「锁 + active」收敛，
            // 那条路径有所有权标记校验，不会误删产物。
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
                    return;
                }

                if (budget.ElapsedMilliseconds >= FinishGateBudgetMs) break;

                // 短暂退让后重试。5ms 足以让出 CPU，又不会让重试次数膨胀。
                Thread.Sleep(FinishGateRetrySleepMs);
            }

            if (!entered)
            {
                // 预算耗尽：搬迁仍在进行。这时**什么都不动**是安全的，
                // 理由见上面 ①。不写日志 —— 日志写入同样要取闸，此刻写出去也是丢弃。
                return;
            }

        #endregion
        #region 状态收敛与降级
            try
            {
                bool finished = false;

                using (var mutex = AcquireMutex(immediate: false, retries: FinishMutexRetryCount))
                {
                    if (mutex != null)
                    {
                        // 先读出本次任务的产物目录，再写 done 把它清掉。
                        // 本方法没有目录参数（调用点分散在压缩/解压/取消/失败各处），
                        // 目录事实只存在于状态文件里 —— 读完就没得再问了。
                        string currentJobId = _currentJobId;

                        // **只收自己那个任务**（见 _currentJobId 的说明）。
                        //
                        // 状态文件是全局单槽，但程序允许两个实例并存：
                        // 第二个实例的 MarkTaskStarted 在建锁处失败，它没有自己的状态，
                        // 收尾时读到的却是第一个实例的 active 记录。
                        // 若不加这道比对，它会把对方（仍在跑）的标记与锁一起清掉。
                        if (!string.IsNullOrEmpty(currentJobId))
                        {
                            Dictionary<string, string> state = LoadState();
                            string stateJobId = GetValue(state, JobIdKey);

                            if (string.Equals(stateJobId, currentJobId, StringComparison.Ordinal))
                            {
                                string outputDir = GetValue(state, JobOutputDirKey);

                                WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);

                                // **正常结束时删掉所有权标记，让产物目录保持干净。**
                                //
                                // 标记只在「任务进行中」有意义：它的用途是让崩溃恢复能确认
                                // 「这个目录确实是我的」。任务正常收尾后目录归用户所有，
                                // 里面不该多出一个隐藏文件。
                                //
                                // 顺序是有意的：先写 done、再删标记。反过来（先删标记后写 done）
                                // 若中间崩溃，留下的是「active + 无标记」的目录 ——
                                // 恢复会因缺少归属证据而不敢删，凭空多出一份残片。
                                RemoveOwnerMarker(outputDir);

                                TryDeleteLock();
                            }

                            _currentJobId = null;
                        }

                        finished = true;
                    }
                }

                if (!finished)
                {
                    // **拿不到互斥体时不能什么都不做。**
                    //
                    // 早先这里直接 return，磁盘上留下的是
                    //   TaskState.json = active、job.lock 在、产物目录里 .auto7z-owner 在
                    // —— 正是下次启动眼里的「标准崩溃现场」，
                    // 于是一份**已经成功交付**的产物会被 DeleteOutputDirectory 精确删掉。
                    //
                    // 退而求其次：只摘掉本次任务的所有权标记。标记消失后恢复侧
                    // 走 ConservativeCleanup（清状态、删锁、**绝不删文件**），
                    // 产物目录保住，代价只是残留状态需要下一次启动收敛。
                    DetachOwnershipMarkerForCurrentJob();
                }
            }
            catch (Exception ex)
            {
                // 写失败留着旧状态：下次启动会按锁 + active 再走一遍清理，幂等收敛。
                //
                // **但这是一条会删产物的路径，必须留痕。**
                //
                // 收尾失败留下的现场是「active + job.lock + .auto7z-owner 都在」，
                // 也就是下次启动眼里的标准崩溃现场 —— 若此时任务其实已经成功，
                // 那份产物就会在下一次启动时被当成残片删掉。用户看到的是
                // 「压完了，重启后没了」，而日志里原先一个字都没有。
                LogService_Write(
                    "任务收尾（MarkTaskFinished）失败，崩溃保护状态未能收敛，"
                    + "下次启动可能按崩溃现场处理其产物目录：" + ex.Message,
                    LogService.ErrorLevel.Warning);
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
        }

        /// <summary>
        /// 收尾未能拿到互斥体时的降级处理：**只**摘掉本进程那个任务的所有权标记。
        ///
        /// 为什么不退一步去写状态：状态文件的写入同样要互斥体保护，
        /// 拿不到就写会把这个文件写成两半。而标记只是一个「归属证据」文件，
        /// 删它是幂等的、也不改变任务本身的状态。
        ///
        /// 这一步必须做：没有它，一份已成功的产物会因为一次互斥体竞争
        /// 而在下次启动时被当成崩溃残片删掉（纯数据丢失，且不留日志）。
        /// </summary>
        #endregion
        #region 收尾降级：摘除所有权标记
        private static void DetachOwnershipMarkerForCurrentJob()
        {
            try
            {
                string currentJobId = _currentJobId;
                if (string.IsNullOrEmpty(currentJobId)) return;

                Dictionary<string, string> state = LoadState();
                if (!string.Equals(GetValue(state, JobIdKey), currentJobId, StringComparison.Ordinal)) return;

                RemoveOwnerMarker(GetValue(state, JobOutputDirKey));

                _currentJobId = null;

                LogService_Write("任务收尾未能取得状态互斥体：已摘除所有权标记，产物目录将在下次启动被保守保留",
                    LogService.ErrorLevel.Warning);
            }
            catch
            {
                // 降级路径本身失败也只能放过：真正的主流程是任务已经交付。
            }
        }

        /// <summary>
        /// 启动时调用：检查上次是否有未完成任务，有则清理残留产物目录。
        /// 先拿互斥体，拿不到说明有实例在跑，直接跳过恢复。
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
                        // 另一个实例正在跑：跳过恢复是正确的（否则会误删它正在写的目录），
                        // 但「这次没做恢复」本身值得留痕 —— 用户随后看到残留时会需要这个线索。
                        LogService_Write(
                            "另一个实例正在运行，本次启动跳过崩溃残留恢复（残留目录留待下次启动处理）",
                            LogService.ErrorLevel.Info);
                        return;
                    }

                    RecoverUnderLock();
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
            bool lockExists = File.Exists(LockFilePath);
            Dictionary<string, string> state = LoadState();

            string jobId = GetValue(state, JobIdKey);
            string jobState = GetValue(state, JobStateKey);
            string outputDir = GetValue(state, JobOutputDirKey);

            // **入口先落一条「我开始跑了」的诊断。**
            //
            // 现场反馈里最难查的一点是「整个过程没有任何日志」：用户只知道残留还在，
            // 却分不清是「恢复没跑」「判定失败」还是「删除被拒」。
            // 有了这一条，任何一次恢复尝试都至少留下一个起点，
            // 后面缺哪一段就一目了然。
            //
            // 级别用 Info：正常启动时没有残留也会有这一条，不该污染问题日志。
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
                    // 有 active/cleaning 状态却没有锁：锁被人为删了或异常丢失。
                    // 拿不准就不删任何文件，只清空 job 并记一条告警。
                    LogService_Write("任务状态异常：有未完成任务标记但锁文件缺失，已清空状态、保留磁盘文件", LogService.ErrorLevel.Warning);
                    ClearJob();
                    return;
                }

                // job 为空或 done：无残留。清掉可能残留的旧状态文件，保持磁盘干净。
                if (state != null && jobId.Length > 0) ClearJob();
                return;
            }

            // —— 锁存在 ——
            string lockJobId = ReadLockJobId();
            int lockPid = ReadLockPid();
            string lockStartTime = ReadLockStartTime();

            // 关键安全检查：锁里的进程还活着 = 任务正在进行，跳过清理。
            // 没有这一步，第二个实例启动时会误删第一个实例正在写的任务目录。
            //
            // **必须连进程启动时间一起比，不能只看 PID（P2-02）。**
            //
            // Windows 会重用 PID。程序崩溃后重启，若旧 PID 恰好被分配给了
            // 另一个无关进程：
            //
            //     Process.GetProcessById(旧PID) 成功
            //     ⇒ 误判「原任务还在跑」⇒ 跳过清理
            //     ⇒ 旧 job.lock 一直留着 ⇒ active 状态永远收敛不了
            //     ⇒ 新任务 MarkTaskStarted 的 CREATE_NEW 也会失败
            //
            // 结果是任务状态恢复长期卡住、新一轮的崩溃保护建立不起来。
            // 同一 PID + 同一启动时间才可能是同一个进程。
            //
            // **三态而不是布尔**：`Unknown`（锁文件读不到 PID、跨会话/高完整性级别
            // 进程拒绝查询、StartTime 读不到）必须走保守清理 —— 只清锁与状态、
            // 绝不删文件。早先这种情况被判成「已死」，于是另一份以管理员身份运行的
            // 实例正在写的产物目录会被直接删掉（还会杀掉它的 7z 子进程）。
            //
            // 顺序是刻意的：先问「能不能查」（LockOwnerInspectionBlocked），
            // 查不了就直接归入 Unknown，不再让 IsSameProcessAlive 的布尔结果
            // 替它答「已死」这个题。
            ProcessLiveness liveness;

            if (lockPid <= 0 || LockOwnerInspectionBlocked(lockPid))
            {
                liveness = ProcessLiveness.Unknown;
            }
            else
            {
                // 同一 PID + 同一启动时间才可能是同一个进程（P2-02 的身份判据）。
                liveness = IsSameProcessAlive(lockPid, lockStartTime)
                    ? ProcessLiveness.Alive
                    : ProcessLiveness.Dead;
            }

            if (liveness == ProcessLiveness.Alive)
            {
                // 任务正在进行，任何文件都不能动。
                //
                // **留痕（Info）**：这条分支以前完全静默。当用户报告「残留没被清理」时，
                // 「锁里的进程被判定为还活着」与「根本没走到清理」在日志上看起来一模一样。
                // 写一条就能直接区分 —— 尤其是 PID 被重用时，用户会看到
                // 「PID 6672 仍存活」而那个进程其实与他无关。
                LogService_Write(
                    "崩溃恢复：锁文件里的进程仍存活（PID=" + lockPid
                    + "），判定为任务正在进行，本次跳过清理并保留产物目录："
                    + (string.IsNullOrEmpty(outputDir) ? "(未记录)" : outputDir),
                    LogService.ErrorLevel.Info);
                return;
            }

            if (liveness == ProcessLiveness.Unknown)
            {
                ConservativeCleanup("无法确认锁文件里记录的进程是否仍在运行");
                return;
            }

            // JSON 损坏且 .bak 也坏：无法定位产物目录，保守清理（不删文件）。
            if (state == null)
            {
                ConservativeCleanup("状态文件与备份均损坏");
                return;
            }

            // jobId 缺失或与锁内容不一致：交叉验证失败，保守清理（不删文件）。
            if (string.IsNullOrEmpty(jobId) || !string.Equals(jobId, lockJobId, StringComparison.Ordinal))
            {
                ConservativeCleanup("任务标识与锁文件不一致");
                return;
            }

            // state=done：产物已完整，只删锁，不动文件。
            if (jobState == StateDone)
            {
                LogService_Write(
                    "崩溃恢复：状态已是 done（产物已完整交付），只清锁、不动磁盘文件"
                    + (string.IsNullOrEmpty(outputDir) ? string.Empty : "：" + outputDir),
                    LogService.ErrorLevel.Info);
                TryDeleteLock();
                return;
            }

        #endregion
        #region 精确清理入口与完整性判定
            // state=active/cleaning 且产物目录有值：精确清理。
            if (jobState == StateActive || jobState == StateCleaning)
            {
                if (!string.IsNullOrWhiteSpace(outputDir))
                {
                    // 先标记进入清理阶段：清理中途再崩溃，下次仍能重扫（幂等）。
                    WriteState(StateCleaning, jobId, outputDir, GetValue(state, JobStartedAtKey),
                        GetValue(state, JobArchiveFormatKey), GetValue(state, JobOperationKey));

                    // **把 jobId 一起传下去**：删除前要靠它核对目录里的所有权标记。
                    // 只传路径的话，删除侧就只剩「名字格式」这一条判据 —— 那正是 BUG-04。
                    //
                    // **删除前先落一条日志。**
                    //
                    // 早先只有「删不掉」才写日志，真正的删除是静默的。于是最常见的
                    // 一种现场完全不可追：用户崩溃后重启，恢复流程把半套分卷删掉了，
                    // 而日志里一个字都没有 —— 用户来问「我压了一大半的东西去哪了」，
                    // 开发者手上没有任何记录可查，只能靠猜。
                    //
                    // 崩溃清理删的是**用户的磁盘内容**，这类动作必须留下「谁、为什么、
                    // 删了哪里」三条信息，且要在删除**之前**写：删到一半进程被杀，
                    // 这条日志仍然在。
                    //
                    // **先判「产物是否已经完整落地」，再决定删不删。**
                    //
                    // 这是 2.5.5 修的一条**数据丢失**：压缩完成之后、算校验值期间被强杀，
                    // 归档已经是完整可用的，但状态仍停在 active —— 恢复侧把它当半套残片
                    // 整目录删掉。v2.5.4 只修了「用户点取消」这条路径，
                    // **崩溃这条路径上同一个错误仍然存在**（见 ReleaseFix 缺陷 2 的说明）。
                    //
                    // 判定放在这里而不是 DeleteOutputDirectory 内部：那里只负责「怎么删」，
                    // 「该不该删」属于恢复策略，混在一起会让删除函数同时承担两种职责。
                    //
                    // **判定之前必须先回收孤儿 7z 进程。**
                    //
                    // 父进程被强杀后，7z.exe 会成为孤儿并继续往分卷里写 —— 它还持有句柄。
                    // 此时跑 `7z t` 只会得到 `Access is denied`（被占用），
                    // 于是判定落到「查不清」。而「查不清」的处置是**保留且不写 done**，
                    // 结果就是残留永远收敛不了：每次启动都重判、每次都查不清。
                    //
                    // 这个顺序错误是实测抓到的回归：crashrecover_test 的场景 B
                    // （强杀后立刻重启）因此从「已清理」退化成「目录仍在、状态卡在 cleaning」。
                    // 先把孤儿杀掉，句柄释放，判定才有意义。
                    KillOrphanSevenZip();

                    ProductSetVerdict verdict = JudgeProductSet(outputDir, GetValue(state, JobArchiveFormatKey), GetValue(state, JobOperationKey));

                    if (verdict == ProductSetVerdict.Complete)
                    {
                        LogService_Write(
                            "崩溃恢复：产物目录里已有**完整可用**的归档，按「已完成」处理，"
                            + "只清状态与锁、保留产物（状态=" + jobState + "）：" + outputDir,
                            LogService.ErrorLevel.Warning);

                        TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                        return;
                    }

                    if (verdict == ProductSetVerdict.Unknown)
                    {
                        // 不能删未知内容，但已确认旧进程退出：持久化 done 后解除旧锁，避免永久阻塞新任务。
                        LogService_Write(
                            "崩溃恢复：无法判定产物是否完整（文件可能被其它程序占用或无权限），"
                            + "保留产物目录并解除过期任务锁；请人工检查该目录：" + outputDir,
                            LogService.ErrorLevel.Warning);
                        TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                        return;
                    }

                    // 判定之后的所有处置都收进独立方法：RecoverUnderLock 本身已经
                    // 背着「锁/状态/PID 三态」的判断，再塞进「完整性判定 + 三种结论」
                    // 就超过了单方法行数硬线（实测 270 行，CLEAN-3 报错），
                    // 读的人也很难在一屏里看完整条恢复路径。
                    CleanupConfirmedResidue(outputDir, jobId, jobState, verdict,
                        GetValue(state, JobArchiveFormatKey), GetValue(state, JobOperationKey));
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
        /// <summary>
        /// 产物被判定为「确认是残片」之后的处置：执行清理并按结果收敛状态。
        ///
        /// 从 <see cref="RecoverUnderLock"/> 里抽出来，只做这一件事：
        /// 它已经确认「状态=active/cleaning + 锁在 + 进程已死 + 有产物目录」，
        /// 这里负责决定**删到什么程度**以及**状态怎么收敛**。
        /// </summary>
        /// <param name="outputDir">产物目录。</param>
        /// <param name="jobId">本次任务的 JobId。</param>
        /// <param name="jobState">清理前的状态（仅用于日志）。</param>
        private static void CleanupConfirmedResidue(string outputDir, string jobId, string jobState,
            ProductSetVerdict verdict, string archiveFormat, string operation)
        {
            // **判定已在本方法的调用方（RecoverUnderLock）完成**：孤儿 7z 已经回收、
            // `7z t` 已经跑过，这里直接采用那个结论。
            //
            // 早先本方法里又完整跑了一遍 KillOrphanSevenZip + JudgeProductSet：同一轮恢复
            // 两次杀孤儿、两次 7z t（大分卷上多花数分钟），而且两次判定之间磁盘状态可能
            // 变化（句柄已释放、进程已死）—— 第一次判「残片该删」、第二次可能变成
            // Unknown 而保留产物，结论互相矛盾。
            //
            // **但时间余量是必需的**（2026-12-14 回归修复）：C/D 场景（压缩已完成、
            // 算校验值期间被强杀）实测证明，调用方那次判定可能仍处在「7z 句柄刚释放、
            // 目录里还有未 rename 的中间件」的窗口里，判成 Incomplete；原版靠本方法
            // 内**第二次**判定拿到额外时间而收敛为 Complete。删掉这次判定等于删掉
            // 那段余量，完整归档会被当残片整目录删除 —— 这是真实的数据丢失。
            //
            // **只在「目录里确实有归档候选」时才复核。** 纯 `.tmp` 目录（G 场景：
            // 孤儿 7z 仍在写分卷中间件）没有可复核的对象，给它加延迟只会把删除推迟
            // 到孤儿把文件占得更死的时候，反而删不掉（实测 G 从「已清理」退化成
            // 「剩 big.7z.001.tmp」）。这两种情形必须分开处理。
            if (verdict == ProductSetVerdict.Incomplete && HasArchiveCandidate(outputDir))
            {
                Thread.Sleep(500);
                verdict = JudgeProductSet(outputDir, archiveFormat, operation);
            }

            if (verdict == ProductSetVerdict.Complete)
            {
                LogService_Write(
                    "崩溃恢复：产物目录里已有**完整可用**的归档，按「已完成」处理，"
                    + "只清状态与锁、保留产物（状态=" + jobState + "）：" + outputDir,
                    LogService.ErrorLevel.Warning);

                TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                return;
            }

            if (verdict == ProductSetVerdict.Unknown)
            {
                // 查不清时保留目录内容并结束这个过期任务，避免 cleaning/job.lock 永久阻塞后续任务。
                // 先持久化 done，再删除锁；若状态写入失败，异常会阻止删除锁，下次启动仍可恢复。
                LogService_Write(
                    "崩溃恢复：无法判定产物是否完整（文件可能被其它程序占用或无权限），"
                    + "保留产物目录并解除过期任务锁；请人工检查该目录：" + outputDir,
                    LogService.ErrorLevel.Warning);
                TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);
                return;
            }

            // 到这里判定为「确认是残片」，准备清理。
            //
            // **日志必须如实描述将要做什么，不能先断言「目录带所有权标记」。**
            // 早先这条日志写死了「目录带本次 JobId 的所有权标记」，
            // 但带不带标记要到 DeleteOutputDirectory 里才知道 ——
            // 实测出现过「上一行说带标记、下一行就说缺少标记」的自相矛盾，
            // 用户拿这种日志来问，只能靠猜哪句是真的。
            // 现在先把「有没有标记」问清楚，再按真实情况措辞。
            bool hasMarker = HasOwnerMarker(outputDir, jobId);

            LogService_Write(
                "崩溃恢复：上次任务未正常结束，正在清理其产物目录（判定依据：状态="
                + jobState + "，锁存在且其进程已退出，"
                + (hasMarker
                    ? "目录带本次 JobId 的所有权标记，将整目录删除"
                    : "目录没有任何所有权标记，将删除未完成写入文件及不完整分卷")
                + "）。 目标：" + outputDir,
                LogService.ErrorLevel.Warning);

            CleanupDisposition disposition = DeleteOutputDirectory(outputDir, jobId);
            bool released = TryMarkRecoveredJobDoneAndReleaseLock(outputDir, jobId, removeOwnerMarker: true);

            if (disposition == CleanupDisposition.Deleted)
            {
                LogService_Write(
                    released
                        ? "崩溃恢复：残留产物目录已清理：" + outputDir + "（状态已置 done、锁已删除）"
                        : "崩溃恢复：产物目录已清理，但 done 状态未落盘，保留 job.lock 待重试：" + outputDir,
                    LogService.ErrorLevel.Warning);
            }
            else
            {
                LogService_Write(
                    released
                        ? "崩溃恢复：为保护无法确认归属或仍被占用的内容，保留产物目录并解除过期任务锁；请人工检查目录：" + outputDir
                        : "崩溃恢复：为保护无法确认归属或仍被占用的内容，保留产物目录；done 状态未落盘，保留 job.lock 待重试：" + outputDir,
                    LogService.ErrorLevel.Warning);
            }
        }
        /// <summary>
        /// 保守清理：只删锁、清状态，绝不删任何用户文件。
        /// 现有产物是「<源名>_<压缩文件|解压文件>_<哈希> 目录 + 未知父目录」，JSON 损坏时连父目录都不知道，
        /// 按命名模式扫描会误删其他正常任务的目录，因此保守清理不碰磁盘文件。
        /// </summary>
        #endregion
        #region 保守清理（无法定位产物时的兜底）
        private static void ConservativeCleanup(string reason)
        {
            LogService_Write("任务残留无法精确清理（" + reason + "），已保留磁盘文件、仅清空状态", LogService.ErrorLevel.Warning);
            ClearJob();
            TryDeleteLock();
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
        ///   · 7-Zip 对分卷归档只在**首卷**上判断完整性，且会校验每一卷的尾部标记，
        ///     这比自己数文件、比大小可靠得多；
        ///   · 判定用 `7z t`（测试归档），它不写盘、不改产物，失败也不影响清理。
        ///
        /// 判否时一律返回 false（= 不完整 = 允许清理），这是**删除**方向上的保守选择：
        /// 把一份残片当完整而保留，代价是占点空间；把一份完整归档当残片删掉，是数据丢失。
        /// 所以这里的策略与删除守卫相反 —— 只有**确认完整**才保留。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <returns>
        /// 三态：<see cref="ProductSetVerdict.Complete"/> 保留；
        /// <see cref="ProductSetVerdict.Incomplete"/> 清理；
        /// <see cref="ProductSetVerdict.Unknown"/> **也保留**（查不清就不删）。
        /// </returns>
        private static ProductSetVerdict JudgeProductSet(string outputDirectory, string archiveFormat, string operation)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
            {
                return ProductSetVerdict.Incomplete;
            }

            List<string> candidates;
            try
            {
                candidates = FindArchiveCandidates(outputDirectory);
                if (string.Equals(operation, "Compress", StringComparison.Ordinal)
                    && string.Equals(archiveFormat, "Tar+Zstd", StringComparison.OrdinalIgnoreCase))
                {
                    // Tar+Zstd 是两步压缩：同名 .tar 是第一步的中间文件，
                    // 只有最终 .tar.zst 才能代表已交付的产物。
                    candidates.RemoveAll(path => string.Equals(
                        Path.GetExtension(path), ".tar", StringComparison.OrdinalIgnoreCase));
                }
            }
            catch
            {
                // 目录枚举失败（权限、占用）：查不清 → 保留。
                return ProductSetVerdict.Unknown;
            }

            // 一个归档候选都没有（只有 .tmp / 中间 tar）：确认是残片。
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
                    ArchiveIntegrity verdict = SevenZipService.CheckArchiveIntegrity(candidate);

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
        /// 产物目录里是否**存在归档候选**（.7z / 分卷首卷 / .zip / .tar 等）。
        ///
        /// 与 <see cref="FindArchiveCandidates"/> 的区别：那个返回全部候选供逐个验证，
        /// 这个只回答「有没有」。用于决定「判定为残片时要不要再等一会儿复核」——
        /// 只有目录里真的躺着一个可能是完整归档的文件，等待才有意义；
        /// 纯中间件目录（只有 `.tmp`）等的只是孤儿进程把文件占得更死。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <returns>存在至少一个归档候选时返回 true。</returns>
        private static bool HasArchiveCandidate(string outputDirectory)
        {
            try
            {
                return FindArchiveCandidates(outputDirectory).Count > 0;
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
        /// 这个回答「整个产物目录该不该删」—— 一个目录里可能有多个候选
        /// （中间 tar + 最终 7z），需要把它们聚合成一个决定。
        /// </summary>
        private enum ProductSetVerdict
        {
            /// <summary>确认有一套完整产物：保留，只清状态与锁。</summary>
            Complete,

            /// <summary>确认没有可用产物（残片）：允许整目录清理。</summary>
            Incomplete,

            /// <summary>查不清（被占用/无权限/超时）：**保留**，下次启动再判。</summary>
            Unknown
        }

        /// <summary>已删除，或因安全边界保留内容但解除全局任务阻塞。</summary>
        private enum CleanupDisposition
        {
            Deleted,
            RetainedSafely
        }

        /// <summary>
        /// 列出产物目录里值得做完整性判定的归档候选。
        ///
        /// 只认三类，避免把用户的杂项文件拿去喂 7z：
        ///   · 单卷归档：`x.7z` / `x.zip` / `x.tar`；
        ///   · 分卷首卷：`x.7z.001`（7-Zip 只认首卷，其余卷由它自己顺推）；
        ///   · 中间 tar：`x.tar`（多步压缩的中间产物，完整也说明压缩那一步跑完了）。
        ///
        /// **刻意排除 `.tmp`**：7-Zip 写分卷时当前卷叫 `x.7z.001.tmp`，
        /// 那正是「还没写完」的标志，绝不能当成完整产物。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <returns>归档候选路径。</returns>
        private static List<string> FindArchiveCandidates(string outputDirectory)
        {
            var result = new List<string>();

            string[] extensions = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };

            foreach (string file in Directory.GetFiles(outputDirectory))
            {
                string name = Path.GetFileName(file);

                // 中间临时文件与清单文件一律不算产物本体。
                if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.StartsWith(".", StringComparison.Ordinal)) continue;

                string lower = name.ToLowerInvariant();

                // 分卷首卷：必须以 .001 结尾。
                if (lower.EndsWith(".001", StringComparison.Ordinal))
                {
                    result.Add(file);
                    continue;
                }

                // 续卷（.002 及以后）不作为候选：7-Zip 从首卷就能看到整套。
                if (IsContinuationVolume(lower)) continue;

                foreach (string ext in extensions)
                {
                    if (lower.EndsWith(ext, StringComparison.Ordinal))
                    {
                        result.Add(file);
                        break;
                    }
                }
            }

            return result;
        }

        #endregion
        #region 分卷续卷判定
        /// <summary>
        /// 文件名是否是分卷的**续卷**（`.002` / `.010` …）。
        ///
        /// 与「首卷 `.001`」区分开：续卷单独拿去给 7-Zip 打不开，
        /// 会被判成损坏 —— 若把它当候选，一套完整分卷也会被判为「不完整」而被删。
        /// </summary>
        private static bool IsContinuationVolume(string lowerName)
        {
            int dot = lowerName.LastIndexOf('.');
            if (dot < 0 || dot + 1 >= lowerName.Length) return false;

            string suffix = lowerName.Substring(dot + 1);
            if (suffix.Length != 3) return false;

            foreach (char c in suffix)
            {
                if (c < '0' || c > '9') return false;
            }

            return !string.Equals(suffix, "001", StringComparison.Ordinal);
        }

        #endregion

        #region 状态读写

        private static Dictionary<string, string> LoadState()
        {
            var state = TryParse(StateFilePath);
            if (state != null) return state;

            // 主文件损坏：回退 .bak。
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

        private static void WriteState(string jobState, string jobId, string outputDirectory, string startedAt, string archiveFormat = null, string operation = null)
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

            WriteStateAtomic(entries, isBoolean);
        }

        #endregion
        #region 状态原子写入与临时文件清理
        private static void ClearJob()
        {
            // 清空 = 写一份「全空」的合法状态；读侧据此判断「无 job」。
            WriteState(jobState: string.Empty, jobId: string.Empty,
                outputDirectory: string.Empty, startedAt: string.Empty);
        }

        // 原子写：同目录 .tmp → fsync 落盘 → File.Replace 到目标并备份 .bak。
        private static void WriteStateAtomic(List<KeyValuePair<string, string>> entries, List<bool> isBoolean)
        {
            // **搬迁期间不写任务状态**（BUG-01 / BUG-03）。
            //
            // TaskState.json 与 job.lock 都是被搬迁的对象。搬迁期间本来就不该有任务在跑
            // （模式切换是用户主动操作，此时没有压缩/解压在进行），
            // 所以丢掉一次状态写入不影响正确性；反过来，把状态写进一个
            // 「已复制、未删除」的窗口，才会留下两边不一致的残留。
            //
            // 用持锁而不是布尔判断：判完到落盘之间搬迁可能已经开始。
            // 调用方（MarkTaskStarted）通常已经持闸，那时这里只是加一层重入深度。
            //
            // 直接返回：调用方本就是尽力而为，它们内部的 catch 也表明
            // 「状态记录失败不影响任务本身」。
            if (!MigrationGate.TryEnterWrite()) return;

            try
            {
                string target = StateFilePath;
                string directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                // 临时名带 PID：两个进程同时写状态时不会互相覆盖对方的半截文件。
                string tmp = target + ".tmp." + Process.GetCurrentProcess().Id;

                string content = JsonConfig.Build(entries, isBoolean);

                // **内容没变就不写**（与 ConfigService.WriteConfigAtomically 同一判据）。
                //
                // 状态文件的写入点比配置更多：MarkTaskStarted / MarkTaskFinished /
                // ClearJob / 各处收尾都会写一次，其中 ClearJob 在「本来就没有 job」时
                // 写出的内容与磁盘完全一致。那种写入的唯一效果是把 `.bak` 刷成
                // 与主文件逐字节相同的副本 —— 上一份**真正不同**的状态被空操作挤掉，
                // 而 `.bak` 恰恰是崩溃恢复的第二级数据源（LoadState 的回退目标）。
                //
                // 跳过它不改变任何语义：磁盘上已经是目标内容。
                if (File.Exists(target) && ContentEquals(target, content))
                {
                    TryDeleteTmp(target);
                    return;
                }

                // 边界校验：状态文件只能落在数据目录之内。
                // JsonConfig.WriteFile 的 allowedRoot 是可选参数，**默认不做校验** ——
                // 也就是说漏传就等于没这道闸门。这里显式传进去，避免「加了边界校验，
                // 却有一个调用点悄悄漏掉」这种最难发现的情形（配置写盘与日志删除都已接入，
                // 状态文件是第三个写盘点，本轮补上）。
                JsonConfig.WriteFile(tmp, content, AppPaths.DataDirectory);

                // fsync：确保数据真正落盘，再原子替换，避免替换后只剩半截文件。
                //
                // **必须以可写句柄打开**。.NET 的 `FileStream.Flush(true)` 只有在
                // `CanWrite == true` 时才会真正调用 FlushFileBuffers；早先这里用的是
                // `FileMode.Open, FileAccess.Read` —— 那不是「同步落盘」，而是一个空操作：
                // 注释声称的 fsync 从未发生，`File.Replace` 只保证名字切换原子，
                // 不保证内容已经持久化。断电后状态文件可能是 0 字节/半截，
                // 与 .bak 双双不可用时恢复侧只能保守清理，本次崩溃的残留目录
                // 从此永远清不掉。
                try
                {
                    using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        fs.Flush(true);
                    }
                }
                catch
                {
                    // 某些文件系统不支持 Flush(true)，忽略：仍走下面的替换，最坏情况是 .bak 回退兜底。
                }

                if (File.Exists(target))
                {
                    File.Replace(tmp, target, BackupFilePath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, target);
                }

                TryDeleteTmp(target);
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
        }

        /// <summary>
        /// 磁盘上的状态内容是否与 <paramref name="content"/> 逐字节相同。
        ///
        /// 与 <see cref="ConfigService"/> 的同名判据一致：比较最终落盘文本，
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

        private static void TryDeleteTmp(string target)
        {
            try
            {
                if (string.IsNullOrEmpty(Path.GetDirectoryName(target))) return;

                // 边界校验：只删**实际**落在数据目录之内的残留。
                //
                // 这些文件来自 GetFiles，正常情况下必然在目录内 —— 但数据目录可以被
                // AUTO7Z_DATA_ROOT 改道，也可能是指向别处的重解析点。
                // 那时字符串前缀判断会通过，而 File.Delete 穿过的是一条链接。
                // 删除不可逆，这里用文件系统边界（字符串 + 逐级重解析点检测）。
                string allowedRoot = AppPaths.DataDirectory;

                // **只删本进程自己的 .tmp。**（D2-215）
                //
                // `WriteStateAtomic` 的临时名是 `target + ".tmp." + PID`（见 :1105），
                // 而这里的通配 `prefix + "*"` 会匹配**所有** PID 的临时文件 ——
                // 包括**另一个实例正在写的那一个**。
                //
                // 后果：对方正处在 `JsonConfig.WriteFile(tmp, …)`（:1129）与
                // `File.Replace(tmp, target, …)`（:1154）之间时，tmp 被我们删掉 →
                // 对方的 `File.Replace` 抛异常 → 那次状态写入失败。
        #endregion
        #region 状态原子写入与临时文件清理（续）
                // 注释里「残留的 .tmp 不影响下一次写入」只对**已死的**临时文件成立，
                // 对**在飞的**不成立。
                //
                // 收紧成只删自己 PID 的：别的进程留下的残留仍然无害
                // （下次它自己写完会清，或随数据目录一起被清理），
                // 但不会再出现「两个实例互相删对方的在飞文件」。
                string ownTempPath = target + ".tmp." + Process.GetCurrentProcess().Id;
                if (File.Exists(ownTempPath)
                    && FileSystemHelper.IsWithinFilesystemBoundary(ownTempPath, allowedRoot))
                {
                    try { File.Delete(ownTempPath); } catch { /* 残留的 .tmp 不影响下一次写入 */ }
                }
            }
            catch
            {
                // 清理 .tmp 失败不影响主流程。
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
        //   · 第 3 行是「这个任务什么时候开始」，用于业务展示与清理判定；
        //   · 第 4 行是「这个进程什么时候起来的」，用于**证明 PID 指向的还是同一个进程**。
        //
        // Windows 会重用 PID。崩溃重启后若旧 PID 被别的进程占用，
        // 只凭第 2 行会让恢复逻辑误判「原任务还在跑」，从而永久卡住 active 状态。
        // 恢复侧用 IsSameProcessAlive 同时比对 PID 与第 4 行。
        private static bool TryCreateLock(out string jobId, out string startedAt)
        {
            jobId = Guid.NewGuid().ToString("N");
            startedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

            try
            {
                using (var fs = new FileStream(LockFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, _utf8NoBom))
                {
                    writer.WriteLine(jobId);
                    writer.WriteLine(Process.GetCurrentProcess().Id);
                    writer.WriteLine(startedAt);
                    writer.WriteLine(GetCurrentProcessStartTimeUtc());
                    writer.Flush();
                    fs.Flush(true);
                }
                return true;
            }
            catch (IOException)
            {
                // CREATE_NEW 失败 = 锁已存在。正常流程下 RecoverUnderLock 已先清理过旧锁，
                // 走到这里说明清理没删掉（被占用等），放弃本次记录。
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadLockJobId()
        {
            try
            {
                var lines = File.ReadAllLines(LockFilePath, _utf8NoBom);
                return lines != null && lines.Length > 0 ? (lines[0] ?? string.Empty).Trim() : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int ReadLockPid()
        {
            try
            {
                var lines = File.ReadAllLines(LockFilePath, _utf8NoBom);
                if (lines != null && lines.Length > 1 && int.TryParse((lines[1] ?? string.Empty).Trim(), out int pid))
                    return pid;
            }
            catch
            {
                // 读不到 PID 按 0 处理，跳过存活检查。
            }
            return 0;
        }

        /// <summary>
        /// 当前进程的启动时间（UTC ISO-8601），写进锁文件第 4 行。
        ///
        /// 取不到时返回空串 —— 写入方不应该因为读不到一个诊断值就让整个锁建不起来。
        /// 恢复侧见到空串会退回「只比 PID」（兼容分支），不会因此卡死。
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
                // 极少数情况下读不到 StartTime（受保护进程、权限受限）。
                // 这不是致命信息：留空比让建锁失败更安全。
                return string.Empty;
            }
        }

        /// <summary>
        /// 读锁文件第 4 行（索引 3）的进程启动时间（UTC ISO-8601，见 <see cref="TryCreateLock"/>）。
        ///
        /// 老版本锁文件只有两行，这里返回空串；调用方据此退回到
        /// 「只比 PID」的旧判据 —— 兼容升级前留下的锁，不至于让它们卡住恢复。
        /// </summary>
        private static string ReadLockStartTime()
        {
            try
            {
                // **索引是 3，不是 2。**
                //
                // 锁文件四行：0=jobId、1=PID、2=任务开始时间、3=**进程启动时间**。
                // 第 3 行与第 4 行是两件不同的事：
                //   · 第 3 行「这个任务什么时候开始」—— 业务时间，不是身份证据；
                //   · 第 4 行「这个进程什么时候起来的」—— 用于证明 PID 指向的还是同一个进程。
                //
                // 第一版这里写成 `Length > 2` + `lines[2]`：读到的其实是**任务开始时间**。
                // 拿它去和 `process.StartTime` 比，两者必然相差很大（任务可能在进程
                // 启动几分钟后才开始），于是**所有活着的任务都会被判成「进程已退出」**，
                // 恢复逻辑会去删一个正在跑的任务的产物目录。
                //
                // 这是本轮唯一一处被自己的检查器当场抓住的实现错误 ——
                // 靠的正是「PID 与启动时间都匹配 → 应判为同一进程」那条正向断言。
                var lines = File.ReadAllLines(LockFilePath, _utf8NoBom);
                if (lines != null && lines.Length > 3) return (lines[3] ?? string.Empty).Trim();
            }
            catch
            {
                // 读不到就当「没有启动时间」，由调用方走兼容分支。
            }
            return string.Empty;
        }

        #endregion
        #region 锁持有进程存活判定
        /// <summary>锁文件记录的那个进程的三态存活判定结果。</summary>
        private enum ProcessLiveness
        {
            /// <summary>同一个进程还活着：任务正在进行，**任何文件都不能动**。</summary>
            Alive,

            /// <summary>确认已退出（进程不存在，或 PID 已被别的进程占用）：可以清理。</summary>
            Dead,

            /// <summary>
            /// **无法判定** —— 锁文件读不到 PID、进程是别的高完整性级别/别的会话里的对象、
            /// 查询被拒绝。这种情形既不能当成「还活着」（会让残留永远收敛不了），
            /// 更不能当成「已死」（会去删一个正在跑的任务的产物目录）。
            /// 一律走 ConservativeCleanup：只清锁与状态、绝不删文件。
            /// </summary>
            Unknown
        }

        /// <summary>
        /// 锁文件里记录的那个进程**是否仍是同一个进程**还活着（P2-02）。
        ///
        /// 只比 PID 不够：Windows 会重用 PID。程序崩溃重启后，旧 PID 若被分配给
        /// 另一个无关进程，`IsSameProcessAlive` 会返回 true，于是：
        ///
        ///   · 启动恢复以为原任务还在跑，跳过清理；
        ///   · 旧 job.lock 一直留着，active 状态永远收敛不了；
        ///   · 新任务 `TryCreateLock` 的 CREATE_NEW 持续失败，崩溃保护建立不起来。
        ///
        /// 判据：PID 相同 **且** 启动时间相同，才算同一个进程。
        /// 锁里没有启动时间（升级前留下的旧锁）时退回只比 PID，
        /// 这样既有锁不会把恢复永久卡死。
        ///
        /// **注意：「无法判定」不在本方法的返回值里表达**（布尔装不下三态）。
        /// 恢复流程必须先用 <see cref="LockOwnerInspectionBlocked"/> 排除「无法判定」，
        /// 再落到这里 —— 早先的 `catch { return false; }` 把
        /// 「进程不存在」与「有权限制读不到 StartTime」合并成「已死」，
        /// 于是另一份**以管理员身份运行**的实例正在写的产物目录会被直接删掉。
        /// </summary>
        /// <param name="pid">锁文件记录的 PID。</param>
        /// <param name="recordedStartTime">锁文件第 4 行（进程启动时间，UTC ISO-8601），可能为空。</param>
        private static bool IsSameProcessAlive(int pid, string recordedStartTime)
        {
            if (pid <= 0) return false;

            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    if (process.HasExited) return false;

                    // 没有记录启动时间：升级前留下的旧格式锁（只有 3 行）。
                    // 退回「只比 PID」，这样既有锁不会把恢复永久卡死。
                    if (string.IsNullOrEmpty(recordedStartTime)) return true;

                    // **样式标志不能乱组合。**
                    //
                    // 第一版写的是 `RoundtripKind | AdjustToUniversal` ——
                    // 这两个是**互斥**的，`DateTime.TryParse` 会直接抛 ArgumentException。
                    // 异常被下面的 catch 吞掉，于是整个方法**永远返回 false**：
                    // 所有活着的任务都被判成「进程已退出」，恢复逻辑会去删
                    // 一个正在跑的任务的产物目录 —— 比原来的 PID 重用问题更严重。
                    //
                    // 现在只用 RoundtripKind：锁里写的就是 "o" 格式带 Z 的 UTC，
                    // 解析出来 Kind 即 Utc。
                    DateTime recorded;
                    if (!DateTime.TryParse(recordedStartTime,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind,
                            out recorded))
                    {
                        // 记录值无法解析：当作「不是同一个进程」会误删正在跑的任务，
                        // 当作「是」又可能永久卡住。选择保守的一侧 ——
                        // 宁可多留一次锁（下次启动仍能再判），也不能误删产物。
                        return true;
                    }

                    DateTime recordedUtc = recorded.Kind == DateTimeKind.Utc
                        ? recorded
                        : recorded.ToUniversalTime();

                    DateTime actual = process.StartTime.ToUniversalTime();

                    // 允许 2 秒误差：StartTime 与写锁时的取值来源不同
                    // （一个来自内核、一个是写入方自己算的），不是逐位相等。
                    double deltaSeconds = Math.Abs((actual - recordedUtc).TotalSeconds);
                    return deltaSeconds <= 2.0;
                }
            }
            catch
            {
                // 进程不存在 / 已退出：视为「已死」。
                //
                // **无权读 StartTime 也会落到这里** —— 所以调用前必须先过
                // LockOwnerInspectionBlocked 的「能否查询」判定，别让这里替它答三态的题。
                return false;
            }
        }

        #endregion
        #region 锁检查阻断与删除
        /// <summary>
        /// 锁文件里那个 PID 的进程信息**是否因权限/会话隔离而无法查询**。
        ///
        /// 返回 false 只表示「查询这条路是通的」：进程不存在（ArgumentException）也算通 ——
        /// 那正是「确认已退出」的可靠来源。
        /// </summary>
        private static bool LockOwnerInspectionBlocked(int pid)
        {
            Process process;
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch (ArgumentException)
            {
                // 该 PID 上没有进程在跑：不是「问不到」，是「确认没有」。
                return false;
            }
            catch
            {
                // 访问被拒 / 会话隔离：问不到。
                return true;
            }

            using (process)
            {
                try
                {
                    if (process.HasExited) return false;
                }
                catch
                {
                    return true;
                }

                try
                {
                    // StartTime 是真正需要「更高权限」的那一项：跨会话或受保护进程
                    // 常常是 HasExited 能读、StartTime 读不到。这里只探测可读性，
                    // 真正的比较仍在 IsSameProcessAlive 里。
                    DateTime ignored = process.StartTime;
                    GC.KeepAlive(ignored);
                    return false;
                }
                catch
                {
                    return true;
                }
            }
        }

        private static void TryDeleteLock()
        {
            try
            {
                if (File.Exists(LockFilePath)) File.Delete(LockFilePath);
            }
            catch
            {
                // 删不掉留着：下次启动再试，锁文件存在是幂等收敛的信号。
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
        /// 在产物目录里写下所有权标记：`JobId` 一行、创建时间一行。
        ///
        /// 失败不抛：标记是崩溃清理的兜底凭据，不是任务本身的一部分。
        /// 写不出来只是「这个目录将来不会被自动清理」，比让压缩任务失败轻得多。
        /// </summary>
        /// <param name="outputDirectory">产物目录。</param>
        /// <param name="jobId">本次任务标识，与 job.lock 第一行一致。</param>
        private static bool WriteOwnerMarker(string outputDirectory, string jobId)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrEmpty(jobId)) return false;

            try
            {
                Directory.CreateDirectory(outputDirectory);

                string content = jobId + "\n"
                    + DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\n";

                // 只有完整写入并关闭后才把登记视为成功。
                using (var stream = new FileStream(OwnerMarkerPath(outputDirectory), FileMode.CreateNew,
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
        /// 删掉产物目录里的所有权标记。任务正常结束时调用，让交付目录保持干净。
        ///
        /// 只删这一个固定文件名，且删除前确认它确实在数据目录之外的那个产物目录里
        /// （由调用方传入的路径决定），不会做任何递归或通配删除。
        /// </summary>
        /// <param name="outputDirectory">产物目录，可为 null（此时什么也不做）。</param>
        private static void RemoveOwnerMarker(string outputDirectory)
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

                if (File.Exists(marker)) File.Delete(marker);
            }
            catch
            {
                // 删不掉就留着：一个隐藏标记文件不影响用户使用，
                // 且下次启动的清理逻辑会连同目录一起处理。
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
        /// 名字格式只能说明「长得像」，标记才能说明「是我建的」。
        /// </summary>
        /// <param name="outputDirectory">待核对的目录。</param>
        /// <param name="jobId">状态文件里记录的任务标识。</param>
        /// <returns>确认属于本任务的产物目录返回 true。</returns>
        private static bool HasOwnerMarker(string outputDirectory, string jobId)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrEmpty(jobId)) return false;

            string marker = OwnerMarkerPath(outputDirectory);

            // 标记文件本身也不能是链接：否者「标记在读、目录在别处」这种构造
            // 会让归属判断失去意义。fail-closed。
            if (FileSystemHelper.ExistsAsReparsePoint(marker)) return false;

            try
            {
                if (!File.Exists(marker)) return false;

                string[] lines = File.ReadAllLines(marker, _utf8NoBom);
                if (lines == null || lines.Length == 0) return false;

                // 严格比对：标记里的 JobId 必须与状态文件、job.lock 记录的那个完全一致。
                return string.Equals((lines[0] ?? string.Empty).Trim(), jobId.Trim(),
                    StringComparison.Ordinal);
            }
            catch
            {
                // 读不出标记 = 无法证明归属 = 不允许删除。
                return false;
            }
        }

        #endregion

        #region 所有权标记核对与降级判定

        // 返回 true 表示目录已删除或本就不存在（无残留），false 表示删除失败（有残留）。
        //
        // **删除的三重前置条件（BUG-04）：**
        //   1. 目录名符合随机安全名格式（原有守卫，保留）
        //   2. 目录里带有本次 JobId 的所有权标记（新增，真正的归属证明）
        //   3. 路径上没有任何重解析点（新增，防止沿着链接删到外部磁盘）
        //
        // 第 1 条单独存在时**不能**作为删除依据：格式可伪造。
        // 早先正是如此 —— 状态文件被改写成指向用户目录时，仅凭名字就递归删除了它。
        private static CleanupDisposition DeleteOutputDirectory(string outputDirectory, string jobId)
        {
            string trimmed = outputDirectory.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) return CleanupDisposition.Deleted;

            // 白名单校验：只删名字符合本程序产物格式的目录
            // （<源名>_<压缩文件|解压文件>_<16 位 base64url>）。
            string name = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!FileSystemHelper.IsGeneratedFolderName(name))
            {
                LogService_Write("残留目录名校验失败，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return CleanupDisposition.RetainedSafely;
            }

            if (!Directory.Exists(trimmed))
            {
                // 目录本就不存在：无残留，算成功。
                return CleanupDisposition.Deleted;
            }

            // **路径上不能有重解析点**：否则递归删除会穿过联接删到外部磁盘。
            // 这是 IsSafeToDeleteRecursively 之外的第二道（那道只管数据目录白名单，
            // 而产物目录在用户的输出目录下，不在白名单范围内）。
            //
            // 这条检查放在归属校验**之前**：它与「能不能删」无关，
            // 而是「这个路径安不安全」，对两种清理方式都成立。
            if (FileSystemHelper.ExistsAsReparsePoint(trimmed)
                || FileSystemHelper.HasReparsePointAncestor(trimmed))
            {
                LogService_Write("残留目录路径上存在重解析点，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return CleanupDisposition.RetainedSafely;
            }

            // **归属校验**：名字像不等于是我建的，必须看到自己写的标记。
            //
            // 缺失标记时不再「整目录保留」，而是降级为**按内容清理**（见下）。
            //
            // **但「完全没有标记」与「有标记但 JobId 不对」必须区别对待：**
            //   · 没有标记  —— 可能是我自己上一轮清理时把标记删掉了（这正是现场缺陷的成因），
            //                  降级清理是安全的；
            //   · 有标记但 JobId 不匹配 —— 这个目录**明确属于别的任务 / 被别人动过**，
            //                  一个字都不能删。BUG-04 的核心防线就在这里。
            //
            // 早先的实现只用 HasOwnerMarker 一个布尔就分流，把这两种情况混成同一支，
            // 结果降级清理把「JobId 不匹配」的目录也清了 —— 这是一次真实的安全回归，
            // 由 ownership_check 的 C1/D1 当场抓住。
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
                // 无法探测标记时不能降级删除。
                markerExists = true;
            }

            if (!HasOwnerMarker(trimmed, jobId))
            {
                if (markerExists)
                {
                    // 标记在但不匹配：明确不是本次任务的目录。**绝不降级、绝不碰。**
                    LogService_Write(
                        "残留目录的所有权标记与本次 JobId 不一致，拒绝删除（该目录属于别的任务或已被改动）："
                        + trimmed,
                        LogService.ErrorLevel.Warning);
                    return CleanupDisposition.RetainedSafely;
                }

                // **降级路径：完全没有任何标记 → 清内容、必要时删空壳，但不整目录强删。**
                //
                // 这是 2.5.5 修的现场缺陷。用户报告的形态是：
                // 分卷 / .7z / .auto7z-owner 都被删了，**只剩下一个 `.7z.NNN.tmp`**
                // 留在目录里，而且整个过程没有任何日志。
                //
                // 根因是旧的归属校验把「有没有标记」当成「要不要动这个目录」的唯一判据：
                // 标记不在 → 直接拒绝 → 整个目录（含那个 .tmp）原样留下。
                // 而标记文件本身也在产物目录里，**它自己也是被清理的对象之一** ——
                // 于是出现一个自相矛盾的结果：同一轮清理把标记删掉了，
                // 下一轮却因为「没有标记」而拒绝清理剩下的东西。
                //
                // 现在把两件事分开：
                //   · **整目录递归删除**需要标记（证明整个目录归我）；
                //   · **删目录里的孤儿文件**只需要「内容是我写的那种残片」
                //     并且「目录名符合产物格式」—— 这两条已足够。
                LogService_Write(
                    "残留目录没有任何所有权标记，降级为按内容清理（只删本程序写出的残片文件）："
                    + trimmed,
                    LogService.ErrorLevel.Warning);

                CleanupOrphanFilesOnly(trimmed);
                return !Directory.Exists(trimmed) ? CleanupDisposition.Deleted : CleanupDisposition.RetainedSafely;
            }

        #endregion
        #region 孤儿进程回收与删除重试
            // 孤儿 7z 进程可能仍占用目录里的分卷文件：先杀干净再删，否则删除会因占用失败。
            // 这些 7z 进程的父进程（Auto7z.exe）已被强杀，它们只会继续写半截产物，留着有害无益。
            KillOrphanSevenZip();

            // **删除失败必须重试到「确认失败」为止，而不是固定试几次就走。**
            //
            // 早先这里是 `for (attempt < 5) { Delete; Sleep(200) }` —— 预算 1 秒。
            // 强杀之后 Windows 释放文件句柄、以及 7z 子进程被终止后的句柄回收，
            // 都可能超过 1 秒（分卷越大、系统越忙越明显）。预算耗尽时目录还在，
            // 调用方就把它当成「本次删不掉」→ 保留 cleaning 状态与锁等下次启动。
            //
            // 问题是**下次启动往往不会再发生**：用户看到程序正常启动、以为已经清理过，
            // 而残留目录会一直留在磁盘上。这正是现场反馈「崩溃后残留没被删掉」的形态之一。
            //
            // 现在改成有总预算的退避重试：每次失败后等得久一点，直到预算用完。
            // 预算取 <see cref="DeleteRetryBudgetMs"/>：足够覆盖句柄回收，
            // 又不至于让一次启动卡太久（超预算时如实记日志，下次启动还会再试）。
            var deleteBudget = System.Diagnostics.Stopwatch.StartNew();
            int attempt = 0;
            int sleepMs = 100;

            while (true)
            {
                attempt++;

                DeleteOwnedDirectoryContents(trimmed, jobId);
                if (!Directory.Exists(trimmed))
                {
                    return CleanupDisposition.Deleted;
                }

                if (deleteBudget.ElapsedMilliseconds >= DeleteRetryBudgetMs) break;

                System.Threading.Thread.Sleep(sleepMs);

                // 退避：100 → 200 → 400 → 800，封顶 1000ms。
                // 线性重试在「句柄刚释放」这种场景下会在最该多等的时候放弃得最快。
                sleepMs = Math.Min(sleepMs * 2, 1000);
            }

            // 走到这里说明预算内确实删不掉。**必须留痕并说清下次会不会再试** ——
            // 静默返回会让「残留永远在」这件事没有任何线索可查。
            LogService_Write(
                "残留目录在 " + deleteBudget.ElapsedMilliseconds + "ms 内尝试 " + attempt
                + " 次仍未能删除（可能仍被占用），保留锁与 cleaning 状态，下次启动会再试："
                + trimmed,
                LogService.ErrorLevel.Warning);

            return !Directory.Exists(trimmed) ? CleanupDisposition.Deleted : CleanupDisposition.RetainedSafely;
        }

        /// <summary>
        /// 归属已经核对的目录：先删内容，最后删 owner。不能用一次递归删除，
        /// 否则任意文件被占用时标记可能已经删掉，下一轮恢复将失去整目录的归属凭据。
        /// </summary>
        private static void DeleteOwnedDirectoryContents(string directory, string jobId)
        {
            try
            {
                if (!HasOwnerMarker(directory, jobId)) return;
                if (FileSystemHelper.HasReparsePointAncestor(directory)) return;
                string marker = OwnerMarkerPath(directory);
                foreach (string entry in Directory.GetFileSystemEntries(directory))
                {
                    if (string.Equals(entry, marker, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!FileSystemHelper.IsWithinFilesystemBoundary(entry, directory)) continue;
                    if (FileSystemHelper.ExistsAsReparsePoint(entry)) continue;
                    try
                    {
                        if (Directory.Exists(entry)) FileSystemHelper.DeleteDirectoryQuietly(entry);
                        else File.Delete(entry);
                    }
                    catch
                    {
                        // 被占用的内容留在目录中；归属标记也保持在位供后续重试。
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
                    // 标记移除后若目录因并发写入或句柄占用未能删掉，恢复归属凭据。
                    if (Directory.Exists(directory) && !WriteOwnerMarker(directory, jobId))
                    {
                        LogService_Write(
                            "严重：清理目录失败且无法恢复 .auto7z-owner；目录将被保留并解除过期任务锁，需人工检查："
                            + directory,
                            LogService.ErrorLevel.Error);
                    }
                }
            }
            catch
            {
                // 保留目录、锁和 cleaning 状态。外层有界重试会再次核对归属。
            }
        }

        #endregion
        #region 孤儿进程清理与日志写入
        // 杀掉残留的 7z 子进程：父进程被强杀后，7z.exe 成为孤儿进程继续写分卷。
        // 只杀本程序相关的 7z（组件目录里的 7z.exe），不碰用户系统里的其他 7-Zip。
        private static void KillOrphanSevenZip()
        {
            try
            {
                // 直接引用 SevenZipService 的定义，不在这里重算一次路径。
                //
                // 早先这里写的是 Path.Combine(AppPaths.ComponentsDirectory, "7z.exe") ——
                // 与 SevenZipService.SevenZipExePath 是同一个值，但「同一个事实写两遍」
                // 意味着将来组件位置变了要改两处；漏一处就会「启动用的是新路径、
                // 这里仍在比对旧路径」，结果是孤儿 7z 永远匹配不上、清理静默失效。
                string expectedExe = SevenZipService.SevenZipExePath;
                foreach (var process in Process.GetProcessesByName("7z"))
                {
                    try
                    {
                        if (string.Equals(process.MainModule.FileName, expectedExe, StringComparison.OrdinalIgnoreCase))
                        {
                            process.Kill();
                            process.WaitForExit(2000);
                        }
                    }
                    catch
                    {
                        // 进程可能已自行退出，或无权读取模块信息；继续下一个。
                    }
                    finally
                    {
                        try { process.Dispose(); } catch { /* 释放失败无碍 */ }
                    }
                }
            }
            catch
            {
                // 枚举进程失败不影响后续删除重试。
            }
        }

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

        #region 残片文件逐项清理

        /// <summary>
        /// **没有所有权标记时**的降级清理：只删目录里能确认属于未完成任务的文件。
        ///
        /// 调用方只会在任务状态与锁已交叉核验、且 <see cref="JudgeProductSet"/>
        /// 明确判定产物集合为 Incomplete 后进入这里。此时，归档名后的三位分卷号
        /// （包括单独残留的 `.002`、`.003` 等续卷）与 `.tmp` 都是该次失败任务的残片，
        /// 应整套删除；如果产物集合完整或完整性无法确定，恢复流程不会进入此函数。
        ///
        /// 普通归档文件、校验文件及其它不符合产品命名的文件仍然保留，目录本身也保留。
        /// </summary>
        /// <param name="directory">产物目录（已通过名字格式校验）。</param>
        /// <returns>目录内已无本程序残片时返回 true。</returns>
        private static bool CleanupOrphanFilesOnly(string directory)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(directory);
            }
            catch (Exception ex)
            {
                LogService_Write(
                    "降级清理：无法枚举残留目录，保留不动：" + directory + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
                return false;
            }

            int deleted = 0;
            int failed = 0;
            var failedNames = new List<string>();

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);

                // 仅在恢复逻辑已确认产物集合不完整后进入：清除 `.tmp` 和带归档扩展名的 `.NNN` 分卷。
                // 普通归档文件（如 `archive.7z`）不属于此集合，仍会保留。
                if (!IsIncompleteWriteArtifact(name) && !IsSplitArchiveVolumeArtifact(name)) continue;

                // 删除前同样要守住文件系统边界：不能沿着联接删到别处。
                if (!FileSystemHelper.IsWithinFilesystemBoundary(file, directory))
                {
                    LogService_Write(
                        "降级清理：文件超出目录边界，跳过：" + file,
                        LogService.ErrorLevel.Warning);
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
                    failedNames.Add(name);

                    // **每个删不掉的文件都要留痕。**
                    // 现场那条「一条日志都没有」正是从这类静默失败来的：
                    // 旧代码把异常吞掉、外层又因为别的原因提前返回，于是什么都没记。
                    LogService_Write(
                        "降级清理：文件删除失败（可能仍被占用）：" + file + "；" + ex.Message,
                        LogService.ErrorLevel.Warning);
                }
            }

            if (deleted > 0 || failed > 0)
            {
                LogService_Write(
                    "降级清理完成：目录 " + directory + "，删除 " + deleted + " 个残片"
                    + (failed > 0 ? "，失败 " + failed + " 个（" + string.Join("; ", failedNames) + "）" : string.Empty),
                    LogService.ErrorLevel.Warning);
            }
            else
            {
                LogService_Write(
                    "降级清理：目录里没有本程序的残片文件（保留不动）：" + directory,
                    LogService.ErrorLevel.Warning);
            }

        #endregion
        #region 空目录壳删除判定
            // **清空之后要不要把目录壳也删掉？——只在「它本来只装着不完整任务产物」时才删。**
            //
            // 用户明确要求过「文件夹怎么没删」，所以能删就得删。
            // 但「能删」有一个严格前提：**这个目录里的东西全部由我们删掉了**。
            //
            // 判据是「删除前目录里只有已确认不完整的任务产物」：
            //   · `.tmp` 写入中间态与带归档扩展名的 `.NNN` 分卷均可清理；
            //   · 还有 `archive.7z` 这类普通正式产物 → **绝不能删壳**。
            //     它可能是用户自己的目录（名字恰好符合产物格式），ownership_check 的 C1 场景要求保留。
            bool onlyIncompleteArtifactsBefore = true;
            foreach (string f in files)
            {
                if (!IsIncompleteWriteArtifact(Path.GetFileName(f))
                    && !IsSplitArchiveVolumeArtifact(Path.GetFileName(f)))
                {
                    onlyIncompleteArtifactsBefore = false;
                    break;
                }
            }

            if (failed == 0 && onlyIncompleteArtifactsBefore && deleted > 0)
            {
                try
                {
                    string[] remaining;
                    try
                    {
                        remaining = Directory.GetFileSystemEntries(directory);
                    }
                    catch
                    {
                        remaining = null;
                    }

                    if (remaining != null && remaining.Length == 0)
                    {
                        Directory.Delete(directory, false);
                        LogService_Write(
                            "降级清理：目录原本只含未完成的写入中间文件，已清空并删除空目录：" + directory,
                            LogService.ErrorLevel.Warning);

                        // 目录连壳一起收掉 → 归属意义上「已清理干净」，返回 true。
                        return true;
                    }
                    else if (remaining != null)
                    {
                        LogService_Write(
                            "降级清理：目录内仍有其它文件（" + remaining.Length
                            + " 项），保留目录：" + directory,
                            LogService.ErrorLevel.Warning);
                    }
                }
                catch (Exception ex)
                {
                    LogService_Write(
                        "降级清理：目录已清空但删除空目录失败：" + directory + "；" + ex.Message,
                        LogService.ErrorLevel.Warning);
                }
            }

            // **走到这里说明目录仍然存在 → 必须返回 false。**
            //
            // 返回值的语义是「产物目录是否已被彻底清掉」，调用方据此决定
            // 要不要写 done、要不要删锁。目录还在却报 true，等于宣称
            // 「已收敛」，残留从此无人追踪 —— 旧实现在这一点上撒过谎。
            //
            // ownership_check 的 C2 正是盯这条：无标记目录（里面放的是
            // `archive.7z` 这类正式产物，我们刻意不删）必须返回 false，
            // 如实报告「未清理」。
            return false;
        }

        #endregion
        #region 残片文件名判定辅助
        /// <summary>
        /// 文件名是否是已知归档扩展名后带三位分卷号，例如 `x.7z.001`、`x.7z.004`。
        ///
        /// 只有恢复逻辑已经确认本次任务的产物集合不完整时才用于降级清理；
        /// 完整或判定不明的归档集合会在调用清理前被保留。
        /// </summary>
        private static bool IsSplitArchiveVolumeArtifact(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            string lower = name.ToLowerInvariant();
            if (!HasVolumeSuffix(lower)) return false;

            string archiveName = lower.Substring(0, lower.Length - 4);
            string[] archiveExts = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };
            foreach (string ext in archiveExts)
            {
                if (archiveName.EndsWith(ext, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        /// <summary>
        /// 文件名是否是正在写入的中间态产物（7-Zip 尚未写完的那个卷）。
        /// </summary>
        /// <param name="name">文件名（不含路径）。</param>
        /// <returns>属于「未完成的写入中间态」时返回 true。</returns>
        private static bool IsIncompleteWriteArtifact(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            string lower = name.ToLowerInvariant();

            // 7-Zip 写分卷时当前卷叫 <归档名>.NNN.tmp（写满后改名成 .NNN 再开下一个）。
            // 单卷归档在写的时候也可能留下 .tmp 形态。
            if (!lower.EndsWith(".tmp", StringComparison.Ordinal)) return false;

            string withoutTmp = lower.Substring(0, lower.Length - 4);

            // 分卷中间名：x.7z.001.tmp
            if (HasVolumeSuffix(withoutTmp)) return true;

            // 单卷中间名：x.7z.tmp / x.zip.tmp / x.tar.tmp
            string[] archiveExts = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };
            foreach (string ext in archiveExts)
            {
                if (withoutTmp.EndsWith(ext, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        #endregion
        #region 产物完整性与分卷判定
        /// <summary>
        /// 是否以「点 + 三位数字」结尾（分卷号），例如 <c>x.7z.001</c>。
        ///
        /// 固定三位是 7-Zip 与主流分卷工具的约定；放宽成「任意位数」会把
        /// <c>setup.1</c> 这类用户文件误判成产物。
        /// </summary>
        private static bool HasVolumeSuffix(string lowerName)
        {
            int dot = lowerName.LastIndexOf('.');
            if (dot < 0) return false;

            string number = lowerName.Substring(dot + 1);
            if (number.Length != 3) return false;

            foreach (char c in number)
            {
                if (c < '0' || c > '9') return false;
            }

            return true;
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
                // 单次 WaitOne 失败不代表「别人正在用」，也可能只是刚好撞上一个
                // 毫秒级的写入方；而收尾被丢弃的代价是产物目录被当成崩溃残片删掉，
                // 值得在这条路径上多试几次。等待预算由调用方按次数换算，不会无限等。
                int attempts = retries < 1 ? 1 : retries;

                for (int attempt = 0; attempt < attempts && !acquired; attempt++)
                {
                    try
                    {
                        acquired = mutex.WaitOne(immediate ? 0 : 1000);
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
