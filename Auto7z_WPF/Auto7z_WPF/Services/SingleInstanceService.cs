using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Auto7z_WPF.Services
{
    public enum SingleInstanceListenerState
    {
        Stopped,
        Starting,
        Published,
        Stopping,
        Failed
    }

    public sealed class SingleInstanceListenerStatus
    {
        internal SingleInstanceListenerStatus(SingleInstanceListenerState state, string failureType,
            int failureHResult, int retryCount, long elapsedMilliseconds, bool published)
        {
            State = state;
            FailureType = failureType;
            FailureHResult = failureHResult;
            RetryCount = retryCount;
            ElapsedMilliseconds = elapsedMilliseconds;
            IsPublished = published;
        }

        public SingleInstanceListenerState State { get; private set; }
        public string FailureType { get; private set; }
        public int FailureHResult { get; private set; }
        public int RetryCount { get; private set; }
        public long ElapsedMilliseconds { get; private set; }
        public bool IsPublished { get; private set; }
    }

    public sealed class SingleInstanceListenerStatusChangedEventArgs : EventArgs
    {
        public SingleInstanceListenerStatusChangedEventArgs(SingleInstanceListenerStatus status)
        {
            Status = status;
        }

        public SingleInstanceListenerStatus Status { get; private set; }
    }

    internal enum HandoffResult
    {
        Unknown,     // 正文可能已发送，不能重放，也不能据此接管
        NotSent,     // 尚未尝试写入请求
        Rejected,    // 明确未入队
        Accepted,    // 只确认入队，不确认执行完成
        LocalOwner   // 未提交且已重新取得互斥量
    }

    /// <summary>
    /// 单实例控制：持有互斥量的进程可启动管道监听；后来的进程尝试转交路径。
    /// </summary>
    public class SingleInstanceService
    {
        #region 通道命名
        // 两个可执行体共用同一互斥名与管道名：它们读写同一份配置、处理同一批任务，
        // 只要有一个已经在跑，另一个就该把路径交出去而不是另起一份。
        private const string LegacyMutexName = "Local\\Auto7z_WPF_SingleInstance";

        private const string LegacyPipeName = "Auto7z_WPF_InstancePipe";

        private const char PathSeparator = '\n';

        // 提交时 AckOk 只确认入队，AckFail 明确拒绝，其余应答未知；查票只认 AckOk。
        private const string AckOk = "AUTO7Z_ACK_OK";
        private const string AckFail = "AUTO7Z_ACK_FAIL";

        /// <summary>未传入共享预算的重载使用的独立等待预算（毫秒）。</summary>
        private const int AckTimeoutMs = 5000;

        // One monotonic budget covers connect, handshake, body and reply. A slow
        // peer may make progress, but cannot renew the whole connection forever.
        private const int ConnectionBudgetMs = 25000;

        private const int ListenerRetryDelayMs = 200;
        private const int ListenerRetryDelayMaxMs = 2000;

        private sealed class IoBudget
        {
            private readonly long _deadline;

            internal IoBudget(int milliseconds)
            {
                long delta = (long)(milliseconds * (Stopwatch.Frequency / 1000.0));
                _deadline = Stopwatch.GetTimestamp() + Math.Max(1L, delta);
            }

            internal bool Expired { get { return RemainingMilliseconds <= 0; } }

            internal int RemainingMilliseconds
            {
                get
                {
                    long remaining = _deadline - Stopwatch.GetTimestamp();
                    if (remaining <= 0) return 0;
                    long milliseconds = (long)(remaining * 1000.0 / Stopwatch.Frequency);
                    if (milliseconds <= 0) return 1;
                    return milliseconds > int.MaxValue ? int.MaxValue : (int)milliseconds;
                }
            }
        }

        private static bool WaitForTask(Task task, IoBudget budget)
        {
            // 已故障或取消的任务也已完成；交给 Wait 观察并传播，不能当作写入成功。
            if (task.Status == TaskStatus.RanToCompletion || task.Wait(budget.RemainingMilliseconds)) return true;

            // 超时由调用方断开本次连接；只观察迟到故障，不继续读写或重放。
            task.ContinueWith(t => { var ignored = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return false;
        }

        /// <summary>
        /// 请求载荷的字节上限。
        ///
        /// 外壳扩展传的是路径串：200 条长路径约 40KB，取 8MB 有极大余量。
        /// 上限存在是为了挡住「长度字段被读成天文数字 → 申请巨量内存」。
        /// </summary>
        private const int MaxPayloadBytes = 8 * 1024 * 1024;

        // V1 只有正长度；负值探测不含路径，旧端只会回 FAIL 或断开。
        // V2 由接收端发放每连接一次性的请求号。只认本连接新号提交，旧号只能查询；
        // 即使收据已被覆盖，或进程重启丢失了收据，也不能用旧号再次入队。
        private const int OpenRequest = -2;
        private const int QueryReceipt = -3;
        private const int ScopeRequest = -4;
        private const string AckUnknown = "AUTO7Z_ACK_UNKNOWN";
        private const string AckReady = "AUTO7Z_ACK_READY";
        private const int MaxScopeBytes = 4096;
        private readonly Guid[] _accepted = new Guid[1024]; // 仅单个监听线程访问，不保留路径
        private int _nextReceipt;
        private bool _disposed;
        private Mutex _mutex;
        private volatile Thread _listener;
        private volatile bool _running;
        private SingleInstanceListenerStatus _listenerStatus =
            new SingleInstanceListenerStatus(SingleInstanceListenerState.Stopped, null, 0, 0, 0, false);
        private long _listenerStartedTimestamp;
        private string _listenerScopeIdentity;

        public event EventHandler<SingleInstanceListenerStatusChangedEventArgs> ListenerStatusChanged;

        public SingleInstanceListenerStatus ListenerStatus
        {
            get { lock (_lifecycleLock) return _listenerStatus; }
        }

        /// <summary>
        /// Stable owner domain for durable handoff records. It deliberately
        /// includes the current SID, session, coarse elevation class and the
        /// effective data root. The existing Local mutex/pipe names remain
        /// session-local; this helper does not widen them to Global.
        /// </summary>
        internal static string GetCurrentInstanceScopeIdentity()
        {
            try
            {
                string sid;
                bool elevated;
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    sid = identity.User == null ? "unknown" : identity.User.Value;
                    elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
                int session;
                using (var process = Process.GetCurrentProcess()) session = process.SessionId;
                string root = NormalizeScopePath(AppPaths.DataDirectory);
                string program = NormalizeScopePath(AppPaths.GetProgramDirectory());
                string material = sid + "|session=" + session + "|elevated=" + (elevated ? "1" : "0")
                    + "|root=" + root + "|program=" + program;
                using (SHA256 sha = SHA256.Create())
                {
                    return "scope-v1:" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(material)))
                        .Replace("-", string.Empty);
                }
            }
            catch
            {
                return null;
            }
        }

        // 仅规范化 Windows 路径拼写，不访问目录，也不解析链接、短名称或共享目标。
        private static string NormalizeScopePath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }

        private static bool UsesLegacyInstanceDomain()
        {
            try
            {
                if (AppPaths.IsPortable) return false;
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(local)) return false;
                string expected = Path.GetFullPath(Path.Combine(local, AppPaths.DataFolderName))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string actual = Path.GetFullPath(AppPaths.DataDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string GetInstanceObjectName(string legacyName, string scope)
        {
            if (UsesLegacyInstanceDomain()) return legacyName;
            // A missing identity must not collapse all users/roots into one
            // object. PID makes the fail-closed name private to this process.
            string material = scope;
            if (material == null)
            {
                using (var process = Process.GetCurrentProcess()) material = "unavailable|pid=" + process.Id;
            }
            using (SHA256 sha = SHA256.Create())
            {
                string suffix = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(material)))
                    .Replace("-", string.Empty);
                return legacyName + "_" + suffix;
            }
        }

        /// <summary>
        /// 监听线程的**生命周期锁**。锁内复查运行状态并发布管道，或置停并摘下管道引用；
        /// 创建和关闭在锁外完成。若发布与置停不互斥，就会出现 BUG-04 的窗口：
        ///
        ///   线程 B：通过 `while (_running)` 检查 → 被抢占
        ///   线程 A：`_running = false`；读 `_currentPipe` 得 **null**；Join 等待
        ///   线程 B：恢复 → 新建管道 → 发布 → 阻塞在 `WaitForConnection()`
        ///
        /// 结果：没人关这个新建的管道，线程永久阻塞，Join 超时后互斥量照样被释放，
        /// 新旧两个实例就同时监听同名管道了。
        ///
        /// 加了锁之后，线程 B 在发布管道时必须重新取锁并复查 `_running`，
        /// 此时 `_running` 已为 false，它关掉刚建的管道直接退出，窗口消失。
        /// </summary>
        private readonly object _lifecycleLock = new object();
        private readonly string _mutexName;
        private readonly string _pipeName;

        /// <summary>
        /// 监听线程当前阻塞在其上的服务端管道。`Dispose()` 靠关闭它来打断
        /// `WaitForConnection()` —— 设 `_running = false` 唤不醒一个阻塞调用。
        /// **只在 `_lifecycleLock` 内读写。**
        /// </summary>
        private NamedPipeServerStream _currentPipe;
        private bool _replyInProgress;
        private Task _drainTask;

        public SingleInstanceService()
        {
            string scope = GetCurrentInstanceScopeIdentity();
            _mutexName = GetInstanceObjectName(LegacyMutexName, scope);
            _pipeName = GetInstanceObjectName(LegacyPipeName, scope);
        }

        // 线程启动不是服务就绪；只有管道确实已发布时才为真（连接交替时可短暂为假）。
        internal bool IsListenerPublished
        {
            get { lock (_lifecycleLock) return _running && _currentPipe != null; }
        }

        /// <summary>
        /// Dispose 里第一次等待监听线程退出的上限。
        ///
        /// 正常路径上，关掉 `_currentPipe` 之后线程会在几毫秒内退出；
        /// 这个超时只是兜底，防止无法打断的极端情形把关闭流程卡死。
        /// 早先这里是 1000ms 且**没有**主动打断，等 1 秒纯属白等。
        /// </summary>
        private const int ListenerJoinTimeoutMs = 2000;

        /// <summary>
        /// 第一次 Join 未能确认退出后的第二次机会。
        ///
        /// 首次等待未确认线程退出，不能据此判断它停在哪一步 ——
        /// 除了管道操作，线程也可能还在执行回调。
        /// 此时不能直接放行：线程还活着就释放互斥量，
        /// 等于让新实例和一个还在占着管道名的旧线程并存。
        /// 复查是否还有管道可关，再等一次；仍未确认退出则不释放互斥量。
        /// </summary>
        private const int SecondJoinTimeoutMs = 1000;
        #endregion

        #region 路径交接
        // 交接里必须带上模式开关，否则「右键解压」会变成「压缩」。
        //
        // 这是真实缺陷：外壳扩展以 -uz 启动第二个进程，第二个进程发现已有实例在跑，
        // 就把路径交给它然后自己退出。若交接只传路径，-uz 就在这一步丢了 ——
        // 接收方按自己的界面模式处理，默认或压缩模式下就成了压缩。
        // 症状极具误导性：菜单发的是 -uz、日志显示进程正常、产物却是压缩包。
        private const string ModeMarker = "AUTO7Z_MODE=";

        private static bool IsValidPayloadLength(long bytes)
        {
            return bytes > 0 && bytes <= MaxPayloadBytes;
        }

        // 保留原有 UTF-8 线格式。先算模式行、分隔符和每条路径的总字节数，
        // 超限时不连接，合法时只分配最终字节数组，不再拼出整批 UTF-16 副本。
        private static byte[] BuildPayload(string[] paths, string mode)
        {
            if (paths == null || paths.Length == 0) return null;
            if (mode != null && mode.Length > MaxPayloadBytes) return null;
            string prefix = string.IsNullOrEmpty(mode) ? string.Empty : ModeMarker + mode + PathSeparator;
            Encoding utf8 = Encoding.UTF8;
            long bytes = (long)utf8.GetByteCount(prefix) + paths.Length - 1;
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (path.Length > MaxPayloadBytes - bytes) return null;
                bytes += utf8.GetByteCount(path);
            }
            if (!IsValidPayloadLength(bytes)) return null;

            byte[] data = new byte[(int)bytes];
            int offset = utf8.GetBytes(prefix, 0, prefix.Length, data, 0);
            for (int i = 0; i < paths.Length; i++)
            {
                if (i > 0) data[offset++] = (byte)PathSeparator;
                string path = paths[i];
                if (!string.IsNullOrEmpty(path))
                    offset += utf8.GetBytes(path, 0, path.Length, data, offset);
            }
            return data;
        }

        /// <summary>兼容旧调用方。false 包括投递结果未知，绝不是允许本地重放的信号。</summary>
        public static bool SendToRunningInstance(string[] paths, string mode = null)
        {
            return Deliver(paths, mode) == HandoffResult.Accepted;
        }

        internal HandoffResult HandOffOrAcquire(string[] paths, string mode)
        {
            var result = Deliver(paths, mode);
            if ((result == HandoffResult.NotSent || result == HandoffResult.Rejected) && TryAcquire())
                return HandoffResult.LocalOwner;
            return result;
        }

        internal static HandoffResult Deliver(string[] paths, string mode)
        {
            var result = HandoffResult.NotSent;
            Guid request = Guid.Empty;
            var budget = new IoBudget(ConnectionBudgetMs);
            bool connected = false;
            try
            {
                var data = BuildPayload(paths, mode);
                if (data == null) return result;
                using (var pipe = Connect(budget))
                {
                    connected = true;
                    request = Open(pipe, budget);
                    if (request != Guid.Empty)
                    {
                        Write(pipe, request.ToByteArray(), budget);
                        if (!NegotiateScope(pipe, budget))
                        {
                            // No body has been sent. An endpoint that cannot
                            // prove the same data-root domain is a hard reject,
                            // never a V1 fallback.
                            result = HandoffResult.Rejected;
                        }
                        else
                        {
                            result = HandoffResult.Unknown; // 从这里开始，任何异常都不能触发本地执行
                            result = Submit(pipe, data, budget);
                        }
                    }
                }
                if (request == Guid.Empty && connected) result = HandoffResult.Rejected;
            }
            catch (Exception)
            {
                /* 保留最后确定的阶段，包括写异常和 ACK 超时。 */
            }

            // 不论原互斥量是否还存在，未知态只允许无正文的只读查询。
            if (result == HandoffResult.Unknown && request != Guid.Empty && ConfirmReceipt(request, budget))
                return HandoffResult.Accepted;
            return result;
        }

        private static NamedPipeClientStream Connect(IoBudget budget)
        {
            var pipe = new NamedPipeClientStream(".",
                GetInstanceObjectName(LegacyPipeName, GetCurrentInstanceScopeIdentity()),
                PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(budget.RemainingMilliseconds);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        private static void Write(Stream pipe, byte[] bytes)
        {
            Write(pipe, bytes, new IoBudget(AckTimeoutMs));
        }

        private static void Write(Stream pipe, byte[] bytes, IoBudget budget)
        {
            Task write = pipe.WriteAsync(bytes, 0, bytes.Length);
            if (!WaitForTask(write, budget)) throw new TimeoutException();
            write.GetAwaiter().GetResult();
        }

        // 按字节流读到指定上限或 EOF。ACK 只认完整匹配，截断、前缀或多余字节不是拒绝证明。
        private static async Task<byte[]> ReadReplyAsync(Stream pipe, int limit)
        {
            return await ReadReplyAsync(pipe, limit, new IoBudget(AckTimeoutMs)).ConfigureAwait(false);
        }

        private static Task<byte[]> ReadReplyAsync(Stream pipe, int limit, IoBudget budget)
        {
            var bytes = new byte[limit];
            int count = 0;
            while (count < limit)
            {
                Task<int> pending = pipe.ReadAsync(bytes, count, limit - count);
                if (!WaitForTask(pending, budget)) throw new TimeoutException();
                int read = pending.GetAwaiter().GetResult();
                if (read == 0) break;
                count += read;
            }
            if (count < limit) Array.Resize(ref bytes, count);
            return Task.FromResult(bytes);
        }

        private static Guid Open(Stream pipe)
        {
            return Open(pipe, new IoBudget(AckTimeoutMs));
        }

        private static Guid Open(Stream pipe, IoBudget budget)
        {
            try
            {
                Write(pipe, BitConverter.GetBytes(OpenRequest), budget);
                // 固定 16 字节。V1 的 ACK_FAIL 只有 15 字节，不会被当成请求号。
                var reply = ReadReplyAsync(pipe, 16, budget);
                if (!WaitForTask(reply, budget)) throw new TimeoutException();
                return reply.GetAwaiter().GetResult().Length == 16 ? new Guid(reply.GetAwaiter().GetResult()) : Guid.Empty;
            }
            catch (IOException)
            {
                return Guid.Empty;
            }
            catch (TimeoutException)
            {
                // The probe has not written a body; caller treats this as a
                // non-delivery rejection and never falls back to V1.
                return Guid.Empty;
            }
            catch (AggregateException ex) when (ex.GetBaseException() is IOException)
            {
                return Guid.Empty;
            }
        }

        private static HandoffResult Submit(Stream pipe, byte[] data)
        {
            return Submit(pipe, data, new IoBudget(AckTimeoutMs));
        }

        private static HandoffResult Submit(Stream pipe, byte[] data, IoBudget budget)
        {
            Write(pipe, BitConverter.GetBytes(data.Length), budget);
            Write(pipe, data, budget);
            return WaitForAck(pipe, budget);
        }

        private static HandoffResult WaitForAck(Stream pipe)
        {
            return WaitForAck(pipe, new IoBudget(AckTimeoutMs));
        }

        private static HandoffResult WaitForAck(Stream pipe, IoBudget budget)
        {
            var read = ReadReplyAsync(pipe, 32, budget);
            if (!WaitForTask(read, budget)) return HandoffResult.Unknown;
            string reply = Encoding.UTF8.GetString(read.GetAwaiter().GetResult());
            if (string.Equals(reply, AckOk, StringComparison.Ordinal)) return HandoffResult.Accepted;
            if (string.Equals(reply, AckFail, StringComparison.Ordinal)) return HandoffResult.Rejected;
            return HandoffResult.Unknown;
        }

        private static bool ConfirmReceipt(Guid request)
        {
            return ConfirmReceipt(request, new IoBudget(AckTimeoutMs));
        }

        private static bool ConfirmReceipt(Guid request, IoBudget budget)
        {
            try
            {
                using (var pipe = Connect(budget))
                {
                    Write(pipe, BitConverter.GetBytes(QueryReceipt), budget);
                    if (!NegotiateScope(pipe, budget)) return false;
                    Write(pipe, request.ToByteArray(), budget);
                    return WaitForAck(pipe, budget) == HandoffResult.Accepted;
                }
            }
            catch (Exception)
            {
                return false;
            } // 查询失败、换主、旧端的 FAIL 都不能推翻未知态
        }

        private static bool NegotiateScope(Stream pipe, IoBudget budget)
        {
            string scope = GetCurrentInstanceScopeIdentity();
            if (string.IsNullOrEmpty(scope)) return false;
            byte[] bytes = Encoding.UTF8.GetBytes(scope);
            if (bytes.Length == 0 || bytes.Length > MaxScopeBytes) return false;
            Write(pipe, BitConverter.GetBytes(ScopeRequest), budget);
            Write(pipe, BitConverter.GetBytes(bytes.Length), budget);
            Write(pipe, bytes, budget);
            return WaitForReady(pipe, budget);
        }

        private static bool WaitForReady(Stream pipe, IoBudget budget)
        {
            try
            {
                var read = ReadReplyAsync(pipe, Encoding.UTF8.GetByteCount(AckReady), budget);
                if (!WaitForTask(read, budget)) return false;
                string reply = Encoding.UTF8.GetString(read.GetAwaiter().GetResult());
                return string.Equals(reply, AckReady, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        #endregion

        /// <summary>
        /// 从管道读一个 4 字节小端整数（控制码或请求载荷的长度前缀）。
        ///
        /// 未读满即遇到 EOF 时返回 -1：调用方据此判为坏请求并尝试回 ACK_FAIL，
        /// 而不是当成 0 长度继续往下走。
        /// </summary>
        /// <param name="pipe">服务端管道。</param>
        /// <returns>控制码或载荷长度；未读满即遇到 EOF 返回 -1。</returns>
        private static int ReadInt32(NamedPipeServerStream pipe)
        {
            return ReadInt32(pipe, new IoBudget(AckTimeoutMs));
        }

        private static int ReadInt32(NamedPipeServerStream pipe, IoBudget budget)
        {
            byte[] buf = new byte[4];
            int offset = 0;
            while (offset < 4)
            {
                int n = ReadWithProgress(pipe, buf, offset, 4 - offset, budget);
                if (n <= 0) return -1;
                offset += n;
            }
            return BitConverter.ToInt32(buf, 0);
        }

        // 此重载为单次读取创建独立预算；监听循环调用下方重载，沿用本连接的 25 秒总预算。
        // 读到部分正文不会重置截止时间。
        private static int ReadWithProgress(Stream pipe, byte[] buffer, int offset, int count)
        {
            return ReadWithProgress(pipe, buffer, offset, count, new IoBudget(AckTimeoutMs));
        }

        private static int ReadWithProgress(Stream pipe, byte[] buffer, int offset, int count, IoBudget budget)
        {
            var read = pipe.ReadAsync(buffer, offset, count);
            if (WaitForTask(read, budget)) return read.GetAwaiter().GetResult();
            throw new TimeoutException();
        }

        private static Guid ReadRequestId(Stream pipe)
        {
            return ReadRequestId(pipe, new IoBudget(AckTimeoutMs));
        }

        private static Guid ReadRequestId(Stream pipe, IoBudget budget)
        {
            byte[] bytes = new byte[16];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = ReadWithProgress(pipe, bytes, offset, bytes.Length - offset, budget);
                if (read == 0) return Guid.Empty;
                offset += read;
            }
            return new Guid(bytes);
        }

        private bool TryReadScope(NamedPipeServerStream pipe, IoBudget budget)
        {
            int marker = ReadInt32(pipe, budget);
            if (marker != ScopeRequest) return false;
            int length = ReadInt32(pipe, budget);
            if (length <= 0 || length > MaxScopeBytes) return false;
            byte[] bytes = new byte[length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = ReadWithProgress(pipe, bytes, offset, bytes.Length - offset, budget);
                if (count <= 0) return false;
                offset += count;
            }
            string scope = Encoding.UTF8.GetString(bytes);
            bool match = !string.IsNullOrEmpty(_listenerScopeIdentity)
                && string.Equals(_listenerScopeIdentity, scope, StringComparison.Ordinal);
            if (!match)
            {
                new LogService().WriteLog("单实例接收域校验失败，拒绝请求；旧客户端或数据根不匹配，需升级/核对数据目录",
                    LogService.ErrorLevel.Warning);
            }
            return match;
        }

        // 回写失败不撤销入队，也不删除查询收据。
        private void WriteAck(NamedPipeServerStream pipe, string reply)
        {
            WriteAck(pipe, reply, new IoBudget(AckTimeoutMs));
        }

        private void WriteAck(NamedPipeServerStream pipe, string reply, IoBudget budget)
        {
            Task pendingDrain = null;
            try
            {
                WriteAckCoreBounded(pipe, reply, pipe.WaitForPipeDrain, budget, out pendingDrain);
            }
            catch (Exception) when (reply != AckReady)
            {
                // 最终应答失败不撤销收据；READY 写失败则由外层断开，不继续读取。
            }
            if (pendingDrain != null) TrackPendingDrain(pendingDrain);
        }

        private void TrackPendingDrain(Task pendingDrain)
        {
            try
            {
                pendingDrain.Wait(SecondJoinTimeoutMs);
            }
            catch (AggregateException)
            {
                // 对端断开也能结束排空任务；应答失败不撤回收据，更不代表线程仍在运行。
            }
            if (pendingDrain.IsCompleted) return;

            // WaitForPipeDrain 不能取消。超时停收；监听线程退出不代表排空线程也已退出。
            SingleInstanceListenerStatus failed;
            lock (_lifecycleLock)
            {
                _drainTask = pendingDrain;
                _running = false;
                failed = _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Failed,
                    new TimeoutException(), 0, false);
            }
            RaiseListenerStatus(failed);
        }

        private static void WriteAckCore(Stream output, string reply, Action drain)
        {
            Task ignored;
            WriteAckCoreBounded(output, reply, drain, new IoBudget(AckTimeoutMs), out ignored);
        }

        private static bool WriteAckCoreBounded(Stream output, string reply, Action drain, IoBudget budget,
            out Task drainTask)
        {
            drainTask = null;
            byte[] bytes = Encoding.UTF8.GetBytes(reply);
            // 默认管道缓冲区下，停读可能卡在 Write 本身，尚未走到 WaitForPipeDrain。
            // 只限本次写入；超时关闭连接，不改动已提交的队列和收据。
            Write(output, bytes, budget);

            // 拒绝超长请求时旧客户端可能还阻塞在写正文，不能再等它读 ACK。
            // 失败应答尽力发送即可；成功时仍等对端读走，避免交接成功却重复执行。
            if (!string.Equals(reply, AckOk, StringComparison.Ordinal)) return false;
            output.Flush();
            drainTask = Task.Factory.StartNew(drain, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!WaitForTask(drainTask, budget))
            {
                // WaitForPipeDrain has no cancellation API. Closing this exact
                // pipe is the only safe bounded stop; do not reuse its handle
                // for the next connection and do not withdraw the receipt.
                try { output.Dispose(); } catch { }
                return false;
            }
            drainTask.GetAwaiter().GetResult();
            drainTask = null;
            return true;
        }


        #region 互斥量与监听
        /// <summary>尝试成为唯一实例，抢到互斥量返回 true。</summary>
        public bool TryAcquire()
        {
            lock (_lifecycleLock)
            {
                if (_disposed || _mutex != null) return false;
                var mutex = new Mutex(true, _mutexName, out bool createdNew);
                if (!createdNew)
                {
                    mutex.Dispose();
                    return false;
                }
                _mutex = mutex;
                return true;
            }
        }

        /// <summary>启动后台监听线程，收到一批路径与模式就回调。</summary>
        /// <param name="onFiles">收到时触发，第二参数为模式开关，可能为 null。</param>
        public void StartListener(Action<string[], string> onFiles)
        {
            if (onFiles == null) return;
            // 兼容 Action 约定：正常返回表示接收成功；抛出时不应答。
            StartQueueListener((files, mode) => { onFiles(files, mode); return true; });
        }

        internal void StartQueueListener(Func<string[], string, bool> onFiles)
        {
            if (onFiles == null) throw new ArgumentNullException(nameof(onFiles));
            StartListenerCore((request, files, mode) => onFiles(files, mode));
        }

        /// <summary>
        /// Starts the durable handoff adapter. A V2 ticket is passed to the
        /// commit callback; V1 (no ticket) is deliberately rejected because it
        /// cannot be tied to a durable receipt. Callback exceptions remain
        /// Unknown (no FAIL is fabricated after a possible commit).
        /// </summary>
        internal void StartDurableListener(Func<Guid, string[], string, bool> commit)
        {
            if (commit == null) throw new ArgumentNullException(nameof(commit));
            StartListenerCore((request, files, mode) => request != Guid.Empty && commit(request, files, mode));
        }

        private void StartListenerCore(Func<Guid, string[], string, bool> onFiles)
        {
            SingleInstanceListenerStatus startupStatus;
            SingleInstanceListenerStatus failureStatus = null;
            lock (_lifecycleLock)
            {
                // 发布线程与 Start 必须同锁完成，不能让 Dispose 误判为尚未启动。
                if (_disposed || _mutex == null || _listener != null) throw new InvalidOperationException();
                _running = true;
                _listenerScopeIdentity = GetCurrentInstanceScopeIdentity();
                _listenerStartedTimestamp = Stopwatch.GetTimestamp();
                _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Starting, null, 0, false);
                startupStatus = _listenerStatus;
                _listener = new Thread(() => ListenLoop(onFiles))
                {
                    IsBackground = true,
                    Name = "Auto7z 单实例监听"
                };
                try
                {
                    _listener.Start();
                }
                catch (Exception ex)
                {
                    _running = false;
                    _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Failed, ex, 0, false);
                    failureStatus = _listenerStatus;
                }
            }
            RaiseListenerStatus(failureStatus ?? startupStatus);
            if (failureStatus != null) throw new InvalidOperationException("单实例监听线程启动失败", null);
        }

        private SingleInstanceListenerStatus MakeListenerStatusLocked(SingleInstanceListenerState state,
            Exception failure, int retryCount, bool published)
        {
            long elapsed = _listenerStartedTimestamp == 0
                ? 0
                : (long)((Stopwatch.GetTimestamp() - _listenerStartedTimestamp) * 1000.0 / Stopwatch.Frequency);
            return new SingleInstanceListenerStatus(state,
                failure == null ? null : failure.GetType().Name,
                failure == null ? 0 : failure.HResult,
                retryCount, elapsed, published);
        }

        private SingleInstanceListenerStatus UpdatePublishedStatus()
        {
            lock (_lifecycleLock)
            {
                _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Published, null, 0, true);
                return _listenerStatus;
            }
        }

        private SingleInstanceListenerStatus UpdateFailedStatus(Exception failure, int retryCount)
        {
            lock (_lifecycleLock)
            {
                _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Failed, failure, retryCount, false);
                return _listenerStatus;
            }
        }

        private void RaiseListenerStatus(SingleInstanceListenerStatus status)
        {
            EventHandler<SingleInstanceListenerStatusChangedEventArgs> handler = ListenerStatusChanged;
            if (handler == null) return;
            try
            {
                handler(this, new SingleInstanceListenerStatusChangedEventArgs(status));
            }
            catch
            {
                // A diagnostic subscriber must never kill the listener thread.
            }
        }

        #endregion
        #region 命名管道监听循环
        private void ListenLoop(Func<Guid, string[], string, bool> onFiles)
        {
            bool unavailable = false;
            int retryCount = 0;
            int retryDelayMs = ListenerRetryDelayMs;
            while (_running)
            {
                NamedPipeServerStream pipe = null;
                IoBudget budget = null;
                try
                {
#if DEBUG
                    // 确定性测试挂点：让测试把线程精确定位在「通过检查之后、创建管道之前」。
                    // 只有在那里调用 Dispose，才能区分「有生命周期锁」与「没有」。
                    TestHooks.InvokeBeforePipeCreate();
#endif
                    // 每轮都新建一个服务端管道：一个实例只服务一次连接，
                    // 本循环不复用已连接的实例，处理结束后在 finally 中关闭。
                    //
                    // **InOut 而不是 In**：要给发送方回 ACK（P2-03）。
                    pipe = new NamedPipeServerStream(
                        _pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                    bool stopRequested;
                    lock (_lifecycleLock)
                    {
                        // **发布管道必须与复查停止标志在同一把锁里。**
                        //
                        // 早先是裸赋值 `_currentPipe = pipe;`，没有复查 ——
                        // 于是 Dispose 可能在「赋值」之前读到 null 并放走线程，
                        // 线程随后带着一个没人关的管道阻塞到永远（BUG-04）。
                        //
                        // 现在：Dispose 也要取这把锁才能设 `_running=false` 并读 `_currentPipe`，
                        // 因此两者必然形成先后 —— 要么线程先发布（Dispose 能看到并关掉它），
                        // 要么 Dispose 先完成（线程在这里看到 `_running=false` 并自己关掉）。
                        // 没有第三种可能。
                        if (!_running)
                        {
                            stopRequested = true;
                        }
                        else
                        {
                            _currentPipe = pipe;
                            stopRequested = false;
                        }
                    }

                    if (stopRequested)
                    {
                        // 已经不需要监听了：把刚建的管道关掉再退出，别留着占管道名。
                        try { pipe.Dispose(); } catch { /* 有意忽略：刚建出来的管道 */ }
                        return;
                    }

                    RaiseListenerStatus(UpdatePublishedStatus());
                    retryCount = 0;
                    retryDelayMs = ListenerRetryDelayMs;

                    if (unavailable)
                    {
                        unavailable = false;
                        new LogService().WriteLog("单实例接收管道已恢复发布", LogService.ErrorLevel.Info);
                    }
                    // 当前管道已在锁内登记，让 Dispose 能主动打断等待。
                    //
                    // **不能只靠 `_running` 标志。** `WaitForConnection()` 是阻塞调用，
                    // 设标志不会唤醒它；早先 `Dispose()` 只写 `_running = false` 再 `Join(1000)`，
                    // 1 秒后放弃 —— 线程仍挂在 WaitForConnection 上。
                    // 它是后台线程、不会阻止进程退出，但会在关闭期间继续占着管道名，
                    // 于是「关闭后立即重启」的新实例可能抢不到管道。
                    pipe.WaitForConnection();

                    // 唤醒后立刻复查：可能是 Dispose 关掉管道才让我们出来的。
                    if (!_running) return;

                    budget = new IoBudget(ConnectionBudgetMs);

                    // **按「长度前缀」读，而不是 ReadToEnd。**
                    //
                    // ReadToEnd 要等写端关闭才返回，而发送方写完还要等 ACK ——
                    // 两边互等。长度前缀让这里不必等 EOF 就能读满整条请求。
                    pipe.ReadMode = PipeTransmissionMode.Byte;

                    Guid request = Guid.Empty;
                    int length = ReadInt32(pipe, budget);
                    if (length == QueryReceipt)
                    {
                        if (!TryReadScope(pipe, budget))
                        {
                            WriteAck(pipe, AckFail, budget);
                            continue;
                        }
                        WriteAck(pipe, AckReady, budget);
                        Guid id = ReadRequestId(pipe, budget);
                        bool found = id != Guid.Empty && Array.IndexOf(_accepted, id) >= 0;
                        WriteAck(pipe, found ? AckOk : AckUnknown, budget);
                        continue;
                    }
                    if (length == OpenRequest)
                    {
                        request = Guid.NewGuid();
                        byte[] ticket = request.ToByteArray();
                        Write(pipe, ticket, budget);
                        if (ReadRequestId(pipe, budget) != request)
                        {
                            // 旧票重放不是新请求，也不是「从未接收」的证据。
                            WriteAck(pipe, AckUnknown, budget);
                            continue;
                        }
                        if (!TryReadScope(pipe, budget))
                        {
                            WriteAck(pipe, AckFail, budget);
                            continue;
                        }
                        WriteAck(pipe, AckReady, budget);
                        length = ReadInt32(pipe, budget);
                    }
                    else
                    {
                        // V1/old V2 clients cannot prove their data-root
                        // domain. Reject before reading any path bytes.
                        WriteAck(pipe, AckFail, budget);
                        continue;
                    }
                    if (!IsValidPayloadLength(length))
                    {
                        // 长度非法：本连接没有提交任何路径。
                        WriteAck(pipe, AckFail, budget);
                        continue;
                    }

                    byte[] buffer = new byte[length];
                    int offset = 0;
                    while (offset < length)
                    {
                        int n = ReadWithProgress(pipe, buffer, offset, length - offset, budget);
                        if (n <= 0) break;
                        offset += n;
                    }

                    string text = offset == length ? Encoding.UTF8.GetString(buffer) : null;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        WriteAck(pipe, AckFail, budget);
                        continue;
                    }

                    var paths = new List<string>();
                    string mode = null;

                    foreach (string line2 in text.Split(PathSeparator))
                    {
                        // **路径不能 Trim。**（D2-226）
                        //
                        // 发送侧 `BuildPayload` 只用 `\n` 拼接，**不做任何 trim**；
                        // 而这里早先对每一行都 `Trim()` —— 两边口径不一致。
                        //
                        // 后果：Windows 允许文件名**以空格开头**（Win32 只剥结尾空格），
                        // 用户选中的 ` a.txt` 交接过去变成 `a.txt` → `StartTaskForFiles`
                        // 的 `File.Exists` 判假 → 整批被判「路径均不存在」。
                        // 而发送方此时已经收到 `AckOk` 并退出 ——
                        // **用户选中的文件凭空消失，且没有任何一方报错**。
                        //
                        // 只去掉分隔符本身带来的**结尾** `\r`（`\r\n` 形态的残留），
                        // 保留路径首尾的真实空格。
                        string line = line2.TrimEnd('\r');
                        if (line.Length == 0) continue;

                        // 发送方把模式标记放在头部；这里逐行识别，命中时不当路径。
                        // 标记本身不含空格，按原样比较即可。
                        if (line.StartsWith(ModeMarker, StringComparison.OrdinalIgnoreCase))
                        {
                            string value = line.Substring(ModeMarker.Length).Trim();
                            if (value.Length > 0) mode = value;
                            continue;
                        }

                        paths.Add(line);
                    }

                    // false 必须表示未入队；回调若在提交后异常，直接断开，不能发 FAIL。
                    bool scopeMismatch;
                    lock (_lifecycleLock)
                    {
                        if (!_running) return;
                        scopeMismatch = !string.Equals(_listenerScopeIdentity, GetCurrentInstanceScopeIdentity(), StringComparison.Ordinal);
                        if (!scopeMismatch)
                        {
                            // 先标记整个提交/记票/回执区间，Dispose 给它一次有界完成机会。
                            // 锁外调用业务回调，不能用生命周期锁等待 GUI 或任意回调。
                            _replyInProgress = true;
                        }
                    }
                    if (scopeMismatch)
                    {
                        // The data root/session/elevation domain changed while
                        // this owner was alive. Never commit across that boundary.
                        WriteAck(pipe, AckFail, budget);
                        continue;
                    }
                    if (paths.Count == 0 || !onFiles(request, paths.ToArray(), mode))
                    {
                        WriteAck(pipe, AckFail, budget);
                        continue;
                    }
                    if (request != Guid.Empty)
                    {
                        _accepted[_nextReceipt] = request;
                        _nextReceipt = (_nextReceipt + 1) % _accepted.Length;
                    }
                    WriteAck(pipe, AckOk, budget);
                }
                catch (Exception ex)
                {
                    if (!_running) return;
                    if (pipe == null)
                    {
                        retryCount++;
                        unavailable = true;
                        retryDelayMs = Math.Min(ListenerRetryDelayMaxMs,
                            Math.Max(ListenerRetryDelayMs, retryDelayMs * 2));
                        SingleInstanceListenerStatus failed = UpdateFailedStatus(ex, retryCount);
                        RaiseListenerStatus(failed);
                        if (retryCount == 1)
                        {
                            new LogService().WriteLog($"单实例接收管道发布失败，正在重试：{ex.GetType().Name} (0x{ex.HResult:X8})",
                                LogService.ErrorLevel.Warning);
                        }

                    }
                    // 保留异常重试间隔，避免持续错误时空转；已耗尽单段进度预算时直接重建。
                    if (!(ex is TimeoutException)) Thread.Sleep(retryDelayMs);
                }
                finally
                {
                    lock (_lifecycleLock)
                    {
                        // 只清「确实是自己」的那一条：Dispose 可能已经把 _currentPipe 关掉，
                        // 而下一轮尚未发布新管道，此时别把 null 之外的别人写回去。
                        _replyInProgress = false;
                        if (ReferenceEquals(_currentPipe, pipe)) _currentPipe = null;
                    }
                    try { if (pipe != null) pipe.Dispose(); } catch { /* 有意忽略：管道可能已被 Dispose 关闭 */ }
                }
            }
        }

        #endregion
        #region 释放与监听线程收尾
        /// <summary>
        /// 停止监听；确认监听线程已退出或从未启动后，尝试释放互斥量。
        ///
        /// **必须主动打断 WaitForConnection。** 三种做法里只有「关掉管道」是可靠的：
        ///   · 设 `_running = false`：阻塞中的 WaitForConnection 不会醒，线程留在原地；
        ///   · `CancellationToken`：NamedPipeServerStream 的同步 WaitForConnection 不接受令牌；
        ///   · 关掉当前管道实例：尝试打断等待；是否退出仍需另行确认。
        /// 关闭顺序也重要 —— 先关管道让线程退出，再释放互斥量。反过来的话，
        /// 新实例可能在旧监听线程还没退出时抢到互斥量，两边同时监听同名管道。
        /// </summary>
        public void Dispose()
        {
            NamedPipeServerStream pipe;
            SingleInstanceListenerStatus stoppingStatus;

            // **停止标志与管道落空必须原子。**
            //
            // 早先是两句裸写：`_running = false;` 然后 `pipe = _currentPipe;`。
            // 中间那个空档就是 BUG-04：监听线程此时正好通过 while 检查，
            // 随后发布一个 Dispose 看不见的新管道，永久阻塞在 WaitForConnection。
            //
            // 现在两句都在 `_lifecycleLock` 内，而监听线程发布管道也取同一把锁并复查
            // `_running` —— 置停可以早于发布检查，此后监听线程不得再发布新管道。
            lock (_lifecycleLock)
            {
                _disposed = true;
                _running = false;
                _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Stopping, null, 0, false);
                stoppingStatus = _listenerStatus;

                // 无业务提交时立即中断连接。已在提交时先等第一次 Join，超时才强制断开。
                pipe = _replyInProgress ? null : _currentPipe;
                if (!_replyInProgress) _currentPipe = null;
            }

            RaiseListenerStatus(stoppingStatus);

            if (pipe != null)
            {
                try { pipe.Dispose(); } catch { /* 有意忽略：线程可能刚好自己退出，管道已被释放 */ }
            }

            // 关闭管道后再 Join，确认监听线程是否退出。
            // 仍然保留超时兜底 —— 万一遇到无法打断的情形，不能让关闭流程卡死。
            bool exited = JoinListener(ListenerJoinTimeoutMs);
            if (!exited)
            {
                // 首次等待未确认退出；防御性复查当前管道，
                // 若仍有引用则尝试关闭，然后再等一次。
                InterruptCurrentPipe();
                exited = JoinListener(SecondJoinTimeoutMs);
            }

            // **监听线程确实退出了才释放互斥量。**
            // 早先 Join 超时后照样释放 —— 旧线程仍在占管道名，新实例随即抢到互斥量，
            // 两个实例同时监听，交接必然错乱。现在超时就根本不释放：本进程没有可用的
            // 单实例权，让它安静退出，比制造「两个实例都以为自己唯一」的假象安全。
            if (!exited) return;

            lock (_lifecycleLock)
            {
                // Join 后监听线程不再登记新任务。若排空线程仍持有旧管道，保留互斥量；
                // 其结束后可由原所有者线程再次 Dispose 收尾。
                if (_drainTask != null && !_drainTask.IsCompleted) return;
                _drainTask = null;
            }

            try
            {
                if (_mutex != null)
                {
                    _mutex.ReleaseMutex();
                    _mutex.Dispose();
                    _mutex = null;
                }
            }
            catch (Exception)
            {
                // 忽略释放或处置互斥量时的异常。
            }

            SingleInstanceListenerStatus stoppedStatus;
            lock (_lifecycleLock)
            {
                _listenerStatus = MakeListenerStatusLocked(SingleInstanceListenerState.Stopped, null, 0, false);
                stoppedStatus = _listenerStatus;
            }
            RaiseListenerStatus(stoppedStatus);
        }

        /// <summary>等待监听线程退出；没有线程（从未启动）视为已退出。</summary>
        /// <param name="timeoutMs">等待上限。</param>
        /// <returns>线程已退出返回 true。</returns>
        private bool JoinListener(int timeoutMs)
        {
            Thread listener = _listener;
            if (listener == null) return true;

            try
            {
                return listener.Join(timeoutMs);
            }
            catch
            {
                // Join 异常不能证明监听线程已退出。
                return !listener.IsAlive;
            }
        }

        /// <summary>首次未确认监听线程退出时复查并尝试关闭仍登记的管道。</summary>
        private void InterruptCurrentPipe()
        {
            NamedPipeServerStream pipe;
            lock (_lifecycleLock)
            {
                pipe = _currentPipe;
                _currentPipe = null;
            }

            if (pipe != null)
            {
                try { pipe.Dispose(); } catch { /* 有意忽略：可能已被线程自己释放 */ }
            }
        }
        #endregion
    }
}
