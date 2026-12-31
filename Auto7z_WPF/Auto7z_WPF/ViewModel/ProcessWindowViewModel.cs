using Auto7z_WPF.Services;
using System;

namespace Auto7z_WPF
{
    // 模型只置取消标志，窗口另发取消通知；实际关闭由任务运行器在收尾后放行。
    internal sealed class ProcessWindowViewModel : ObservableObject
    {
        private string _status;
        private int _progress;

        internal ProcessWindowViewModel()
        {
            LanguageService.ObserveResources((s, e) =>
            {
                if (_status == null) OnPropertyChanged(nameof(Status));
            });
        }

        public string Status
        {
            get => _status ?? EnumText.GetResourceText("ProcessWaiting", string.Empty);
            internal set { if (!string.IsNullOrWhiteSpace(value)) SetProperty(ref _status, value); }
        }

        public int Progress
        {
            get => _progress;
            internal set => SetProperty(ref _progress, Math.Max(0, Math.Min(100, value)));
        }

        internal bool Cancelled { get; private set; }
        internal void RequestCancel() => Cancelled = true;
    }
}
