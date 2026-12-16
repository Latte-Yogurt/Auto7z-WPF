using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 单实例控制：第一个进程占住互斥量与命名管道，后来的进程把路径转交给它。
    /// </summary>
    public class SingleInstanceService
    {
        #region 通道命名
        // 两个可执行体共用同一互斥名与管道名：它们读写同一份配置、处理同一批任务，
        // 只要有一个已经在跑，另一个就该把路径交出去而不是另起一份。
        private const string MutexName = "Local\\Auto7z_WPF_SingleInstance";

        private const string PipeName = "Auto7z_WPF_InstancePipe";

        private const char PathSeparator = '\n';

        // 接收确认协议（P2-03）。两段固定短串：接收方按字节回写，发送方只认 AckOk。
        private const string AckOk = "AUTO7Z_ACK_OK";
        private const string AckFail = "AUTO7Z_ACK_FAIL";

        /// <summary>等 ACK 的上限（毫秒）。接收方要解析共享内存并排队，正常是毫秒级。</summary>
        private const int AckTimeoutMs = 5000;

        /// <summary>
        /// 请求载荷的字节上限。
        ///
        /// 外壳扩展传的是路径串：200 条长路径约 40KB，取 8MB 有极大余量。
        /// 上限存在是为了挡住「长度字段被读成天文数字 → 申请巨量内存」。
        /// </summary>
        private const int MaxPayloadBytes = 8 * 1024 * 1024;

        private Mutex _mutex;
        private volatile Thread _listener;
        private volatile bool _running;

        /// <summary>
        /// 监听线程的**生命周期锁**。管道创建、当前管道发布、停止标志、当前管道关闭
        /// 这四件事全部在这把锁里完成 —— 缺了它就会出现 BUG-04 的窗口：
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

        /// <summary>
        /// 监听线程当前阻塞在其上的服务端管道。`Dispose()` 靠关闭它来打断
        /// `WaitForConnection()` —— 设 `_running = false` 唤不醒一个阻塞调用。
        /// **只在 `_lifecycleLock` 内读写。**
        /// </summary>
        private NamedPipeServerStream _currentPipe;

        /// <summary>
        /// Dispose 里等待监听线程退出的上限。
        ///
        /// 正常路径上，关掉 `_currentPipe` 之后线程会在几毫秒内退出；
        /// 这个超时只是兜底，防止无法打断的极端情形把关闭流程卡死。
        /// 早先这里是 1000ms 且**没有**主动打断，等 1 秒纯属白等。
        /// </summary>
        private const int ListenerJoinTimeoutMs = 2000;

        /// <summary>
        /// 第一次 Join 超时后的第二次机会。
        ///
        /// 走到这里说明监听线程在「通过检查」与「发布管道」之间被卡住了 ——
        /// 生命周期锁下这条路已经走不通（发布前必然复查停止标志），
        /// 但真出现时不能直接放行：线程还活着就释放互斥量，
        /// 等于让新实例和一个还在占着管道名的旧线程并存。
        /// 再关一次当前管道、再等一次，然后才放手。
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

        // 一次性把「模式 + 换行分隔的路径」写出去。头部放模式标记，其后是路径；
        // 新接收方认得标记，老接收方（没有标记）按「未指定模式」处理。
        private static string BuildPayload(string[] paths, string mode)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(mode))
            {
                sb.Append(ModeMarker).Append(mode).Append(PathSeparator);
            }

            sb.Append(string.Join(PathSeparator.ToString(), paths));
            return sb.ToString();
        }

        /// <summary>把路径发给已在运行的实例，**对方确认已接收**才返回 true。</summary>
        /// <param name="paths">要处理的路径。</param>
        /// <param name="mode">模式开关（-a / -z / -uz），null 表示沿用对方当前模式。</param>
        public static bool SendToRunningInstance(string[] paths, string mode = null)
        {
            if (paths == null || paths.Length == 0) return false;

            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    // 对方可能刚抢到互斥量、还没把监听建好，所以留 5 秒而不是立刻放弃。
                    pipe.Connect(5000);

                    // 路径里可能带空格、引号与中文，用换行分隔整体写出，
                    // 既不拼命令行也不受参数个数限制。
                    byte[] data = Encoding.UTF8.GetBytes(BuildPayload(paths, mode));

                    // **写「4 字节长度 + 载荷」，不靠关写端来定界。**
                    //
                    // 服务端不再用 StreamReader.ReadToEnd()：那要等写端关闭才返回，
                    // 而与「等 ACK」叠加就会互等（服务端等 EOF、客户端等 ACK）。
                    // 长度前缀让服务端不必等 EOF 就能读满整条请求。
                    byte[] header = BitConverter.GetBytes(data.Length);
                    pipe.Write(header, 0, header.Length);
                    pipe.Write(data, 0, data.Length);
                    pipe.Flush();

                    return WaitForAck(pipe);
                }
            }
            catch (Exception)
            {
                // 连不上对方（它可能刚退出）：返回 false，让调用方自己处理。
                return false;
            }
        }

        /// <summary>
        /// 等接收方回写接收确认（P2-03）。
        ///
        /// **判据是「对方是否明确接收」，不是「能不能读到字节」。**
        ///   · 读到 ACK_OK   → 对方已把路径排进队列，返回 true；
        ///   · 读到 ACK_FAIL → 对方解析出 0 条路径，返回 false，让调用方自己处理；
        ///   · 超时 / 断连    → 返回 false。
        ///
        /// 超时这里**不能**当成成功：那正是 P2-03 要修的问题 ——
        /// 「写进管道」不等于「对方收下了」。若接收方在读到数据后、执行回调前崩溃，
        /// 发送方却当成功并退出，用户拖进来的文件就凭空消失了。
        /// 超时取 5 秒：接收方要解析共享内存并排队，正常是毫秒级；
        /// 5 秒足够覆盖它正忙的情形，又不会让用户明显等待。
        /// </summary>
        /// <param name="pipe">已写入请求、等待应答的客户端管道。</param>
        /// <returns>对方明确接收返回 true。</returns>
        private static bool WaitForAck(NamedPipeClientStream pipe)
        {
            // **同步客户端管道不支持 ReadTimeout。**
            //
            // 直接写 `pipe.ReadTimeout = ...` 会抛 InvalidOperationException
            // （"此流上不支持超时"）—— NamedPipeClientStream 在非异步模式下
            // 根本没有超时机制。异常被 catch 吞掉后返回 false，
            // 表现为「交接一律失败、且只用几毫秒」，是最难查的一种。
            //
            // 正确做法：在**独立线程**上做阻塞读，主线程限时等结果。
            // 既有超时语义，又不必把管道改成异步模式。
            bool? result = null;
            var reader = new Thread(() =>
            {
                try
                {
                    byte[] buffer = new byte[32];
                    int read = pipe.Read(buffer, 0, buffer.Length);
                    if (read <= 0) { result = false; return; }

                    string reply = Encoding.UTF8.GetString(buffer, 0, read).Trim();
                    result = string.Equals(reply, AckOk, StringComparison.Ordinal);
                }
                catch
                {
                    // 管道断开 / 对方崩溃：按「未确认」处理。
                    result = false;
                }
            })
            {
                IsBackground = true,
                Name = "Auto7z 等接收确认"
            };
            reader.Start();

            // 预算内等到结论就用结论；超时仍没回来按「未确认」处理 ——
            // 那意味着接收方没能在预算内确认收下，发送方应当自己接住这批文件。
            if (!reader.Join(AckTimeoutMs)) return false;

            return result == true;
        }

        #endregion

        /// <summary>
        /// 从管道读一个 4 字节小端整数（请求载荷的长度前缀）。
        ///
        /// 读不满返回 -1：调用方据此判为坏请求并回 ACK_FAIL，
        /// 而不是当成 0 长度继续往下走。
        /// </summary>
        /// <param name="pipe">服务端管道。</param>
        /// <returns>载荷长度；读不全返回 -1。</returns>
        private static int ReadInt32(NamedPipeServerStream pipe)
        {
            byte[] buf = new byte[4];
            int offset = 0;
            while (offset < 4)
            {
                int n = pipe.Read(buf, offset, 4 - offset);
                if (n <= 0) return -1;
                offset += n;
            }
            return BitConverter.ToInt32(buf, 0);
        }

        /// <summary>
        /// 回写接收确认（P2-03）。
        ///
        /// 写失败不影响接收方继续处理任务 —— 那只是让发送方按「未确认」回退，
        /// 最坏情况是多处理一次；反过来因为 ACK 写失败就丢掉已接受的任务，才是真的丢文件。
        /// 所以这里吞掉异常。
        /// </summary>
        /// <param name="pipe">服务端管道。</param>
        /// <param name="reply">要回写的应答串。</param>
        private static void WriteAck(NamedPipeServerStream pipe, string reply)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(reply);
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();

                // **必须等应答真正离开本进程再返回。**
                //
                // 写完 ACK 后，ListenLoop 紧接着就会 continue → finally 里 Dispose 管道。
                // 若此时数据还躺在管道缓冲区里，连接一断客户端就只读到 0 字节，
                // 于是把一次成功的交接误判成「未接收」并回退自己又处理一遍
                // —— 正是 P2-03 要消除的重复处理。
                //
                // WaitForPipeDrain 阻塞到客户端把数据读走为止。
                pipe.WaitForPipeDrain();
            }
            catch
            {
                // 发送方可能已超时放弃：写不出去就算了，任务已经在接收方排好了。
            }
        }


        #region 互斥量与监听
        /// <summary>尝试成为唯一实例，抢到互斥量返回 true。</summary>
        public bool TryAcquire()
        {
            _mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                // 没抢到就必须把刚建出来的句柄放掉，否则本进程会握着一个不属于它的互斥量。
                _mutex.Dispose();
                _mutex = null;
                return false;
            }
            return true;
        }

        /// <summary>启动后台监听线程，收到一批路径与模式就回调。</summary>
        /// <param name="onFiles">收到时触发，第二参数为模式开关，可能为 null。</param>
        public void StartListener(Action<string[], string> onFiles)
        {
            if (onFiles == null) return;

            // 置位也必须走生命周期锁：否则「Dispose 在 StartListener 之前到达」会让
            // 监听线程带着一个已复位的标志启动，Dispose 等不到它，互斥量却已释放。
            lock (_lifecycleLock)
            {
                _running = true;
            }

            // 后台线程：主程序退出时不该被它拖住。
            var listener = new Thread(() => ListenLoop(onFiles))
            {
                IsBackground = true,
                Name = "Auto7z 单实例监听"
            };
            _listener = listener;
            listener.Start();
        }

        #endregion
        #region 命名管道监听循环
        private void ListenLoop(Action<string[], string> onFiles)
        {
            while (_running)
            {
                NamedPipeServerStream pipe = null;
                try
                {
#if DEBUG
                    // 确定性测试挂点：让测试把线程精确定位在「通过检查之后、创建管道之前」。
                    // 只有在那里调用 Dispose，才能区分「有生命周期锁」与「没有」。
                    TestHooks.InvokeBeforePipeCreate();
#endif
                    // 每轮都新建一个服务端管道：一个实例只服务一次连接，
                    // 复用同一个会让第二个客户端永远等不到接应。
                    //
                    // **InOut 而不是 In**：要给发送方回 ACK（P2-03）。
                    pipe = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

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

                    // 把当前管道登记下来，让 Dispose 能主动打断等待。
                    //
                    // **不能只靠 `_running` 标志。** `WaitForConnection()` 是阻塞调用，
                    // 设标志不会唤醒它；早先 `Dispose()` 只写 `_running = false` 再 `Join(1000)`，
                    // 1 秒后放弃 —— 线程仍挂在 WaitForConnection 上。
                    // 它是后台线程、不会阻止进程退出，但会在关闭期间继续占着管道名，
                    // 于是「关闭后立即重启」的新实例可能抢不到管道。
                    pipe.WaitForConnection();

                    // 唤醒后立刻复查：可能是 Dispose 关掉管道才让我们出来的。
                    if (!_running) return;

                    // **按「长度前缀」读，而不是 ReadToEnd。**
                    //
                    // ReadToEnd 要等写端关闭才返回，而发送方写完还要等 ACK ——
                    // 两边互等。长度前缀让这里不必等 EOF 就能读满整条请求。
                    pipe.ReadMode = PipeTransmissionMode.Byte;

                    int length = ReadInt32(pipe);
                    if (length <= 0 || length > MaxPayloadBytes)
                    {
                        // 长度非法：明确告诉发送方「没有接收」，让它回退自己处理。
                        WriteAck(pipe, AckFail);
                        continue;
                    }

                    byte[] buffer = new byte[length];
                    int offset = 0;
                    while (offset < length)
                    {
                        int n = pipe.Read(buffer, offset, length - offset);
                        if (n <= 0) break;
                        offset += n;
                    }

                    string text = offset == length ? Encoding.UTF8.GetString(buffer) : null;
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        WriteAck(pipe, AckFail);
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

                        // 头部可能带模式标记：认出来就取走，不当路径。
                        // 标记本身不含空格，按原样比较即可。
                        if (line.StartsWith(ModeMarker, StringComparison.OrdinalIgnoreCase))
                        {
                            string value = line.Substring(ModeMarker.Length).Trim();
                            if (value.Length > 0) mode = value;
                            continue;
                        }

                        paths.Add(line);
                    }

                    if (paths.Count > 0)
                    {
                        // **先执行回调，再回 ACK。**
                        //
                        // ACK 的语义是「这批路径我已经排进队列了」。
                        // 顺序反过来的话，一旦回调抛异常，发送方已经收到成功并退出，
                        // 这批文件就没人处理 —— 那正是 P2-03 要消除的失败模式。
                        onFiles(paths.ToArray(), mode);
                        WriteAck(pipe, AckOk);
                    }
                    else
                    {
                        // 解析出 0 个路径：不能报成功，否则这批文件没人处理。
                        WriteAck(pipe, AckFail);
        #endregion
        #region 命名管道监听循环（续）
                    }
                }
                catch (Exception)
                {
                    // 管道被占用或连接中途断掉都会走到这里，稍等再重建，免得在异常状态下空转把 CPU 打满。
                    // Dispose 关闭管道也会走到这里 —— 下面的 _running 复查会直接退出循环。
                    if (!_running) return;
                    try { Thread.Sleep(200); } catch { /* 有意忽略：重试间隔，线程中止无需处理 */ }
                }
                finally
                {
                    lock (_lifecycleLock)
                    {
                        // 只清「确实是自己」的那一条：Dispose 可能已经把 _currentPipe 关掉，
                        // 而下一轮尚未发布新管道，此时别把 null 之外的别人写回去。
                        if (ReferenceEquals(_currentPipe, pipe)) _currentPipe = null;
                    }
                    try { if (pipe != null) pipe.Dispose(); } catch { /* 有意忽略：管道可能已被 Dispose 关闭 */ }
                }
            }
        }

        #endregion
        #region 释放与监听线程收尾
        /// <summary>
        /// 停止监听并释放互斥量。
        ///
        /// **必须主动打断 WaitForConnection。** 三种做法里只有「关掉管道」是可靠的：
        ///   · 设 `_running = false`：阻塞中的 WaitForConnection 不会醒，线程留在原地；
        ///   · `CancellationToken`：NamedPipeServerStream 的同步 WaitForConnection 不接受令牌；
        ///   · 关掉当前管道实例：等待立刻以 ObjectDisposedException 返回，线程随即退出。
        /// 关闭顺序也重要 —— 先关管道让线程退出，再释放互斥量。反过来的话，
        /// 新实例可能在旧监听线程还没退出时抢到互斥量，两边同时监听同名管道。
        /// </summary>
        public void Dispose()
        {
            NamedPipeServerStream pipe;

            // **停止标志与管道落空必须原子。**
            //
            // 早先是两句裸写：`_running = false;` 然后 `pipe = _currentPipe;`。
            // 中间那个空档就是 BUG-04：监听线程此时正好通过 while 检查，
            // 随后发布一个 Dispose 看不见的新管道，永久阻塞在 WaitForConnection。
            //
            // 现在两句都在 `_lifecycleLock` 内，而监听线程发布管道也取同一把锁并复查
            // `_running` —— 于是两者只能一先一后，不存在「标志设了但管道还没发布」的交错。
            lock (_lifecycleLock)
            {
                _running = false;

                // 主动打断：关掉监听线程当前阻塞的那个管道。
                pipe = _currentPipe;
                _currentPipe = null;
            }

            if (pipe != null)
            {
                try { pipe.Dispose(); } catch { /* 有意忽略：线程可能刚好自己退出，管道已被释放 */ }
            }

            // 现在 Join 才有意义：线程会因为上面那次关闭而退出。
            // 仍然保留超时兜底 —— 万一遇到无法打断的情形，不能让关闭流程卡死。
            bool exited = JoinListener(ListenerJoinTimeoutMs);
            if (!exited)
            {
                // 兜底还没死：线程可能是在「取锁之前」被抢占的，等它拿到锁时会看到
                // `_running == false` 并自行关闭刚建的管道。再补一次打断 + 等待。
                InterruptCurrentPipe();
                exited = JoinListener(SecondJoinTimeoutMs);
            }

            // **监听线程确实退出了才释放互斥量。**
            // 早先 Join 超时后照样释放 —— 旧线程仍在占管道名，新实例随即抢到互斥量，
            // 两个实例同时监听，交接必然错乱。现在超时就根本不释放：本进程没有可用的
            // 单实例权，让它安静退出，比制造「两个实例都以为自己唯一」的假象安全。
            if (!exited) return;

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
                // 没拿到过互斥体时释放会失败，忽略
            }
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
                // 线程已退出或从未启动。
                return true;
            }
        }

        /// <summary>再关一次当前管道，用于 Join 超时后的兜底打断。</summary>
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
