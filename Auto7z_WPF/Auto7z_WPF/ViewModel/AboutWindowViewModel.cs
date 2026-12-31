using Auto7z_WPF.Services;
using System;
using System.Globalization;
using System.Windows.Input;

namespace Auto7z_WPF
{
    internal sealed class AboutWindowViewModel : WindowChromeViewModel
    {
        private int _eggClickCount;
        private bool _isEggMode;

        private readonly string _yearRange;
        public string FullTitle => EnumText.GetVersionedTitle();
        public string CopyRightText => EnumText.GetFormattedText("CopyrightFormat", string.Empty,
            _yearRange, EnumText.GetResourceText("CopyRightText", string.Empty));
        public ICommand EggClickCommand { get; }
        public ICommand GithubCommand { get; }
        public ICommand LicenseCommand { get; }
        internal event Action<string> RequestOpenLink;

        public bool IsEggMode
        {
            get => _isEggMode;
            private set => SetProperty(ref _isEggMode, value);
        }

        public AboutWindowViewModel()
        {
            string language = LanguageService.IsSupported(AppState.CurrentLanguage)
                ? AppState.CurrentLanguage : LanguageService.FallbackLanguage;
            if (!string.Equals(language, AppState.CurrentLanguage, StringComparison.Ordinal))
                new LanguageService().SwitchLanguage(language);

            const int startYear = 2024;
            int year = DateTime.Now.Year;
            _yearRange = year == startYear ? startYear.ToString(CultureInfo.InvariantCulture) : $"{startYear}-{year}";
            LanguageService.ObserveResources((s, e) =>
            {
                OnPropertyChanged(nameof(FullTitle));
                OnPropertyChanged(nameof(CopyRightText));
            });

            EggClickCommand = new RelayCommand<object>(_ =>
            {
                if (!IsEggMode && ++_eggClickCount >= 7) IsEggMode = true;
            });
            // 仅接收固定地址，不从命令参数读取可执行目标。
            GithubCommand = new RelayCommand<object>(_ => RequestOpenLink?.Invoke("https://github.com/Latte-Yogurt"));
            LicenseCommand = new RelayCommand<object>(_ => RequestOpenLink?.Invoke("https://www.gnu.org/licenses/gpl-3.0.html"));
        }
    }
}
