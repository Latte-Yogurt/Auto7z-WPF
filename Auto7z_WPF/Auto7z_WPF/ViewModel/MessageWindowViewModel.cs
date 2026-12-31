using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    internal sealed class MessageWindowViewModel : WindowChromeViewModel
    {
        private string _title;
        private string _message;
        private bool _isOkOnly;

        internal MessageWindowViewModel()
        {
            LanguageService.ObserveResources((s, e) =>
            {
                if (_title == null) OnPropertyChanged(nameof(Title));
                if (_message == null) OnPropertyChanged(nameof(Message));
            });
        }

        public string Title
        {
            get => _title ?? EnumText.GetResourceText("InfoTitle", string.Empty);
            internal set { if (!string.IsNullOrWhiteSpace(value)) SetProperty(ref _title, value); }
        }

        public string Message
        {
            get => _message ?? EnumText.GetResourceText("MultiFilePackQuery", string.Empty);
            internal set { if (!string.IsNullOrWhiteSpace(value)) SetProperty(ref _message, value); }
        }

        public bool IsOkOnly
        {
            get => _isOkOnly;
            internal set => SetProperty(ref _isOkOnly, value);
        }

        // 只有明确选择「否」才是 false；未作答就关窗保留 null。
        internal bool? Answer { get; set; }

        internal void RecordChoice(bool confirmed)
        {
            string entry = confirmed
                ? EnumText.GetErrorText("Log_DialogConfirmed", "询问框：用户选择“是”")
                : EnumText.GetErrorText("Log_DialogCancelled", "询问框：用户选择“否”");
            new LogService().WriteLog(entry, LogService.ErrorLevel.Info);
        }
    }
}
