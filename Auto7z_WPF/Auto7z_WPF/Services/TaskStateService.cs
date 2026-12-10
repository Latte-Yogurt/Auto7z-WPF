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
            if (string.IsNullOrWhiteSpace(outputDirectory)) return;

            // **先取写入闸，并把整段操作一起罩住**（BUG-01 / BUG-03）。
            //
            // 必须在这里拦，不能只拦 WriteStateAtomic —— 那个更靠下的位置会得到
            // 「锁建出来了、状态文件没写」的半截结果：下次启动时锁 + 缺失的 state
            // 会被当成「上次崩溃」，进而按空产物路径走一遍清理逻辑。
            // 与其制造一个假的崩溃现场，不如整个跳过：搬迁期间本来就不该有任务在跑。
            //
            // 早先这里是 `if (IsClosed) return;` 的布尔判断，判完到建锁之间搬迁可能
            // 已经开始 —— 于是同一个「锁建了、状态没写」的坏结果还是会出现。
            // 现在改成持锁：搬迁方要动数据目录，必须等这一整段做完。
            //
            // 取不到（搬迁正在独占）就整体放弃。
            if (!MigrationGate.TryEnterWrite()) return;

            try
            {
                using (var mutex = AcquireMutex())
                {
                    // 拿不到互斥体：放弃记录，残留清理降级为不可用，但不阻断任务。
                    // **必须留痕**：这意味着本次任务的崩溃保护根本没建立起来，
                    // 一旦此刻崩溃，那个产物目录永远不会被自动清理。早先这里是静默 return。
                    if (mutex == null)
                    {
                        LogService_Write(
                            "未能取得状态互斥体，本次任务未建立崩溃保护：产物目录 " + outputDirectory
                            + " 若发生崩溃残留，将不会被自动清理（需人工确认）",
                            LogService.ErrorLevel.Warning);
                        return;
                    }

                    // 先清掉上次崩溃残留的旧锁，再建新锁。
                    RecoverUnderLock();

                    // 锁建不起来（旧锁还在且删不掉）：同样意味着本次没有崩溃保护。
                    if (!TryCreateLock(out string jobId, out string startedAt))
                    {
                        LogService_Write(
                            "未能建立 job.lock（可能被上一次任务的锁占用且无法清除），"
                            + "本次任务未建立崩溃保护：产物目录 " + outputDirectory,
                            LogService.ErrorLevel.Warning);
                        return;
                    }

                    // 记下「本进程当前任务」的 jobId：收尾要靠它确认状态文件里的
                    // active 记录确实是自己的，再去改（见 _currentJobId 的说明）。
                    _currentJobId = jobId;

                    // **在产物目录里写下所有权标记**（BUG-04）。
                    //
                    // 必须与锁同时建好：没有标记的目录，将来崩溃恢复时不允许删除。
                    // 写入失败不阻断任务（标记是清理用的兜底，不是主流程），
                    // 但那样该目录就不会被自动清理 —— 由 DeleteOutputDirectory 拒绝。
                    WriteOwnerMarker(outputDirectory, jobId);

                    // 本线程已在隔离区内，WriteState 内部再取闸只会加深度，不会自锁。
                    WriteState(StateActive, jobId, outputDirectory, startedAt);
                }
            }
            catch (Exception ex)
            {
                // 状态记录失败不影响任务本身：残留清理是尽力而为的兜底，不是主流程的一部分。
                // **但不能静默**：这正是「崩溃了却没人知道为什么没清理」的来源。
                LogService_Write(
                    "任务状态记录失败（崩溃保护未建立）：" + outputDirectory + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
            }
            finally
            {
                MigrationGate.ExitWrite();
            }
        }

        #endregion
        #region 任务收尾（成功/失败/取消统一收敛）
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

        #region 崩溃残留恢复（调用方必须已持有互斥体）

        /// <summary>恢复流程的完整实现，按「锁文件是否存在 → JSON 是否可信 → 状态」逐级判定。</summary>
        private static void RecoverUnderLock()
        {
            bool lockExists = File.Exists(LockFilePath);
            Dictionary<string, string> state = LoadState();

            string jobId = GetValue(state, JobIdKey);
            string jobState = GetValue(state, JobStateKey);
            string outputDir = GetValue(state, JobOutputDirKey);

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
                TryDeleteLock();
                return;
            }

            // state=active/cleaning 且产物目录有值：精确清理。
            if (jobState == StateActive || jobState == StateCleaning)
            {
                if (!string.IsNullOrWhiteSpace(outputDir))
                {
                    // 先标记进入清理阶段：清理中途再崩溃，下次仍能重扫（幂等）。
                    WriteState(StateCleaning, jobId, outputDir, GetValue(state, JobStartedAtKey));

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
                    LogService_Write(
                        "崩溃恢复：上次任务未正常结束，正在清理其产物目录（判定依据：状态="
                        + jobState + "，锁存在且其进程已退出，目录带本次 JobId 的所有权标记）。"
                        + " 将被删除：" + outputDir,
                        LogService.ErrorLevel.Warning);

                    if (DeleteOutputDirectory(outputDir, jobId))
                    {
                        // 删干净才写 done、删锁；删不掉保留锁，下次启动继续。
                        WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                        TryDeleteLock();

                        // 删除成功也要留痕：这是「产物被系统收走」的唯一证据。
                        LogService_Write(
                            "崩溃恢复：残留产物目录已清理：" + outputDir
                            + "（状态已置 done、锁已删除）",
                            LogService.ErrorLevel.Warning);
                    }
                    else
                    {
                        // 目录仍在（被占用等）：保留 cleaning 状态与锁，本次不写 done。
                        LogService_Write("残留目录未能删除（可能仍被占用），保留锁待下次启动重试", LogService.ErrorLevel.Warning);
                    }
                    return;
                }

                // 产物目录为空/缺失：无法定位，保守清理。
                ConservativeCleanup("未记录产物目录");
                return;
            }

            // 未知状态：保守清理。
            ConservativeCleanup("未知任务状态：" + (jobState ?? "(空)"));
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

        private static void WriteState(string jobState, string jobId, string outputDirectory, string startedAt)
        {
            var entries = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>(JobIdKey, jobId ?? string.Empty),
                new KeyValuePair<string, string>(JobStateKey, jobState ?? string.Empty),
                new KeyValuePair<string, string>(JobOutputDirKey, outputDirectory ?? string.Empty),
                new KeyValuePair<string, string>(JobStartedAtKey, startedAt ?? string.Empty)
            };
            var isBoolean = new List<bool> { false, false, false, false };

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

                // 边界校验：状态文件只能落在数据目录之内。
                // JsonConfig.WriteFile 的 allowedRoot 是可选参数，**默认不做校验** ——
                // 也就是说漏传就等于没这道闸门。这里显式传进去，避免「加了边界校验，
                // 却有一个调用点悄悄漏掉」这种最难发现的情形（配置写盘与日志删除都已接入，
                // 状态文件是第三个写盘点，本轮补上）。
                JsonConfig.WriteFile(tmp, JsonConfig.Build(entries, isBoolean), AppPaths.DataDirectory);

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

        private static void TryDeleteTmp(string target)
        {
            try
            {
                string prefix = target + ".tmp.";
                string directory = Path.GetDirectoryName(target);
                if (directory == null) return;

                // 边界校验：只删**实际**落在数据目录之内的残留。
                //
                // 这些文件来自 GetFiles，正常情况下必然在目录内 —— 但数据目录可以被
                // AUTO7Z_DATA_ROOT 改道，也可能是指向别处的重解析点。
                // 那时字符串前缀判断会通过，而 File.Delete 穿过的是一条链接。
                // 删除不可逆，这里用文件系统边界（字符串 + 逐级重解析点检测）。
                string allowedRoot = AppPaths.DataDirectory;

                foreach (string f in Directory.GetFiles(directory, Path.GetFileName(prefix) + "*"))
                {
                    if (!FileSystemHelper.IsWithinFilesystemBoundary(f, allowedRoot)) continue;

                    try { File.Delete(f); } catch { /* 残留的 .tmp 不影响下一次写入，下次会换新 PID 名 */ }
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
                var lines = File.ReadAllLines(LockFilePath, _utf8NoBom);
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
                var lines2 = File.ReadAllLines(LockFilePath, _utf8NoBom);
                if (lines2 != null && lines2.Length > 3) return (lines2[3] ?? string.Empty).Trim();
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
        /// 另一个无关进程，`IsProcessAlive` 会返回 true，于是：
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
                // ProbeLockOwnerLiveness 的「能否查询」判定，别让这里替它答三态的题。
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
        private static void WriteOwnerMarker(string outputDirectory, string jobId)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrEmpty(jobId)) return;

            try
            {
                Directory.CreateDirectory(outputDirectory);

                // 只写自己的标记文件，不碰目录里已有的任何内容。
                // 内容保持极简：将来即使要人工核对，两条文本也比二进制好读。
                string content = jobId + "\n"
                    + DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\n";

                File.WriteAllText(OwnerMarkerPath(outputDirectory), content, _utf8NoBom);
            }
            catch (Exception ex)
            {
                // 目录只读、被占用等：放弃写标记。
                // 后果是 DeleteOutputDirectory 会因「无归属证据」而拒绝删除 ——
                // 也就是宁可留一份残片，也不冒险删一个来历不明的目录。
                //
                // **必须留痕**：标记缺失是「这个目录将来永远清不掉」的直接原因。
                // 早先这里完全静默，于是崩溃后重启时「为什么拒绝删除」这条链
                // 在日志里断在最上游 —— 看到的只有下游那句「缺少所有权标记」，
                // 却没有任何线索说明标记为什么没写上。
                LogService_Write(
                    "产物目录的所有权标记写入失败（该目录将来不会被自动清理）："
                    + OwnerMarkerPath(outputDirectory) + "；" + ex.Message,
                    LogService.ErrorLevel.Warning);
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

        #region 目录清理与日志

        // 返回 true 表示目录已删除或本就不存在（无残留），false 表示删除失败（有残留）。
        //
        // **删除的三重前置条件（BUG-04）：**
        //   1. 目录名符合随机安全名格式（原有守卫，保留）
        //   2. 目录里带有本次 JobId 的所有权标记（新增，真正的归属证明）
        //   3. 路径上没有任何重解析点（新增，防止沿着链接删到外部磁盘）
        //
        // 第 1 条单独存在时**不能**作为删除依据：格式可伪造。
        // 早先正是如此 —— 状态文件被改写成指向用户目录时，仅凭名字就递归删除了它。
        private static bool DeleteOutputDirectory(string outputDirectory, string jobId)
        {
            string trimmed = outputDirectory.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) return true;

            // 白名单校验：只删名字符合本程序产物格式的目录
            // （<源名>_<压缩文件|解压文件>_<16 位 base64url>）。
            string name = Path.GetFileName(trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!FileSystemHelper.IsGeneratedFolderName(name))
            {
                LogService_Write("残留目录名校验失败，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return false;
            }

            if (!Directory.Exists(trimmed))
            {
                // 目录本就不存在：无残留，算成功。
                return true;
            }

            // **归属校验**：名字像不等于是我建的，必须看到自己写的标记。
            //
            // 缺失标记的目录一律保留 —— 那可能是一个恰好同名的用户目录，
            // 也可能是被篡改过的状态指向的别处。删错一次不可逆，留一份残片可以再清。
            if (!HasOwnerMarker(trimmed, jobId))
            {
                LogService_Write("残留目录缺少所有权标记，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return false;
            }

            // **路径上不能有重解析点**：否则递归删除会穿过联接删到外部磁盘。
            // 这是 IsSafeToDeleteRecursively 之外的第二道（那道只管数据目录白名单，
            // 而产物目录在用户的输出目录下，不在白名单范围内）。
            if (FileSystemHelper.ExistsAsReparsePoint(trimmed)
                || FileSystemHelper.HasReparsePointAncestor(trimmed))
            {
                LogService_Write("残留目录路径上存在重解析点，拒绝删除：" + trimmed, LogService.ErrorLevel.Warning);
                return false;
            }

            // 孤儿 7z 进程可能仍占用目录里的分卷文件：先杀干净再删，否则删除会因占用失败。
            // 这些 7z 进程的父进程（Auto7z.exe）已被强杀，它们只会继续写半截产物，留着有害无益。
            KillOrphanSevenZip();

            // 删除失败重试几次：7z 进程被杀后文件句柄释放需要一点时间。
            for (int attempt = 0; attempt < 5; attempt++)
            {
                FileSystemHelper.DeleteDirectoryQuietly(trimmed);
                if (!Directory.Exists(trimmed))
                {
                    return true;
                }
                System.Threading.Thread.Sleep(200);
            }

            return !Directory.Exists(trimmed);
        }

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
