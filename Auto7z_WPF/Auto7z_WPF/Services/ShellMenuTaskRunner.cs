using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Auto7z_WPF.Models;

namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 右键菜单触发的任务执行器，只显示进度窗口，绝不会拉起主窗口。
    /// </summary>
    public class ShellMenuTaskRunner
    {
        private readonly Auto7zViewModel _viewModel;
        public bool Failed { get; private set; }

        public ShellMenuTaskRunner(Auto7zViewModel viewModel)
        {
            _viewModel = viewModel;
        }

        #region 任务调度
        /// <summary>
        /// 在后台线程执行任务，同时用进度窗口占住前台。
        /// </summary>
        /// <param name="paths">待处理的路径。</param>
        /// <param name="mode">命令行开关，决定压缩、解压还是自动分派。</param>
        public void Run(string[] paths, string mode)
        {
            if (paths == null || paths.Length == 0) return;

            _viewModel.SetPendingFiles(paths);
            _viewModel.CurrentRunMode = RunMode.ShellMenu;
            if (!_viewModel.HasPendingFiles) return;

            // 从菜单点进来期望「点了就走」，只开进度窗口；完整主窗口会连带加载目录树等初始状态，既慢又突兀。
            var progress = new ProcessWindow();
            // Show 之前就接收本轮取消；BeginTask 链接令牌时也会接住先到的信号。
            using (var cancellation = new CancellationTokenSource())
            {
                _viewModel.ShellCancellation = cancellation.Token;
                progress.CancelRequested += cancellation.Cancel;
                try
                {
                    RunWithProgress(mode, progress);
                }
                finally
                {
                    progress.CancelRequested -= cancellation.Cancel;
                    _viewModel.ShellCancellation = CancellationToken.None;
                }
            }
        }

        private void RunWithProgress(string mode, ProcessWindow progress)
        {
            void OnProgressClosing(object sender, CancelEventArgs e)
            {
                e.Cancel = true;
                progress.RequestCancel();
            }

            progress.Closing += OnProgressClosing;
            progress.Show();

            // **在 worker 启动之前就把「准备中…」写进窗口。**
            //
            // 窗口的 XAML 绑定 Status，默认文案由进度窗口的 ViewModel 取 ProcessWaiting；
            // 资源缺失时该默认值可能为空。
            // 更重要的是：它只是**初始值**，一旦有进度事件进来就会被覆盖，
            // 而进度事件之间可能有几十秒的空档（扫体积、建目录、提取组件）。
            // 这里显式写入准备阶段的文案，不依赖 Status 的默认值。
            progress.SetStatus(_viewModel.GetStageText(ProgressStage.Preparing));
            progress.SetProgress(0);

            // **守卫必须在 worker 之前建。**
            //
            // 它内部持有那个 DispatcherFrame，而 worker 结束时要把 Continue 置到同一个
            // frame 上。先建 frame、再启动 worker —— 顺序反了就会出现一个窗口：
            // worker 已经结束、Continue 却还没有 frame 可置。等待能不能醒来就变成时序问题。
            //
            // 等待语义本身由 LostWakeupGuard 负责（含那条「worker 还活着就不许动」的硬约束）；
            // 这里只提供"worker 是否还在跑"这个事实。
            // `body` 在守卫建立之后才被赋值，所以 lambda 里要防它还是 null 的那一瞬。
            Thread body = null;
            var outcome = new TaskCompletionSource<Exception>();

            using (var guard = new LostWakeupGuard(() => body != null && body.IsAlive))
            {
                DispatcherFrame frame = guard.Frame;

                body = new Thread(() => RunWorker(mode, progress, frame, outcome))
                {
                    // 非后台线程：任务跑完之前不能让进程提前退出，否则进度窗口会先消失。
                    IsBackground = false
                };
                body.Start();

                // 等待 frame 退出，不是 Join worker。**这里没有任务超时**：
                // 任务跑 11 小时是它的正常耗时，不是故障。
                // 通常由 worker 在收尾时请求将 Continue 置为 false，
                // 若唤醒信号丢失，则由守卫在发现 worker 已结束时补醒。
                guard.Wait();
            }

            // Dispatcher 退出也可能结束等待。只有收到本次任务结果，才能撤下关窗保护。
            if (!outcome.Task.IsCompleted)
            {
                Failed = true;
                return;
            }

            progress.Closing -= OnProgressClosing;
            progress.Close();

            Exception failure = outcome.Task.Result;
            if (failure != null)
            {
                Failed = true;
                new LogService().WriteLog(
                    EnumText.GetErrorText("Log_TaskException", "任务执行异常：{0}", failure.Message),
                    LogService.ErrorLevel.Error);
            }
        }
        #endregion

        #region 后台任务体
        /// <summary>
        /// 后台任务的全部内容。
        ///
        /// 抽成独立方法是为了让 <see cref="Run"/> 保持成
        /// 「建窗口 → 起线程 → 等 → 收尾」这一条直线，读的人不必在闭包里翻找。
        /// </summary>
        private void RunWorker(string mode, ProcessWindow progress, DispatcherFrame frame, TaskCompletionSource<Exception> outcome)
        {
            Exception failure = null;
            try
            {
                Action<ProgressInfo> report = info =>
                {
                    if (info == null) return;
                    var app = Application.Current;
                    if (app == null) return;
                    // 进度回调来自后台线程，控件只能在 UI 线程上动，统一转投到 Dispatcher。
                    app.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // 7-Zip 的进度是流式吐出来的，百分比与阶段文字一起刷新才看得出还在动；
                        // 只写日志不刷界面，用户会以为程序卡死了。
                        progress.SetStatus(_viewModel.GetProgressDisplayText(info.Stage, info.Percent));
                        progress.SetProgress(info.Percent);
                        // 失败时把进度条清回去，免得停在半截看起来像卡在中途。
                        if (info.Stage == ProgressStage.Failed) progress.SetProgress(0);
                    }));
                };

                ShellCommandService.RunByMode(_viewModel, mode, report);
            }
            catch (Exception ex)
            {
                // 先存下来，等进度窗口关掉之后再写日志：
                // 在窗口生命周期里抛出去会把 PushFrame 的等待一起打断。
                failure = ex;
            }
            finally
            {
                // 先交接实际结果，再通知等待方；正常返回时没有异常。
                outcome.SetResult(failure);
                // finally 中始终尝试唤醒：有 Application 时先投递到 Dispatcher，
                // 没有 Application 或投递抛异常时直接尝试置位。
                // 若仍漏掉唤醒，守卫可在 worker 退出后通过 UI 定时器补醒。
                // 唤醒动作对 Dispatcher 而言是幂等的，重复置 false 没有副作用。
                WakeWait(frame);
            }
        }

        /// <summary>
        /// 补上那次唤醒。
        ///
        /// 无 Application 或投递抛异常时尝试直接置位，<see cref="LostWakeupGuard"/>
        /// 的轮询是它的兜底。**不留日志**：这里写日志同样要取写入闸，
        /// 此刻进程可能正在退出，不能保证日志落盘。
        /// </summary>
        private static void WakeWait(DispatcherFrame frame)
        {
            try
            {
                var app = Application.Current;
                if (app != null)
                {
                    app.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false));
                    return;
                }
            }
            catch
            {
                // Dispatcher 已关闭时没法再投递，落到下面的本地置位。
            }

            try
            {
                // 拿不到 Application 时直接在本地置位：PushFrame 的循环条件读的就是这个字段。
                frame.Continue = false;
            }
            catch
            {
                // 有意忽略：直接置位失败时仍有守卫的轮询兜底。
            }
        }
        #endregion
    }
}
