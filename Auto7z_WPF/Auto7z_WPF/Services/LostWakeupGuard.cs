using System;
using System.Windows.Threading;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 「等后台任务做完、但界面不能卡死」这一等待形态的统一实现。
    ///
    /// ## 它守的是哪一种故障
    ///
    /// 程序里等一个后台线程时用的是 <see cref="DispatcherFrame"/> + <see cref="Dispatcher.PushFrame"/>：
    /// 调用栈停在这里，消息循环继续转，界面照常响应。
    /// 退出这个等待的唯一正常途径，是后台线程结束时**主动**把 <c>frame.Continue</c> 置 false。
    ///
    /// 于是有一个必须兜住的失效形态：**那个置位动作丢了**。
    /// 线程已经结束，而没有任何人唤醒 UI 线程 —— <see cref="Dispatcher.PushFrame"/>
    /// 永远不会返回，进程挂在那里，界面对点击还有反应（消息循环还活着），
    /// 但任务永远显示"进行中"。用户看到的是"卡在 99% 不动了"。
    ///
    /// 兜底办法是轮询：每隔 <see cref="PollSeconds"/> 秒检查一次"worker 是否已经结束"。
    /// 结束了就替它补上那次唤醒。这是一个**纯防御性**的动作 ——
    /// 正常路径上它一次都不会触发。
    ///
    /// ## 它绝不能做的事
    ///
    /// 把「任务跑了太久」当成故障。
    ///
    /// 历史缺陷就出在这里：早先那版是一个从任务开始计时的 10 分钟一次性定时器，
    /// 到点无条件放开 frame。它把"兜底"实现成了"超时就放弃"，而放弃的动作并不只是
    /// 退出等待：
    ///
    ///   1. 等待返回后调用方立刻关掉进度窗口，而 worker 是非后台线程、**仍在压缩** ——
    ///      进程于是在任务中途结束；
    ///   2. ViewModel 的 finally 里 <c>MarkTaskFinished</c> 把状态写成 done、删掉锁与所有权标记；
    ///   3. 而产物目录里此刻只有分卷残片 ——「done + 无锁」在恢复侧等于「无残留」；
    ///   4. 用户看到的是：进度窗口莫名消失、分卷不完整、程序自己退了。
    ///
    /// 10 分钟对一个小文件绰绰有余，对「大文件 + 极慢档」根本不够：
    /// mx=9 / mmt=1 的实测吞吐约 2.5 MB/s，100 GB 要 11 小时以上。
    ///
    /// **所以判断依据只能是「worker 是否还活着」，不能是「过了多久」。**
    /// 任务跑多久都是它的正常耗时，只有"worker 已经结束、而等待还没被唤醒"
    /// 才是本类要处理的那种故障。
    ///
    /// ## 与外部看门狗的分工
    ///
    /// 本类只在**本进程还活着**时有效：它靠 <see cref="DispatcherTimer"/>，
    /// 而定时器随进程一起消失。进程被强杀（任务管理器结束进程 / <c>taskkill /F</c>）时，
    /// 这里的任何代码都跑不到 —— 那种情形由独立的 <c>Auto7zWatchdog.exe</c> 负责
    /// （见 <see cref="WatchdogLauncher"/>）。
    ///
    /// 两者的边界因此很干净：
    ///   · 进程活着，但唤醒信号丢了  → 本类（进程内兜底）
    ///   · 进程本身死了              → 看门狗（进程外兜底）
    /// 没有重叠，也不会互相争抢同一个动作。
    /// </summary>
    public sealed class LostWakeupGuard : IDisposable
    {
        /// <summary>
        /// 轮询间隔（秒）。它不表示「任务超时」，只表示多久检查一次 worker 是否已结束。
        ///
        /// 取 1 秒：足够快地发现丢掉的唤醒信号，又不会在几十小时的大任务上产生可观开销。
        /// 每个 tick 只读一个布尔量，代价可以忽略。
        /// </summary>
        private const int PollSeconds = 1;

        /// <summary>等待方要把它交给 worker 的那个 frame：worker 结束时置它的 Continue。</summary>
        private readonly DispatcherFrame _frame;

        private readonly Func<bool> _isWorkerAlive;

        private readonly DispatcherTimer _timer;

        private bool _running;

        /// <summary>
        /// 创建一个等待守卫。
        /// </summary>
        /// <param name="isWorkerAlive">
        /// 询问「后台任务是否仍在运行」。**只有它返回 false，守卫才会放开等待。**
        /// 传进来的必须是一个便宜的探测（例如 <c>Thread.IsAlive</c>），因为它每秒被问一次。
        /// </param>
        public LostWakeupGuard(Func<bool> isWorkerAlive)
        {
            _isWorkerAlive = isWorkerAlive;

            // frame 必须在这里建出来、由调用方在**启动 worker 之前**拿到：
            // worker 收尾时要置同一个 frame 的 Continue；如果先启动再建，
            // worker 可能在拿到 frame 前就结束，丢失唤醒。
            // 先建好并交给 worker，则即使在 PushFrame 前置 false 也能结束等待。
            _frame = new DispatcherFrame();

            // Send 优先级：轮询要比普通界面工作优先跑，避免界面忙时它被饿掉。
            _timer = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromSeconds(PollSeconds)
            };
            _timer.Tick += OnTick;
        }

        /// <summary>等待方交给 worker 的 frame，worker 结束时把它的 <c>Continue</c> 置 false。</summary>
        public DispatcherFrame Frame
        {
            get { return _frame; }
        }

        /// <summary>
        /// 等待 frame 退出（通常由 worker 收尾时唤醒，或由守卫补醒），不等同于 Join。
        ///
        /// 调用方必须已经启动了 worker，否则第一次 tick 就会看到"worker 已结束"
        /// 而立刻放开 —— 那等于没有等待。
        /// </summary>
        public void Wait()
        {
            if (_running) return;
            _running = true;

            _timer.Start();
            try
            {
                Dispatcher.PushFrame(_frame);
            }
            finally
            {
                // 无论 PushFrame 是正常返回还是抛异常退出，都要停掉定时器：
                // 留着它继续 tick 会在后面每一个 tick 里继续检查 worker，
                // 而那时调用方的栈早就走掉了，意义全无，只是白占一个定时器槽。
                _timer.Stop();
                _running = false;
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            // **worker 还活着就什么也不做。**
            //
            // 这一句是本类的全部要害：任务跑 1 分钟还是 11 小时都与它无关，
            // 它只关心"该不该唤醒"，不关心"该不该继续"。删掉这一句，
            // 本类就退回成那个会毁掉大文件任务的一次性超时器。
            if (_isWorkerAlive()) return;

            // worker 已经结束却还没人唤醒 UI 线程：这才是需要兜底的那种故障。
            _timer.Stop();
            _frame.Continue = false;
        }

        /// <summary>停掉轮询并移除 Tick 处理器；可重复处置，处置后不要再用 <see cref="Wait"/> 等待补醒。</summary>
        public void Dispose()
        {
            try
            {
                _timer.Stop();
                _timer.Tick -= OnTick;
            }
            catch
            {
                // Dispatcher 已经关闭（进程正在退出）：定时器随之消失，无需处理。
            }

            _running = false;
        }
    }
}
