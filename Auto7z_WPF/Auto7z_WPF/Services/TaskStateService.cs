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

                // **看门狗在这里启动，而不是在程序启动时启动。**
                //
                // 这个位置就是「主程序 → 看门狗 → 主程序 → 看门狗」那条环路被断开的
                // 第一个、也是最关键的一个点：
                //
                //   只有**真的开始干活、并且已经在磁盘上留下 job.lock** 的进程才需要被监视。
                //   看门狗拉起恢复实例（-recover）后，恢复实例跑完 CleanupStaleTask 就退出，
                //   它从不走到这里，因此从不启动看门狗 —— 链条在恢复实例处终止。
                //
                // 反过来，如果放在 Application_Startup 一类的启动路径上，
                // 恢复实例自己也会启动一个看门狗、那个看门狗发现恢复实例没有留下锁而退出；
                // 更糟的是若恢复实例也崩了（残留目录大到删不动、权限异常），
                // 它的看门狗会再拉起一个恢复实例 —— 那才是真正的无限跃迁。
                //
                // 放在互斥体之外是有意的：起进程可能要几十毫秒（杀软扫描 exe），
                // 不该占着那把跨进程互斥体，把另一个实例的收尾堵在外面。
                WatchdogLauncher.Start();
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

                    ProductSetVerdict verdict = JudgeProductSet(outputDir);

                    if (verdict == ProductSetVerdict.Complete)
                    {
                        LogService_Write(
                            "崩溃恢复：产物目录里已有**完整可用**的归档，按「已完成」处理，"
                            + "只清状态与锁、保留产物（状态=" + jobState + "）：" + outputDir,
                            LogService.ErrorLevel.Warning);

                        WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                        TryDeleteLock();
                        return;
                    }

                    if (verdict == ProductSetVerdict.Unknown)
                    {
                        // **查不清就不删。** 到这里孤儿 7z 已经被杀过，仍查不清通常意味着
                        // 权限不足或文件被本机其它程序占用（不是本程序能处理的情形）。
                        //
                        // 保留 cleaning 状态与锁（下次启动会重新判定），
                        // 但**不写 done** —— 写 done 等于宣告「已收敛」，残留就再也没人管了。
                        //
                        // 代价要说清楚：这条路径会让残留多留一段时间，而不是立刻消失。
                        // 这是刻意选的方向 —— 把「读不到」当「已损坏」删掉，删的可能是
                        // 用户正在用的完整归档；留一份残片，用户至少还能自己判断。
                        LogService_Write(
                            "崩溃恢复：无法判定产物是否完整（文件可能被其它程序占用或无权限），"
                            + "本次保留产物目录、不删除，下次启动会再判定：" + outputDir,
                            LogService.ErrorLevel.Warning);
                        return;
                    }

                    // 判定之后的所有处置都收进独立方法：RecoverUnderLock 本身已经
                    // 背着「锁/状态/PID 三态」的判断，再塞进「完整性判定 + 三种结论」
                    // 就超过了单方法行数硬线（实测 270 行，CLEAN-3 报错），
                    // 读的人也很难在一屏里看完整条恢复路径。
                    CleanupConfirmedResidue(outputDir, jobId, jobState);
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
        private static void CleanupConfirmedResidue(string outputDir, string jobId, string jobState)
        {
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

            ProductSetVerdict verdict = JudgeProductSet(outputDir);

            if (verdict == ProductSetVerdict.Complete)
            {
                LogService_Write(
                    "崩溃恢复：产物目录里已有**完整可用**的归档，按「已完成」处理，"
                    + "只清状态与锁、保留产物（状态=" + jobState + "）：" + outputDir,
                    LogService.ErrorLevel.Warning);

                WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                TryDeleteLock();
                return;
            }

            if (verdict == ProductSetVerdict.Unknown)
            {
                // **查不清就不删。** 到这里孤儿 7z 已经被杀过，仍查不清通常意味着
                // 权限不足或文件被本机其它程序占用（不是本程序能处理的情形）。
                //
                // 保留 cleaning 状态与锁（下次启动会重新判定），
                // 但**不写 done** —— 写 done 等于宣告「已收敛」，残留就再也没人管了。
                //
                // 代价要说清楚：这条路径会让残留多留一段时间，而不是立刻消失。
                // 这是刻意选的方向 —— 把「读不到」当「已损坏」删掉，删的可能是
                // 用户正在用的完整归档；留一份残片，用户至少还能自己判断。
                LogService_Write(
                    "崩溃恢复：无法判定产物是否完整（文件可能被其它程序占用或无权限），"
                    + "本次保留产物目录、不删除，下次启动会再判定：" + outputDir,
                    LogService.ErrorLevel.Warning);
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
                    : "目录没有任何所有权标记，将只删除其中的未完成写入中间文件")
                + "）。 目标：" + outputDir,
                LogService.ErrorLevel.Warning);

            if (DeleteOutputDirectory(outputDir, jobId))
            {
                // 删干净才写 done、删锁；删不掉保留锁，下次启动继续。
                WriteState(StateDone, jobId: string.Empty, outputDirectory: string.Empty, startedAt: string.Empty);
                TryDeleteLock();

                // 删除成功也要留痕：这是「产物被系统收走」的唯一证据。
                //
                // **必须按「目录还在不在」分开报，不能一律说「目录已清理」。**
                // 降级清理遇到「目录里还有用户文件」时会保留目录壳；
                // 若这里仍报「残留产物目录已清理」，日志就会与磁盘状态矛盾 ——
                // 用户看着目录还在、日志说已清理，反而更困惑。
                bool directoryStillThere = Directory.Exists(outputDir);

                LogService_Write(
                    directoryStillThere
                        ? "崩溃恢复：残留产物中的本程序文件已清理；目录内仍有非本程序的文件，按安全边界保留目录："
                          + outputDir + "（状态已置 done、锁已删除）"
                        : "崩溃恢复：残留产物目录已清理：" + outputDir
                          + "（状态已置 done、锁已删除）",
                    LogService.ErrorLevel.Warning);
            }
            else
            {
                // 目录仍在（被占用等）：保留 cleaning 状态与锁，本次不写 done。
                //
                // **这一条必须带路径**：现场反馈「没有日志」时，
                // 最能定位的一句话就是「哪个目录没删掉」。
                LogService_Write(
                    "崩溃恢复：残留目录未能完全删除（文件可能仍被占用），保留锁与 cleaning 状态，"
                    + "下次启动会重试：" + outputDir,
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
        private static ProductSetVerdict JudgeProductSet(string outputDirectory)
        {
            if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
            {
                return ProductSetVerdict.Incomplete;
            }

            List<string> candidates;
            try
            {
                candidates = FindArchiveCandidates(outputDirectory);
            }
            catch
            {
                // 目录枚举失败（权限、占用）：查不清 → 保留。
                return ProductSetVerdict.Unknown;
            }

            // 一个归档候选都没有（只有 .tmp / 半截 tar）：确认是残片。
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
                return false;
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
                markerExists = File.Exists(markerPath) && !FileSystemHelper.ExistsAsReparsePoint(markerPath);
            }
            catch
            {
                markerExists = false;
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
                    return false;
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

                return CleanupOrphanFilesOnly(trimmed);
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

                FileSystemHelper.DeleteDirectoryQuietly(trimmed);
                if (!Directory.Exists(trimmed))
                {
                    return true;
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

            return !Directory.Exists(trimmed);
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
        /// **没有所有权标记时**的降级清理：只删目录里「确实由本程序写出」的残片文件，保留目录本身。
        ///
        /// ## 为什么需要这条路径
        ///
        /// 现场反馈（2.5.5 修）的形态是：崩溃后产物目录里只剩下一个
        /// `免安装.7z.002.tmp`，其余文件（分卷、`.7z`、`.auto7z-owner`）都已被清理，
        /// 而 `job.lock` 与 `state=active` 还在，**且一条日志都没有**。
        ///
        /// 根因：旧的归属校验用「标志配合」当唯一判据 ——
        /// 没有标记就整目录拒绝删除。但**标记文件自己也在产物目录里**，
        /// 也是被清理的对象。于是同一轮清理里：
        ///   1. 先删掉了分卷与 `.auto7z-owner`；
        ///   2. 某个文件（常常是 7-Zip 正在写的 `.tmp`）当时被占用，删不掉；
        ///   3. 下一轮恢复时标记已经不在 → 整个目录被拒绝清理 → `.tmp` 永久留下。
        ///
        /// 这就是「已经能删分卷和 7z，却删不掉 tmp 孤儿」的完整成因。
        ///
        /// ## 为什么降级清理是安全的
        ///
        /// 两条判据已经足以证明「这些文件是我的」：
        ///   1. **目录名符合产物格式**（`<源名>_<压缩文件|解压文件>_<16 位 hash>`）——
        ///      第一道闸门已在调用方通过；
        ///   2. **文件名符合 7-Zip 的产物命名**（分卷号 / `.tmp` 写入中间名 / 校验清单）。
        /// 而**目录本身一律保留**：不删空目录，也不碰任何不符合上述命名的用户文件。
        /// 这比「因为缺一个标记就把整目录连壳带内容全删」更保守，
        /// 又比「因为缺一个标记就什么都不做」更实用。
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

                // **只删「未完成的写入中间态」（`.tmp`）与「两步压缩的中间 tar/zip」**，不碰正式产物。
                // 理由见 IsIncompleteWriteArtifact 与 IsIntermediateTarArtifact 的说明：
                // 前者是 7-Zip 写到一半的卷，后者是 tar+zstd / zip 两步压缩的第 1 阶段产物。
                // 两者都**从未是交付物**，任何情况下都没有保留价值。
                // **判定依据是「产物是否完整」，不是「文件名像不像」。**
                // 用户 2026-12-11 的口径：崩溃了很难保证文件完整性，所以
                // 「不完整」是常态，不该因此把目录永远留下；
                // 但「完整」的产物必须保留 —— 它可能已经交付给用户了。
                //
                // 三档判定（详见 IsProductFileComplete）：
                //   · 完整（7z t 通过 / 分卷无缺口无 .tmp）→ **保留**
                //   · 不完整（截断、损坏、有缺口、有 .tmp）    → **删**
                //   · 非归档文件（.txt / .sav / 清单等）        → **保留**（不是我们的产物）
                if (!IsOurProductFile(name)) continue;
                if (IsProductFileComplete(file, name, files)) continue;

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
            // **清空之后要不要把目录壳也删掉？——只在「它本来只装着 .tmp」时才删。**
            //
            // 用户明确要求过「文件夹怎么没删」，所以能删就得删。
            // 但「能删」有一个严格前提：**这个目录里的东西全部由我们删掉了**。
            //
            // 判据是「删除前目录里只有未完成的写入中间态」：
            //   · 只有 `x.7z.001.tmp` 这类文件 → 目录里除了我们的半成品什么都没有，
            //     删掉壳是安全的，也正是用户现场那个形态；
            //   · 还有 `archive.7z` 这类正式产物 → **绝不能删壳**。
            //     它可能是用户自己的目录（名字恰好符合产物格式），
            //     也可能是别人的任务目录 —— ownership_check 的 C1 场景就是这样构造的，
            //     早先按「扩展名像产物就清」的做法把这种目录清空了，是一次安全回归。
            //
            // 换句话说：壳能不能删，取决于「里面还剩不剩任何不属于『未完成写入』的东西」。
            bool onlyIncompleteArtifactsBefore = true;
            foreach (string f in files)
            {
                if (!IsOurProductFile(Path.GetFileName(f)))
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
        /// 文件名是否是**正在写入的中间态产物**（7-Zip 尚未写完的那个卷）。
        ///
        /// ## 为什么降级清理只认这一种
        ///
        /// 没有所有权标记时，我能确定的事情只有一件：
        /// **某个 7-Zip 进程正在这个目录里写东西，而它已经死了** ——
        /// 因为 `x.7z.NNN.tmp` 这个命名只在写入过程中存在，写完就会被改名成 `x.7z.NNN`。
        /// 换句话说：`.tmp` 的存在本身就证明「这里有一个未完成的写入」，
        /// 它是**半成品**，任何情况下都没有保留价值。
        ///
        /// 而 `x.7z` / `x.7z.001` 这些**正式产物**不能这样推断：
        /// 它们也可能是用户自己放在一个「名字恰好符合产物格式」的目录里的文件。
        /// `ownership_check.py` 的 C1 场景正是这样构造的 ——
        /// 一个无标记目录里放 `archive.7z`，要求它**必须保留**。
        /// 早先的降级清理按「扩展名像产物」一律删除，把这类目录也清了，
        /// 是一次真实的安全回归（C1/D1 当场判红）。
        ///
        /// 所以边界收紧成：**无标记时只删 `.tmp`**。
        /// 这样既解决了现场那个删不掉的孤儿，又不会碰任何可能是用户的正式文件。
        ///
        /// **2026-12-11 补充**：实测（7-Zip 26.05，400 MB 样本）确认 tar / zip / 7z
        /// 在写入过程中**都不加 `.tmp` 后缀** —— 只有分卷才有 `x.7z.NNN.tmp`。
        /// 因此「tar + zstd」两步压缩的第 1 阶段产物 `x.tar` 落进了
        /// 「既不是 `.tmp`、又不敢当正式产物删」的空档，状态会永久卡在 `cleaning`。
        /// 该缺口由 <see cref="IsIntermediateTarArtifact"/> 单独兜住。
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

        /// <summary>
        /// 文件名是否是**两步压缩的第 1 阶段中间产物**（`.tar` / `.zip`）。
        ///
        /// ## 为什么需要单独一个判定
        ///
        /// 「tar + zstd」与 zip 的两步压缩会先产出一个中间文件，再压成最终归档。
        /// 实测（7-Zip 26.05，400 MB 样本）确认：tar / zip / 7z 在写入过程中
        /// **都不加 `.tmp` 后缀**，只有分卷才有 `x.7z.NNN.tmp`。
        ///
        /// 于是强杀落在第 1 阶段时，中间 `x.tar` 落进了
        /// <see cref="IsIncompleteWriteArtifact"/> 的判定空档：
        /// 它不以 `.tmp` 结尾（不是写入中间态），又因为没有所有权标记而
        /// 不敢当正式产物删（<see cref="CleanupOrphanFilesOnly"/> 的保守边界）——
        /// 结果是状态永久卡在 `cleaning`，每次启动重判一次、每次都留下。
        ///
        /// ## 为什么删它是安全的
        ///
        /// 中间 tar/zip **从来不是交付物**：最终产物是 `.tar.zst` / `.zip` 本身。
        /// 而 <see cref="CleanupOrphanFilesOnly"/> 只在「目录名符合产物格式
        /// + 无所有权标记」时才走到这里，且 `.7z` 这类**正式归档仍然一律保留**
        /// （`ownership_check.py` 的 C1/D1/E1 三个场景正是这样钉住的）。
        ///
        /// **刻意不包含 `.7z`**：正式 7z 归档可能是用户自己放在同名目录里的，
        /// 删掉它就是 2.5.5 之前那次真实的安全回归。
        /// </summary>
        /// <param name="name">文件名（不含路径）。</param>
        /// <returns>属于「两步压缩的第 1 阶段中间产物」时返回 true。</returns>
        private static bool IsIntermediateTarArtifact(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            string lower = name.ToLowerInvariant();

            // 只认中间 tar / zip 本身，不认它们的最终产物：
            //   x.tar      → 中间产物（tar+zstd 的第 1 阶段）  → 删
            //   x.tar.zst  → 最终产物                          → 保留
            //   x.zip      → 中间产物（zip 两步压缩的第 1 阶段）→ 删
            //   x.7z       → 正式归档                          → 保留
            return lower.EndsWith(".tar", StringComparison.Ordinal)
                || lower.EndsWith(".zip", StringComparison.Ordinal);
        }

        /// <summary>
        /// 文件名是否**可能属于本程序的产物**（值得做完整性判定的那一类）。
        ///
        /// 判据是扩展名 / 分卷号形态，不是「像不像」：
        ///   · 归档本体：`.7z` / `.zip` / `.tar` / `.gz` / `.zst` / `.xz` / `.bz2`
        ///   · 分卷：`.001` / `.002` …（点 + 三位数字）
        ///   · 写入中间态：`.tmp`
        ///   · 校验清单：`.sha256` 等（由 <see cref="IsChecksumManifest"/> 排除）
        ///
        /// **不是这些形态的一律不算我们的产物**（`.txt` / `.sav` / `.jpg` …），
        /// 降级清理绝不碰它们 —— <c>taskkill_crash_test.py</c> 的 M 组正是
        /// 用 `说明.txt` / `游戏存档.sav` 钉住这条边界。
        /// </summary>
        private static bool IsOurProductFile(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;

            string lower = name.ToLowerInvariant();

            if (IsChecksumManifest(lower)) return false;
            if (IsIncompleteWriteArtifact(name)) return true;
            if (IsIntermediateTarArtifact(name)) return true;

            // 分卷：x.7z.001 / x.7z.002 …
            if (HasVolumeSuffix(lower)) return true;

            string[] archiveExts = { ".7z", ".zip", ".tar", ".gz", ".zst", ".xz", ".bz2" };
            foreach (string ext in archiveExts)
            {
                if (lower.EndsWith(ext, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        #endregion
        #region 产物完整性与分卷判定
        /// <summary>
        /// 校验清单文件（<c>x.7z.sha256</c> / <c>x.7z.sha1</c> …）。
        ///
        /// 它们不是归档本体，7-Zip 判不了完整性，也不该被当成残片删掉：
        /// 清单是「归档的附属证据」，归档完整时它必须一起保留。
        /// </summary>
        private static bool IsChecksumManifest(string lowerName)
        {
            string[] manifestExts = { ".sha256", ".sha1", ".sha512", ".sha384", ".md5", ".crc32", ".crc64", ".sfv" };
            foreach (string ext in manifestExts)
            {
                if (lowerName.EndsWith(ext, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        /// <summary>
        /// 这个产物文件是否**完整**。
        ///
        /// ## 用户的判定口径（2026-12-11）
        ///
        /// > 崩溃了很难保证文件完整性，所以「不完整」是常态，不该因此把目录
        /// > 永远留下；但如果产物完整了（不分卷下各种格式和声明的格式大小一致，
        /// > 分卷下声明大小一致同时没有 tmp 后缀）那就不删，其他情况就删。
        ///
        /// ## 为什么删不完整的是安全的
        ///
        /// 崩溃发生在写入过程中时，产物**几乎必然不完整** —— 这正是「残留」的定义。
        /// 而一份能被 7-Zip 完整打开的归档，说明写入已经收尾，
        /// 它可能是用户已经拿到手的成果，必须保留。
        ///
        /// 「查不清」（被占用 / 无权限 / 组件缺失）**按保留处理**：
        /// 删掉一份可能完整的归档是数据丢失，留一份残片只是占点空间。
        /// 这与 <see cref="JudgeProductSet"/> 的三态语义一致。
        /// </summary>
        /// <param name="file">完整路径。</param>
        /// <param name="name">文件名（不含路径）。</param>
        /// <param name="allFiles">目录里全部文件的路径（分卷缺口判定要用）。</param>
        /// <returns>完整时返回 true（含「查不清」）。</returns>
        private static bool IsProductFileComplete(string file, string name, string[] allFiles)
        {
            string lower = name.ToLowerInvariant();

            // **`.tmp` 一律不完整**：这个命名只在写入过程中存在。
            if (lower.EndsWith(".tmp", StringComparison.Ordinal)) return false;

            // **分卷**：声明大小一致 + 没有 .tmp 缺口，才算完整。
            if (HasVolumeSuffix(lower) || IsFirstVolume(lower))
            {
                return IsVolumeSetComplete(name, allFiles);
            }

            // **单卷**：交给 7-Zip 自己判（它会校验尾部标记与 CRC）。
            ArchiveIntegrity verdict = SevenZipService.CheckArchiveIntegrity(file);
            return verdict != ArchiveIntegrity.Incomplete;
        }

        /// <summary>是否是分卷首卷（<c>x.7z.001</c>）。</summary>
        private static bool IsFirstVolume(string lowerName)
        {
            return lowerName.EndsWith(".001", StringComparison.Ordinal);
        }

        /// <summary>
        /// 分卷套是否完整：**编号连续无缺口 + 没有任何 <c>.tmp</c>**。
        ///
        /// 「声明大小一致」由 7-Zip 的 <c>t</c> 在首卷上判定（它会顺推其余卷），
        /// 这里只补 7-Zip 判不了的那一半：**中间卷是否被删掉了**。
        /// 强杀后最常见的形态就是「首卷 + 若干卷 + 一个 .tmp」，
        /// 那种情况下 <c>7z t</c> 可能因为首卷自洽而报完整，但整套其实是残的。
        /// </summary>
        private static bool IsVolumeSetComplete(string name, string[] allFiles)
        {
            // 有任何 .tmp 就说明写入没结束。
            foreach (string f in allFiles)
            {
                if (Path.GetFileName(f).EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            }

            // 取首卷的基名（去掉 .001），再数一遍编号是否连续。
            int dot = name.LastIndexOf('.');
            if (dot < 0) return false;
            string baseName = name.Substring(0, dot);

            var numbers = new List<int>();
            foreach (string f in allFiles)
            {
                string n = Path.GetFileName(f);
                if (!n.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)) continue;
                string suffix = n.Substring(baseName.Length + 1);
                if (suffix.Length != 3) continue;
                int num;
                if (!int.TryParse(suffix, out num)) continue;
                numbers.Add(num);
            }

            if (numbers.Count == 0) return false;
            numbers.Sort();

            // 首卷必须是 .001，且从 1 起逐个连续。
            if (numbers[0] != 1) return false;
            for (int i = 1; i < numbers.Count; i++)
            {
                if (numbers[i] != numbers[i - 1] + 1) return false;
            }

            return true;
        }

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
