using Auto7z_WPF.Services;

namespace Auto7z_WPF
{
    internal sealed class PasswordWindowViewModel : WindowChromeViewModel
    {
        private string _prompt;

        internal PasswordWindowViewModel()
        {
            LanguageService.ObserveResources((s, e) =>
            {
                if (_prompt == null) OnPropertyChanged(nameof(Prompt));
            });
        }

        public string Prompt
        {
            get => _prompt ?? EnumText.GetResourceText("PasswordPromptText", string.Empty);
            internal set { if (!string.IsNullOrWhiteSpace(value)) SetProperty(ref _prompt, value); }
        }

        // 不绑定输入内容，不在输入过程中复制文本。空密码与取消由 Confirmed 区分。
        internal string Password { get; private set; } = string.Empty;
        internal bool Confirmed { get; private set; }

        internal void Complete(bool confirmed, string password)
        {
            Password = confirmed ? password ?? string.Empty : string.Empty;
            Confirmed = confirmed;
        }
    }
}
