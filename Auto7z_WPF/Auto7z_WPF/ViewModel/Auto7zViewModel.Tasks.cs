using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    public partial class Auto7zViewModel
    {
        // 同一任务可能先由 7-Zip 命令返回取消、再由批次外层捕获同一个令牌。
        // 取消反馈只允许落一次；每个新任务开始时复位。
        private bool _cancelFeedbackReported;
        private int _taskLastExitCode;
        private int _taskCommandCount;
        private bool _taskCancelled;

        // 仅在进度窗这一轮有效，由 ShellMenuTaskRunner 在启动 worker 前安装。
        internal CancellationToken ShellCancellation { private get; set; }

        #region 忙碌状态与待处理文件
        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    if (!value) TaskCompleted?.Invoke(this, EventArgs.Empty);
                }
            }
        }


        public ICommand ToggleModePanelCommand
            => _toggleModePanelCommand ?? (_toggleModePanelCommand = new RelayCommand<object>(_ => IsModePanelVisible = !IsModePanelVisible));

        public ICommand SelectOperationModeCommand { get; }
        public ICommand EggClickCommand { get; }
        public ICommand SaveConfigCommand { get; }

        public bool LastTaskFailed { get; private set; }
        // 与本批结束日志一致；TaskCompleted 处理器须在开始下一批前读取。
        internal bool LastTaskCancelled { get; private set; }

        public bool HasPendingFiles => _pendingBatch != null && !_pendingBatch.IsEmpty;

        /// <summary>
        /// 上一次 <see cref="SetPendingFiles"/> 丢弃了多少个输入路径（不存在、不可访问或按当前模式不接受）。
        ///
        /// 为什么要把它暴露出来：混合批里丢掉一部分输入时，剩余项仍可能成功产出归档。
        /// 若只按剩余项返回退出码 0，脚本与计划任务就无从察觉少处理了东西。
        /// 按 README 退出码契约「1 = 任务跑了但失败、被取消，或有文件被跳过」，
        /// 除了记录 Warning，还须让调用方能通过控制台提示和退出码识别跳过。
        /// </summary>
        public int LastRejectedInputCount { get; private set; }

        public void SetPendingFiles(IEnumerable<string> files)
        {
            SetPendingFilesForMode(files, CurrentOperationMode);
        }

        internal void SetPendingFilesForMode(IEnumerable<string> files, OperationMode mode)
        {
            LastRejectedInputCount = 0;

            if (files == null)
            {
                _pendingBatch = new PendingFileBatch(null);
                return;
            }

            var items = new List<PendingFile>();
            int rejected = 0;
            foreach (var path in files)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;

                PendingFile entry = ArchiveBatchPlan.Classify(path, mode);
                if (entry == null)
                {
                    rejected++;
                }
                else
                {
                    items.Add(entry);
                }
            }

            if (rejected > 0)
            {
                _logService.WriteLog(
                    EnumText.GetErrorText("Log_InputRejected", "{0} 个输入路径不存在或不可访问，已跳过", rejected),
                    LogService.ErrorLevel.Warning);
            }

            // 记住丢弃数，供调用方把它反映到控制台提示与退出码上。
            LastRejectedInputCount = rejected;

            _pendingBatch = new PendingFileBatch(items);
        }

        #endregion
        #region 等待式任务入口
        public void BeginCompressTask() => StartTaskInBackground(CompressionTask(), OperationMode.Zip);

        public void BeginExtractTask() => StartTaskInBackground(ExtractionTask(false), OperationMode.UnZip);

        public void RunTaskAndWait(Action<Action<ProgressInfo>> task)
        {
            RunTaskAndWait(task, null);
        }

        public void RunTaskAndWait(Action<Action<ProgressInfo>> task, Action<ProgressInfo> externalReport)
        {
            if (IsBusy) return;

            BeginTask();

            Action<ProgressInfo> report = info =>
            {
                UpdateProgress(info);
                externalReport?.Invoke(info);
            };

            try
            {
                ExecuteTask(task, report);
            }
            finally
            {
                EndTask();
            }
        }

        public void RunCompressAndWait()
        {
            RunCompressAndWait(null);
        }

        public void RunCompressAndWait(Action<ProgressInfo> externalReport)
        {
            RunTaskAndWait(CompressionTask(), externalReport);
        }

        public void RunExtractAndWait()
        {
            RunExtractAndWait(null);
        }

        public void RunExtractAndWait(Action<ProgressInfo> externalReport)
        {
            RunTaskAndWait(ExtractionTask(false), externalReport);
        }

        public void RunAutoDispatchAndWait(Action<ProgressInfo> externalReport)
        {
            RunTaskAndWait(ExtractionTask(true), externalReport);
        }

        public void BeginAutoDispatchTask() => StartTaskInBackground(ExtractionTask(true), OperationMode.Auto);

        // 在派发前捕获批次。分项处理不再暂时改写 ViewModel 上的待处理批次。
        private Action<Action<ProgressInfo>> CompressionTask()
        {
            var batch = _pendingBatch;
            return report => CompressFiles(batch, report);
        }

        private Action<Action<ProgressInfo>> ExtractionTask(bool automatic)
        {
            var batch = _pendingBatch;
            return report => RunBatch(ArchiveBatchPlan.Create(batch, automatic, CurrentToken), automatic, report);
        }

        #endregion
        #region 批次分派与警告输出
        private void RunBatch(ArchiveBatchPlan plan, bool automatic, Action<ProgressInfo> report)
        {
            var missing = plan.Missing;
            if (missing.Count > 0)
            {
                LastTaskFailed = true;
                string detail = EnumText.GetFormattedText("DetailWithPaths", "{0}: {1}",
                    EnumText.GetErrorText("Err_ArchiveNotFound", "压缩文件不存在"), string.Join("; ", missing));
                _logService.WriteLog(EnumText.GetErrorText("Log_ArchivesMissing",
                    "{0} 个归档不存在，已跳过：{1}", missing.Count, detail), LogService.ErrorLevel.Warning);
                ReportWarningText(detail);
            }

            if (plan.Archives.Count == 0 && plan.Others.Count == 0)
            {
                if (missing.Count > 0)
                {
                    FailWithError(TaskErrors.Mark(new FileNotFoundException(
                        EnumText.GetErrorText("Err_ArchiveNotFound", "压缩文件不存在"),
                        string.Join("; ", missing)), "Err_ArchiveNotFound"), report);
                }
                else
                {
                    CompleteWithoutWork(report);
                }
                return;
            }

            if (automatic && plan.Archives.Count > 0)
            {
                string message = plan.Others.Count == 0
                    ? EnumText.GetErrorText("Log_AutoExtractEach", "自动模式：逐个解压 {0} 个压缩包", plan.Archives.Count)
                    : EnumText.GetErrorText("Log_AutoMixed", "自动模式：混合输入，压缩包 {0} 个逐个解压，其余 {1} 个压缩",
                        plan.Archives.Count, plan.Others.Count);
                _logService.WriteLog(message, LogService.ErrorLevel.Info);
            }

            foreach (var archive in plan.Archives)
            {
                CurrentToken.ThrowIfCancellationRequested();
                _lastConsoleProgress = null;
                ExtractOne(report, archive);
            }
            if (plan.Others.Count == 0) return;
            CurrentToken.ThrowIfCancellationRequested();
            _lastConsoleProgress = null;
            CompressFiles(new PendingFileBatch(plan.Others), report);
        }

        private void ReportWarningText(string text) => ReportWarningText(text, text);

        private void ReportWarningText(string text, string logDetail)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            // 与「按件跳过」的警告共用同一条规则：命令行写控制台和警告日志，不弹窗。
            // ShowWarning 会推 DispatcherFrame 等用户点确定，命令行没有消息循环，弹了就挂死。
            if (CurrentRunMode == RunMode.Console)
            {
                WriteConsoleText(text, true);
                _logService.WriteLog(logDetail, LogService.ErrorLevel.Warning);
                return;
            }

            // **GUI 模式同样不能弹模态窗。**（D2-213）
            //
            // 跳过部分输入时只写日志与结果行，不在工作线程等待模态窗口。
            _logService.WriteLog(logDetail, LogService.ErrorLevel.Warning);
            SetResult(text, ResultSeverity.Warning);
        }

        #endregion

        #region 后台调度与排队

        private void CompressEach(IReadOnlyList<PendingFile> files, Action<ProgressInfo> report)
        {
            bool hadFailure = false;
            try
            {
                foreach (var file in files)
                {
                    CurrentToken.ThrowIfCancellationRequested();
                    LastTaskFailed = false;
                    _lastConsoleProgress = null;
                    StartCompress(new PendingFileBatch(new[] { file }), report);
                    hadFailure |= LastTaskFailed;
                }

                if (hadFailure && !IsResultFailed)
                {
                    string partialText = EnumText.GetResourceText("Result_CompressDone", "压缩完成");
                    SetResult(partialText, ResultSeverity.Warning);
                    ReportTaskResult(false, partialText, partial: true);
                }
            }
            finally
            {
                LastTaskFailed |= hadFailure;
            }
        }


        private void StartTaskInBackground(Action<Action<ProgressInfo>> task, OperationMode mode) => _ = RunTaskAsync(task, mode);

        // 阻塞入口已设置当前模式；主窗交接则只传本批模式，不改用户界面选择。
        private void BeginTask() => BeginTaskForMode(CurrentOperationMode);

        /// <summary>
        /// 任务开始前的统一初始化。**两条任务入口都必须先调它。**
        ///
        /// 为什么单独提出来：早先 RunTaskAndWait（命令行）与 RunTaskAsync（GUI）
        /// 各自写了一遍初始化，而两边的「要重置哪些字段」渐渐分叉了 ——
        /// RunTaskAsync 漏了 <c>_batchReportedPercent = 0</c>。
        ///
        /// 后果是真实的：<see cref="OutputProgress"/> 会把进度钳制在
        /// <c>_batchReportedPercent</c> 上且只增不减，于是 GUI 里上一批跑到 100%
        /// 之后，下一批的进度条**一直停在 100% 不动**（命令行路径没这个问题，
        /// 因为那条路径恰好重置了它）。实测确认：GUI 路径起任务后该字段仍是 100。
        ///
        /// 现在两条入口只调这一个方法，将来再加需要重置的状态时
        /// 不可能只改一边。
        /// </summary>
        private void BeginTaskForMode(OperationMode mode)
        {
            // 每次只继承本批预检结果；缺失输入不能在 GUI 或命令行被报为完全成功。
            LastTaskFailed = LastRejectedInputCount > 0;

            // 批量进度条不能继承上一任的百分比。
            _batchReportedPercent = 0;
            _lastConsoleProgress = null;

            _cancelFeedbackReported = false;
            _taskLastExitCode = -1;
            _taskCommandCount = 0;
            _taskCancelled = false;
            LastTaskCancelled = false;
            _cancellation = ShellCancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ShellCancellation)
                : new CancellationTokenSource();
            IsBusy = true;
            _logService.WriteLog(EnumText.GetErrorText("Log_TaskStarted",
                "任务开始：mode={0}, inputs={1}, format={2}",
                mode, _pendingBatch?.Files.Count ?? 0, Format), LogService.ErrorLevel.Info);
        }

        private async Task RunTaskAsync(Action<Action<ProgressInfo>> task, OperationMode mode)
        {
            if (IsBusy) return;
            BeginTaskForMode(mode);
            try
            {
                await Task.Run(() => ExecuteTask(task, UpdateProgress));
            }
            finally
            {
                EndTask();
            }
        }

        // 阻塞入口与后台入口共享失败语义。持久化收尾留在工作线程，不再额外调度一次。
        private void ExecuteTask(Action<Action<ProgressInfo>> task, Action<ProgressInfo> report)
        {
            var finishScope = new TaskStateService.TaskFinishScope();
            try
            {
                CurrentToken.ThrowIfCancellationRequested();
                task(report);
            }
            catch (OperationCanceledException) when (CurrentToken.IsCancellationRequested)
            {
                _taskCancelled = true;
                FailFromCommand(null, report, true);
            }
            catch (Exception ex)
            {
                LastTaskFailed = true;
                _logService.WriteLog(EnumText.GetErrorText("Log_TaskException", "任务执行异常：{0}", ex.Message), LogService.ErrorLevel.Error);
                string detail = TaskFailureForDisplay(ex);
                if (CurrentRunMode == RunMode.Console)
                    WriteConsoleLine(EnumText.GetResourceText("ErrorMessage", "Error: ") + detail);
                else
                    ReportError(detail, TaskErrors.Diagnostic(ex));
                MainText = GetDefaultModeText();
                ReportTaskResult(false, detail);
                SetResult(EnumText.GetResourceText("Result_Failed", "Failed"), ResultSeverity.Failed);
            }
            finally
            {
                try { FinishOutputTask(); }
                finally
                {
                    _checksumFinish = null;
                    finishScope.Dispose();
                }
            }
        }

        private void EndTask()
        {
            LastTaskCancelled = _taskCancelled || CurrentToken.IsCancellationRequested;
            string status = LastTaskCancelled
                ? "cancelled"
                : IsResultWarning
                    ? "partial"
                    : LastTaskFailed ? "failed" : "success";
            _logService.WriteLog(EnumText.GetErrorText("Log_TaskFinished",
                "任务结束：status={0}, exitCode={1}, commands={2}, rejected={3}",
                status, _taskLastExitCode, _taskCommandCount, LastRejectedInputCount), LogService.ErrorLevel.Info);
            _cancellation?.Dispose();
            _cancellation = null;
            // setter 会触发下一批，必须晚于持久化收尾和取消源释放。
            IsBusy = false;
        }

        #endregion
        #region 进度更新与任务日志
        private void ObserveTaskCommand(CommandResult result)
        {
            if (result == null) return;
            _taskCommandCount++;
            _taskLastExitCode = result.ExitCode;
            _taskCancelled |= result.Cancelled;
        }

        private void UpdateProgress(ProgressInfo info)
        {
            if (info == null) return;

            if (ConsoleProgressEnabled)
            {
                WriteConsoleProgress(info);
                return;
            }

            if (CurrentRunMode == RunMode.ShellMenu)
            {
                return;
            }

            var app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(() => UpdateProgress(info)));
                return;
            }

            switch (info.Stage)
            {
                case ProgressStage.Compressing:
                case ProgressStage.Extracting:
                    MainText = string.Format(
                        _progressTextTemplate ?? "7z: {0}%", info.Percent);
                    break;

                case ProgressStage.CalculatingSHA256:
                    MainText = string.Format(
                        _sha256ProgressTextTemplate ?? "Checksum: {0}%", info.Percent);
                    break;

                case ProgressStage.Finished:
                    MainText = GetDefaultModeText();
                    break;

                // 准备中：7-Zip 还没开始吐进度（正在扫体积 / 建目录 / 提取组件）。
                // 不写这句的话，界面停在「自动模式」这类模式名上 —— 大文件时要停几十秒，
                // 用户看到的就是「点了没反应」。这是本工具最主要的负载形态，必须给反馈。
                case ProgressStage.Preparing:
                    MainText = GetStageText(ProgressStage.Preparing);
                    break;

                case ProgressStage.Failed:
                case ProgressStage.Idle:
                default:
                    break;
            }
        }

        public void CancelCurrentTask()
        {
            try
            {
                _cancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 任务恰好在这一刻结束并释放了取消源，此时已无可取消。
            }
        }

        private CancellationToken CurrentToken => _cancellation?.Token ?? CancellationToken.None;

        /// <summary>
        /// 把进度送到外层通道。
        ///
        /// 分别压缩时，每份校验清单开始计算前都会重置进度。
        /// 这里保留本份清单迄今最大的百分比，即使收到更小的值也照常回报当前阶段，
        /// 但不让百分比回退。
        /// </summary>
        private void OutputProgress(Action<ProgressInfo> report, ProgressInfo info)
        {
            if (report == null || info == null) return;

            // 只向外层通道回报一次，
            // 由它处理后续显示，避免同一条进度被输出两次。
            if (info.Percent > _batchReportedPercent)
            {
                _batchReportedPercent = info.Percent;
            }

            report(new ProgressInfo(_batchReportedPercent, info.Stage));
        }


        private void ReportTaskStart(string templateKey, string fallback, string argument)
        {
            if (CurrentRunMode == RunMode.Console)
            {
                WriteConsoleLine(EnumText.GetFormattedText(templateKey, fallback, argument));
            }
        }

        #endregion
    }
}
