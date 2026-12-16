using System;
using System.Threading;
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
            progress.Show();

            // **在 worker 启动之前就把「准备中…」写进窗口。**
            //
            // 窗口的 XAML 默认文案已经是 ProcessWaiting，所以这里看起来像是重复设置；
            // 但那条默认值只在 XAML 加载成功、且资源字典里有这个键时才生效。
            // 更重要的是：它只是**初始值**，一旦有进度事件进来就会被覆盖，
            // 而进度事件之间可能有几十秒的空档（扫体积、建目录、提取组件）。
            // 显式写一次，把「窗口一出现就有话说」变成代码保证而不是 XAML 的副作用。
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
            var outcome = new WorkerOutcome();

            using (var guard = new LostWakeupGuard(() => body != null && body.IsAlive))
            {
                DispatcherFrame frame = guard.Frame;

                body = new Thread(() => RunWorker(mode, progress, frame, outcome))
                {
                    // 非后台线程：任务跑完之前不能让进程提前退出，否则进度窗口会先消失。
                    IsBackground = false
                };
                body.Start();

                var cancelTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(150)
                };
                cancelTimer.Tick += (s, e) =>
                {
                    if (!progress.Cancelled) return;
                    cancelTimer.Stop();
                    _viewModel.CancelCurrentTask();
                };
                cancelTimer.Start();

                progress.Closing += (s, e) =>
                {
                    if (progress.AllowClose) return;
                    // 任务还没结束就点关闭时不能直接关窗，先转成取消请求，
                    // 等后台线程真正收尾后再由 AllowClose 放行。
                    e.Cancel = true;
                    progress.RequestCancel();
                };

                try
                {
                    // 一直等到 worker 真正结束。**这里没有超时**：
                    // 任务跑 11 小时是它的正常耗时，不是故障。
                    // 唯一的放开途径是 worker 自己在结束时置 Continue，
                    // 以及守卫在「worker 已结束而唤醒信号丢了」时补上的那一次。
                    guard.Wait();
                }
                finally
                {
                    cancelTimer.Stop();
                }
            }

            progress.AllowClose = true;
            progress.Close();

            if (outcome.Failure != null)
            {
                Failed = true;
                new LogService().WriteLog(
                    EnumText.GetErrorText("Log_TaskException", "任务执行异常：{0}", outcome.Failure.Message),
                    LogService.ErrorLevel.Error);
            }
        }
        #endregion

        #region 后台任务体
        /// <summary>后台任务的产出。异常在这里交接给 UI 线程，而不是靠闭包写外部变量。</summary>
        private sealed class WorkerOutcome
        {
            /// <summary>任务抛出的异常；正常结束为 null。</summary>
            public Exception Failure;
        }

        /// <summary>
        /// 后台任务的全部内容。
        ///
        /// 抽成独立方法是为了让 <see cref="Run"/> 保持成
        /// 「建窗口 → 起线程 → 等 → 收尾」这一条直线，读的人不必在闭包里翻找。
        /// </summary>
        private void RunWorker(string mode, ProcessWindow progress, DispatcherFrame frame, WorkerOutcome outcome)
        {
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
                outcome.Failure = ex;
            }
            finally
            {
                // 让 PushFrame 退出是**无条件**的：这一句放在 if (app != null) 里，
                // 一旦 Application.Current 在任务收尾时已经变成 null（进程退出中），
                // 就再也没有人唤醒 UI 线程，而 worker 又是非后台线程，整个进程挂死。
                // 唤醒动作对 Dispatcher 而言是幂等的，重复置 false 没有副作用。
                WakeWait(frame);
            }
        }

        /// <summary>
        /// 补上那次唤醒。
        ///
        /// 投递失败时会直接置位 —— 这条路径本该走不到，而 <see cref="LostWakeupGuard"/>
        /// 的轮询是它的兜底。**不留日志**：这里写日志同样要取写入闸，
        /// 而此刻进程可能正在退出，写出去也是丢弃。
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
                // 有意忽略：连置位都失败说明协作者已经销毁，只能交给守卫的轮询。
            }
        }
        #endregion
    }
}
