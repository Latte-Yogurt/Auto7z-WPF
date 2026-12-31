using System;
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
            TaskCompleted += (s, e) => QueueUnblocked?.Invoke();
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

        private async Task TogglePortableAsync()
        {
            if (!CanSwitchPortable)
            {
                OnPropertyChanged(nameof(IsPortable));
                return;
            }

            bool requested = !IsPortable;
            _switchingPortable = true;
            OnPropertyChanged(nameof(CanSwitchPortable));
            try
            {
                await Task.Run(() => SetPortableMode(requested));
            }
            catch (Exception ex)
            {
                _log.WriteLog(EnumText.GetErrorText("Log_PortableSwitchFailed", "切换便携模式失败：{0}", ex.Message), LogService.ErrorLevel.Error);
            }
            finally
            {
                // 失败也要用实际状态覆盖按钮的临时勾选；单向绑定不会再次触发迁移。
                _switchingPortable = false;
                OnPropertyChanged(nameof(IsPortable));
                OnPropertyChanged(nameof(CanSwitchPortable));
                QueueUnblocked?.Invoke();
            }
        }

        internal bool Enqueue(string[] files, string mode) => _pending.Enqueue(files, mode);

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
