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
        /// <summary>
        /// 兜底定时器的轮询间隔（秒）。它不表示「任务超时」，只表示多久检查一次
        /// 「worker 是否已经结束」。取 1 秒：足够快地发现丢掉的唤醒信号，
        /// 又不会在几十小时的大任务上产生可观开销。
        /// </summary>
        private const int SafetyPollSeconds = 1;

        private readonly Auto7zViewModel _viewModel;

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

            // 从菜单点进来期望「点了就走」，只开进度窗口；完整主窗口会连带加载目录树等初始状态，既慢又突兀。
            var progress = new ProcessWindow();
            progress.Show();

            Exception failure = null;

            var frame = new DispatcherFrame();

            var worker = new Thread(() =>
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

                    RunTask(mode, report);
                }
                catch (Exception ex)
                {
                    // 先存下来，等进度窗口关掉之后再写日志：
                    // 在窗口生命周期里抛出去会把 PushFrame 的等待一起打断。
                    failure = ex;
                }
                finally
                {
                    // 让 PushFrame 退出是**无条件**的：这一句放在 if (app != null) 里，
                    // 一旦 Application.Current 在任务收尾时已经变成 null（进程退出中），
                    // 就再也没有人唤醒 UI 线程，而 worker 又是非后台线程，整个进程挂死。
                    // 唤醒动作对 Dispatcher 而言是幂等的，重复置 false 没有副作用。
                    try
                    {
                        var app = Application.Current;
                        if (app != null)
                        {
                            app.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false));
                        }
                        else
                        {
                            // 拿不到 Application 时直接在本地置位：PushFrame 的循环条件读的就是这个字段。
                            frame.Continue = false;
                        }
                    }
                    catch
                    {
                        // 有意忽略：Dispatcher 已关闭时没法再投递，但此刻进程正在退出，
                        // 阻塞等待已经没有意义，置位后让外层尽快走到收尾。
                        frame.Continue = false;
                    }
                }
            });

            // 非后台线程：任务跑完之前不能让进程提前退出，否则进度窗口会先消失。
            worker.IsBackground = false;
            worker.Start();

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
                // 等后台线程真正收尾后再由下面的 AllowClose 放行。
                e.Cancel = true;
                progress.RequestCancel();
            };

            // 超时兜底：只防「唤醒信号丢失导致 UI 线程永久卡在 PushFrame」，
            // **绝不能抢在任务前面把流程结束掉**。
            //
            // 早先这里是一个从任务开始就启动的 10 分钟一次性定时器，到点无条件
            // `frame.Continue = false`。它把「兜底」实现成了「超时就放弃」，
            // 而放弃的动作并不只是退出 PushFrame：
            //
            //   1. PushFrame 返回后本方法立刻 `progress.Close()`，
            //      而 worker 是非后台线程、仍在压缩 —— 于是整个进程在任务中途结束；
            //   2. ViewModel.RunTaskAndWait 的 finally 中 MarkTaskFinished() 把
            //      JobState 写成 done、删掉 job.lock 与 .auto7z-owner 标记；
            //   3. 压缩中途的产物目录里此时只有分卷残片（.7z/NNN 与 0 字节的 .7z），
            //      而「done + 无锁」在恢复侧等于「无残留」，不会被清理；
            //   4. 用户看到的是：进度窗口莫名消失、目录里的分卷不完整、程序自己退了。
            //
            // 10 分钟对一个小文件绰绰有余，对「大文件 + 极慢档」根本不够：
            // 实测 mx=9 / mmt=1 的吞吐约 2.5 MB/s，一个 100 GB 的输入要 11 小时以上。
            // 所以**只要任务还活着，这个定时器就不能动 frame**。
            //
            // 现在的语义：
            //   · 每个 tick 先看 worker 是否还活着；
            //   · 还活着 → 什么也不做（任务多久都行，这是它的正常耗时）；
            //   · 已退出但 PushFrame 还没被唤醒 → 说明唤醒信号丢了，这才结束等待。
            // 判断「任务是否还在跑」只看线程存活，不看耗时 ——
            // 只有 worker 结束之后 PushFrame 仍挂着，才可能是「唤醒信号投递失败」。
            var safety = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromSeconds(SafetyPollSeconds)
            };
            safety.Tick += (s, e) =>
            {
                if (worker.IsAlive) return;

                // worker 已经结束却还没人唤醒 UI 线程：这才是需要兜底的那种故障。
                // 先尝试补发一次唤醒（正常情况下这里不会发生），再兜底结束等待。
                safety.Stop();
                frame.Continue = false;
            };
            safety.Start();

            Dispatcher.PushFrame(frame);

            safety.Stop();
            cancelTimer.Stop();

            progress.AllowClose = true;
            progress.Close();

            if (failure != null)
            {
                new LogService().WriteLog(
                    EnumText.GetErrorText("Log_TaskException", "任务执行异常：{0}", failure.Message),
                    LogService.ErrorLevel.Error);
            }
        }
        #endregion

        #region 模式分派
        private void RunTask(string mode, Action<ProgressInfo> report)
        {
            // 与 ConsoleTaskRunner 共用同一份「开关 → 任务」映射（见 ShellCommandService.RunByMode）。
            // 早先两边各写一份 switch，将来加模式开关时漏改一处就会出现
            // 「命令行能用、右键菜单不认」这类只在特定入口复现的问题。
            ShellCommandService.RunByMode(_viewModel, mode, report);
        }
        #endregion
    }
}
