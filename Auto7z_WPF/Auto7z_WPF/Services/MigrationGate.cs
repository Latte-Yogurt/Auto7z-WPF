using System;
using System.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 数据目录搬迁期间的**读写隔离闸门**。
    ///
    /// ## 它要解决的问题
    ///
    /// 搬迁的语义是「把一整棵数据目录挪到另一处」，而日志、配置、任务状态
    /// 三个写入方随时可能在搬的过程中往**源目录**里写东西：
    ///
    ///   1. 迁移开始复制 `Auto7z_Issue_2026-11-20.log`
    ///   2. 后台线程正好写日志，追加了一行
    ///   3. 复制结束，源文件被删除
    ///   4. 目标文件只包含复制时读到的那部分 —— **第 2 步写的那行永久消失了**
    ///
    /// 配置与任务状态更糟：它们写的是「当前状态」，丢掉一次更新可能让
    /// TaskState 停在 active、或让用户刚改的压缩级别回到旧值。
    ///
    /// ## 为什么「先查布尔再写」不够（BUG-01）
    ///
    /// 第一版闸门是一个布尔标志：写入方 `if (MigrationGate.IsClosed) return;`，
    /// 搬迁方 `Enter()` 把它置真。看起来严谨，实际**没有建立任何先后关系**：
    ///
    ///     线程 A：检查 IsClosed → false
    ///     线程 A：取 _writeLock
    ///     线程 A：再检查 IsClosed → false
    ///     线程 A：**被挂起**（还没打开文件）
    ///     线程 B：Enter() → 关闭闸门 → 开始复制 → 复制完 → 删除源文件
    ///     线程 A：恢复 → 打开**已被删除的**源文件写入
    ///
    /// 那一行写进了一个「已经被搬走、正在被删掉」的 inode。
    /// 问题的本质是**检查与动手之间不是原子的**，加多少次检查都只是把窗口变窄。
    ///
    /// ## 现在的做法：读写锁
    ///
    ///   · 普通写入：取**读锁**，持有到文件写完关掉为止，然后释放
    ///   · 数据搬迁：取**写锁**，等所有已开始的写入结束才拿到
    ///
    /// 于是先后关系是真的被建立起来了，而不是「大概率没撞上」：
    ///
    ///     所有已开始的写入完成 ──► 搬迁取得独占 ──► 复制 / 提交 / 删除 ──► 释放 ──► 恢复写入
    ///
    /// 写锁只在「所有读锁持有者都退出」后才授予，这是 ReaderWriterLockSlim 的语义，
    /// 不是我们靠时间差凑出来的。
    ///
    /// ## 为什么写入方还会「放弃」而不是无限等
    ///
    /// 搬迁可能持续数秒。若写入方无限等待，一个后台日志线程就能把界面卡住数秒
    /// （配置保存、状态写盘可能在 UI 线程上）。限时等待可能丢失本次写入，
    /// 闸门本身不重放；配置可另行保存，日志本来是尽力而为，
    /// 搬迁期间本来就不该有任务在跑。
    ///
    /// 所以 <see cref="TryEnterWrite"/> 只等 <see cref="WriterWaitMilliseconds"/> 毫秒：
    ///
    ///   · 无争用时：`TryEnterReadLock` 可立即成功（不是每次都等 100ms）
    ///   · 搬迁刚开始、写入方同时进来：最多等 100ms，避免误判成「正在搬迁」而白白丢弃
    ///   · 其他线程搬迁时：等待读锁超时则放弃；本线程正在搬迁时直接放弃
    ///
    /// ## 同一线程上的重入（搬迁事务）
    ///
    /// 搬迁的完整语义不止「搬文件」，还包括**把模式切换提交上去**
    /// （改 `AppPaths.IsPortable`、重置日志路径）。这两步之间若开闸，
    /// 后台线程会按**旧模式**把日志写回刚被删掉的旧目录，下次启动又被判成便携模式
    /// —— 用户点了「取消便携」，重启却回到便携（BUG-03）。
    ///
    /// 所以闸门必须能被外层调用方**提前持有**并跨过模式提交。而搬迁类内部也需要
    /// 自己持一次闸（它是对外公开的，不能假设调用方一定包了事务）。
    /// `ReaderWriterLockSlim` 默认不允许递归，因此这里用线程本地深度做重入：
    /// 同一线程第二次进入只加计数，真正加解锁只发生在 0↔1 的边界上。
    ///
    /// **代价（如实写明）**：`SuspendWrites` 的进入与释放必须在**同一个线程**上配对。
    /// 搬迁可在线程池上执行，但持闸区间须在同一线程同步完成；若将来引入
    /// async/await，必须先重新设计这一层（`ThreadStatic` 深度会失效）。
    /// </summary>
    public static class MigrationGate
    {
        private static readonly ReaderWriterLockSlim _gate =
            new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);

        /// <summary>
        /// 写入方等锁的上限（毫秒）。
        ///
        /// 取值理由：够长，能吃掉「搬迁刚要开始」与「写入正要开始」撞在一起的那点抖动；
        /// 够短，限制单次写入等待读锁的时间，不是整个操作的耗时上限。
        /// </summary>
        private const int WriterWaitMilliseconds = 100;

        /// <summary>
        /// 搬迁方等写锁的上限（毫秒）。
        ///
        /// **必须与写入侧一样有界。**（D2-216）
        ///
        /// 早先 `SuspendWrites` 用的是无界的 `_gate.EnterWriteLock()` —— 一个卡住的
        /// 写入方（`LogService.WriteLog` 持读锁期间做 `Directory.CreateDirectory` +
        /// `StreamWriter` 写入；网络盘或杀软卡顿时读锁会被长期持有）就能让
        /// 便携切换**永久挂起**：
        ///   · `SetPortableMode` 跑在线程池，界面不冻，但 `_isPortableSwitching`
        ///     永远为 true，复选框永久失效；
        ///   · 而且日志也写不进去（同样要取闸），现场**无任何痕迹**。
        ///
        /// 写入侧 `TryEnterWrite` 本来就是有界的（<see cref="WriterWaitMilliseconds"/>），
        /// 搬迁侧却无界 —— 这个不对称本身就是缺陷。
        ///
        /// 取 30 秒：远大于任何正常的单次日志/配置写入（毫秒级），又不会让用户
        /// 面对一个「点了没反应、也没报错」的死界面。超时后按「放弃本次搬迁」处理，
        /// 由调用方如实上报失败。
        /// </summary>
        private const int SuspendWaitMilliseconds = 30000;

        // 当前线程持有写锁（= 正在执行搬迁）的重入深度。0 表示本线程没有持搬迁闸。
        [ThreadStatic] private static int _suspendDepth;

        // 当前线程持有读锁（= 正在写入）的重入深度。0 表示本线程没有持写入闸。
        [ThreadStatic] private static int _writerDepth;

        // 供只读查询与日志使用；真正的互斥由 _gate 保证，它只是「现在是否有搬迁」的快照。
        private static volatile bool _closed;

        // 仅供调试器观察误用，不在独占期间调用日志系统或外部监听器。
        private static int _invalidReleaseCount;

        /// <summary>
        /// 闸门是否关闭（即：当前正处于搬迁中）。
        ///
        /// **不要用它来做写入前的判断** —— 那正是 BUG-01 的成因。
        /// 写入方必须走 <see cref="TryEnterWrite"/>，让锁本身建立先后关系。
        /// 这个属性只用于诊断输出与「现在要不要提示用户」一类的旁观判断。
        /// </summary>
        public static bool IsClosed
        {
            get { return _closed; }
        }

        /// <summary>
        /// **当前线程**是否正持有搬迁独占闸（写锁）。
        ///
        /// 给 <see cref="IsClosed"/> 补上「是谁持有」这一维：
        /// `IsClosed == true` 只说明「有搬迁在进行」，可能是别的线程；
        /// 本线程自己持搬迁闸时，普通写入会被直接拒绝，反复重试会阻碍自身开闸。
        ///
        /// 收尾逻辑（<c>TaskStateService.MarkTaskFinished</c>）必须区分这两种情况：
        ///   · 别人在搬迁 → 值得重试，等到就是赚到；
        ///   · 自己在搬迁 → 立刻放弃，重试不能使自己开闸。
        /// </summary>
        public static bool IsWritingByCurrentThread
        {
            get { return _suspendDepth > 0; }
        }

        /// <summary>
        /// 写入方进入隔离区。**必须与 <see cref="ExitWrite"/> 成对调用。**
        ///
        /// 返回 false 表示「本次写入应当放弃」：等待读锁超时，
        /// 或本线程正在执行搬迁（不尝试再取读锁）。
        /// </summary>
        /// <returns>成功取得读锁返回 true；应当放弃本次写入返回 false。</returns>
        public static bool TryEnterWrite()
        {
            // 本线程正在搬迁：已有写锁，不再为普通写入申请读锁。
            if (_suspendDepth > 0) return false;

            // 同线程重入：外层已经持读锁，只加深度。
            // 这一支同时防住 LockRecursionPolicy.NoRecursion 的递归异常。
            if (_writerDepth > 0)
            {
                _writerDepth++;
                return true;
            }

            if (!_gate.TryEnterReadLock(WriterWaitMilliseconds)) return false;

            _writerDepth = 1;
            return true;
        }

        /// <summary>同线程每次成功进入配对退出一次；深度已为零时才是空操作。</summary>
        public static void ExitWrite()
        {
            if (_writerDepth <= 0) return;

            _writerDepth--;
            if (_writerDepth == 0) _gate.ExitReadLock();
        }

        /// <summary>
        /// 搬迁方进入独占区：等所有已开始的写入完成后，独占到本作用域结束。
        ///
        /// 同一线程可重入（外层事务 + 搬迁类内部各持一次），只在最外层真正加解锁。
        /// 返回值可用于同线程的 `using`，异常路径下也会调用释放逻辑 ——
        /// 搬迁中途抛异常却忘了开闸，会让此后所有日志静默消失，
        /// 那种故障极难排查（程序看起来「正常」，只是什么都没有记录）。
        /// </summary>
        /// <returns>须由进入线程处置的作用域；最外层退出时释放独占。</returns>
        /// <exception cref="TimeoutException">
        /// 等待独占写锁超过 <see cref="SuspendWaitMilliseconds"/> 时抛出。
        /// 调用方必须按「本次搬迁放弃」处理，并如实上报 ——
        /// 本次调用未取得独占，不代表其他线程没有在搬迁。
        /// </exception>
        public static IDisposable SuspendWrites()
        {
            if (_suspendDepth == 0)
            {
                // 这一句等所有读锁持有者退出 —— 这就是「先完成已有写入」的落点。
                //
                // **必须有界。**（D2-216）见 <see cref="SuspendWaitMilliseconds"/> 的说明：
                // 无界的 `EnterWriteLock()` 会让一个卡住的写入方把便携切换永久挂起，
                // 而日志同样要取闸，现场无任何痕迹。
                //
                // 超时抛 `TimeoutException`：本次没有拿到写锁，
                // 不据此判断全局模式，调用方按失败上报即可 ——
                // 这比「界面永久失效且无日志」安全得多。
                if (!_gate.TryEnterWriteLock(SuspendWaitMilliseconds))
                {
                    throw new MigrationGateTimeoutException(SuspendWaitMilliseconds);
                }

                _closed = true;
            }

            _suspendDepth++;
            return new SuspendScope();
        }

        private sealed class SuspendScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                if (_suspendDepth <= 0)
                {
                    // 跨线程释放（或用错线程）：正确做法本应是同一线程配对。
                    // 仅计数；非持有线程不能代为解锁，闸门可能一直关闭。
                    // 本作用域已标记为处置，原线程再次处置也不会重试。
                    Interlocked.Increment(ref _invalidReleaseCount);
                    try
                    {
                        _gate.ExitWriteLock();
                        _closed = false;
                    }
                    catch (SynchronizationLockException)
                    {
                        // 确实不是本线程持有的锁：只能保持现状，由调用方修正配对方式。
                    }
                    return;
                }

                _suspendDepth--;
                if (_suspendDepth > 0) return;

                _closed = false;
                _gate.ExitWriteLock();
            }
        }
    }

    // 只标识搬迁取闸超时；调用方负责本地化，不把其他操作的超时误报为未开始搬迁。
    internal sealed class MigrationGateTimeoutException : TimeoutException
    {
        internal int TimeoutMilliseconds { get; }

        internal MigrationGateTimeoutException(int timeoutMilliseconds)
            : base($"MigrationGate.SuspendWrites: timeout={timeoutMilliseconds} ms")
        {
            TimeoutMilliseconds = timeoutMilliseconds;
        }
    }
}
