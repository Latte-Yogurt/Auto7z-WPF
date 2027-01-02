using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Auto7z_WPF.Models;
using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    // 仅主窗需要的交互。CLI / 外壳任务仍用 Auto7zViewModel，不创建设置和队列状态。
    internal sealed class MainWindowViewModel : Auto7zViewModel
    {
        private readonly RequestQueue _pending = new RequestQueue();
        internal RequestQueue Incoming => _pending;
        private readonly LogService _log = new LogService();
        private bool _switchingPortable;
        private string _volumeInput;
        private bool _isVolumeInvalid;

        public ICommand TogglePortableCommand { get; }
        public ICommand SelectThemeModeCommand { get; }
        public ICommand SelectThemeColorCommand { get; }
        public ICommand ResetThemeCommand { get; }
        internal event Action QueueUnblocked;
        internal event Action RequestCustomColor;

        internal MainWindowViewModel()
        {
            CurrentRunMode = RunMode.Gui;
            TogglePortableCommand = new RelayCommand<object>(async _ => await TogglePortableAsync());
            SelectThemeModeCommand = new RelayCommand<string>(mode => ThemeMode = mode);
            SelectThemeColorCommand = new RelayCommand<string>(hex =>
            {
                if (hex == null) RequestCustomColor?.Invoke();
                else ThemeColor = hex;
            });
            ResetThemeCommand = new RelayCommand<object>(_ =>
            {
                ThemeColor = AppConfig.DefaultThemeColor;
                ThemeMode = AppConfig.DefaultThemeMode;
            });
            _pending.ReceiptUncertain += () => SetResult(EnumText.GetErrorText("Queue_Unavailable",
                "无法确认待处理队列状态。请检查数据目录权限和可用空间，勿直接重复提交。"), ResultSeverity.Warning);
            TaskCompleted += (s, e) =>
            {
                _pending.Finish(LastTaskFailed || LastRejectedInputCount > 0, LastTaskCancelled);
                QueueUnblocked?.Invoke();
            };
            PropertyChanged += (s, e) =>
            {
                // 编辑由主窗串行提交；即使删掉再输入同一个值，也不能消费旧校验结果。
                if (e.PropertyName == nameof(OutputPath)) OutputPathVersion++;
                if (e.PropertyName == nameof(UnzipPassword)) UnzipPasswordVersion++;
                if (e.PropertyName == nameof(IsBusy)) OnPropertyChanged(nameof(CanSwitchPortable));
                if (e.PropertyName == nameof(Volume) && _volumeInput == null) OnPropertyChanged(nameof(VolumeInput));
            };
        }

        // 保留用户正在编辑的非法文本；无效输入不覆盖任务和配置使用的 Volume。
        public string VolumeInput
        {
            get => _volumeInput ?? Volume;
            set
            {
                if (!SetProperty(ref _volumeInput, value)) return;
                string text = (value ?? string.Empty).Trim();
                IsVolumeInvalid = text.Length > 0 && SevenZipService.ResolveVolumeSpec(
                    ArchiveFormat.SevenZip, text, out _) == SevenZipService.VolumeSpecState.Invalid;
                if (!IsVolumeInvalid) Volume = text;
            }
        }

        public bool IsVolumeInvalid
        {
            get => _isVolumeInvalid;
            private set => SetProperty(ref _isVolumeInvalid, value);
        }

        public bool CanSwitchPortable => !IsBusy && !_switchingPortable;

        // 每个切换方向、每类故障只留首条。原收件箱可以重开，不等于可以向源根补日志。
        private sealed class SwitchDiagnostics
        {
            internal string PauseError, SwitchError, ResumeError, QueueWarning;
        }

        private readonly SwitchDiagnostics _toPortable = new SwitchDiagnostics();
        private readonly SwitchDiagnostics _toLocal = new SwitchDiagnostics();

        private void TryLogSwitchDiagnostics(bool portable)
        {
            var saved = portable ? _toPortable : _toLocal;
            if (!MigrationGate.TryEnterWrite()) return;
            try
            {
                // 只在切换成功后调用。普通许可覆盖目标复核和统一写入口，不能与下一次搬迁交错。
                if (IsPortable != portable || AppPaths.IsPortable != portable || AppPaths.DetectPortableFromDisk() != portable) return;
                Write(ref saved.PauseError, LogService.ErrorLevel.Error);
                Write(ref saved.SwitchError, LogService.ErrorLevel.Error);
                Write(ref saved.ResumeError, LogService.ErrorLevel.Error);
                Write(ref saved.QueueWarning, LogService.ErrorLevel.Warning);
            }
            finally { MigrationGate.ExitWrite(); }

            void Write(ref string slot, LogService.ErrorLevel level)
            {
                string message = Interlocked.Exchange(ref slot, null);
                if (message != null)
                    _log.WriteLog("此前便携切换诊断（延迟记录，行首时间为写入时间）：" + message, level);
            }
        }

        private void ShowQueueRestart(bool unavailable, SwitchDiagnostics saved, string failure = null)
        {
            string message = EnumText.GetResourceText("Queue_Restart", "请重启应用以在新数据目录接收外来请求。");
            if (unavailable)
            {
                message = EnumText.GetErrorText("Queue_Unavailable",
                    "无法确认待处理队列状态。请检查数据目录权限和可用空间，勿直接重复提交。") + " " + message;
                Interlocked.CompareExchange(ref saved.QueueWarning, message, null);
            }
            if (failure != null) message += Environment.NewLine + failure;
            SetResult(message, ResultSeverity.Warning);
        }

        private async Task TogglePortableAsync()
        {
            bool requested = !IsPortable;
            var saved = requested ? _toPortable : _toLocal;
            bool unavailable = false;
            if (!CanSwitchPortable || !_pending.DetachForMigration(out unavailable))
            {
                OnPropertyChanged(nameof(IsPortable));
                if (unavailable)
                {
                    Interlocked.CompareExchange(ref saved.PauseError, _pending.MigrationError, null);
                    ShowQueueRestart(true, saved);
                    return;
                }
                string message = EnumText.GetErrorText("Queue_MigrationBlocked", "请先处理待办并等待当前任务结束，再切换数据目录。");
                if (!_switchingPortable) _log.WriteLog(message, LogService.ErrorLevel.Warning);
                SetResult(message, ResultSeverity.Warning);
                return;
            }

            string failure = null;
            bool moved = false;
            bool receiving = false;
            _switchingPortable = true;
            try
            {
                OnPropertyChanged(nameof(CanSwitchPortable));
                await Task.Run(() =>
                {
                    // 返回或抛出时迁移闸已释放；在通知界面、唤醒本地队列前恢复收件。
                    try { moved = SetPortableMode(requested); }
                    finally { receiving = _pending.TryResumeAfterMigration(moved); }
                    if (moved) TryLogSwitchDiagnostics(requested);
                });
            }
            catch (Exception ex)
            {
                string reason = ex is MigrationGateTimeoutException timeout
                    ? EnumText.GetErrorText("Migration_GateTimeout",
                        "未能在 {0} 毫秒内取得独占写锁，本次未开始搬迁数据目录。", timeout.TimeoutMilliseconds)
                    : EnumText.GetErrorText("Err_PortableSwitchUnexpected", "无法确认最终状态。请检查数据目录后再重试。");
                failure = EnumText.GetErrorText("Log_PortableSwitchFailed", "切换便携模式失败：{0}", reason);
                string diagnostic = ex is MigrationGateTimeoutException ? failure : failure + " " + TaskErrors.Diagnostic(ex);
                Interlocked.CompareExchange(ref saved.SwitchError, diagnostic, null);
            }
            finally
            {
                // 失败也要用实际状态覆盖按钮的临时勾选；单向绑定不会再次触发迁移。
                _switchingPortable = false;
                if (!receiving)
                {
                    Interlocked.CompareExchange(ref saved.ResumeError, _pending.MigrationError, null);
                    ShowQueueRestart(!moved, saved, failure);
                }
                else if (failure != null) SetResult(failure, ResultSeverity.Failed);
                OnPropertyChanged(nameof(IsPortable));
                OnPropertyChanged(nameof(CanSwitchPortable));
                QueueUnblocked?.Invoke();
            }
        }

        internal bool Enqueue(string[] files, string mode) => _pending.Enqueue(files, mode);

        internal bool CanFinishClosing => CanSwitchPortable && !_pending.HasWork;

        internal void DrainRequests(Func<bool> dialogOpen)
        {
            _pending.Drain(() => IsBusy || _switchingPortable || dialogOpen(), StartTaskForFiles);
        }

        private void StartTaskForFiles(string[] files, string handedMode)
        {
            var mode = handedMode == null ? CurrentOperationMode : ShellCommandService.ParseOperationMode(handedMode);
            SetPendingFilesForMode(files, mode);
            if (!HasPendingFiles)
            {
                _pending.Finish(true, false);
                _log.WriteLog(EnumText.GetErrorText("Log_PathsNotFound", "传入的路径均不存在或不可访问：{0}",
                    string.Join("; ", files)), LogService.ErrorLevel.Warning);
                return;
            }

            _log.WriteLog(EnumText.GetErrorText("Log_ReceivedItems", "接收 {0} 个项目：{1}",
                files.Length, string.Join("; ", files)), LogService.ErrorLevel.Info);
            switch (mode)
            {
                case OperationMode.UnZip: BeginExtractTask(); break;
                case OperationMode.Auto: BeginAutoDispatchTask(); break;
                default: BeginCompressTask(); break;
            }
        }
    }
}
