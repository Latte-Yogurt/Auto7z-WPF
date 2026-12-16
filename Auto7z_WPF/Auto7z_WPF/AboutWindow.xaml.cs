using Auto7z_WPF.Services;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Auto7z_WPF
{
    public partial class AboutWindow : Window
    {
        #region 构造与初始化
        // 日志与弹窗服务各自持有：链接打不开时先告诉用户，再落一条日志。
        private readonly LogService _logService = new LogService();
        private readonly MessageService _msgService = new MessageService();

        private readonly int _width = 260;
        private readonly int _height = 260;

        private const int GWL_STYLE = -16;
        // 与主窗口同一套做法：ResizeMode 挡不住系统菜单里的最大化，要摘掉 WS_MAXIMIZEBOX 位。
        private const int WS_MAXIMIZEBOX = 0x00010000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        public AboutWindow()
        {
            InitializeComponent();

            // 关于窗只需窗口命令和展示文案，避免为了标题栏绑定构造完整主窗口 ViewModel。
            var vm = new AboutWindowViewModel();
            DataContext = vm;
            vm.RequestClose += (s, e) => Close();
            vm.RequestMinimize += (s, e) => WindowState = WindowState.Minimized;

            InitializeFormSize();
            InitializeFormControlButton();

            // 关于窗口压在其它窗口之上：点开就在眼前，不用再去任务栏找。
            Topmost = true;

            // 无边框窗口没有标题栏，拖动交给 WindowHelper。
            WindowHelper.EnableWindowDragging(this);

            // 标题与最小化/关闭是 Grid/TextBlock 而不是 Button：Tab 能停在它们上面，
            // 但回车与空格默认没有动作。
            WindowHelper.EnableKeyboardActivation(this, Auto7zTitle, MinimizeButton, CloseButton);
        }

        #endregion
        #region 语言与窗口尺寸
        private void InitializeFormSize()
        {
            MinWidth = _width;
            // 正文长度固定，宽度直接按最小宽度的两倍铺开；高度同理一次定死，不留垂直调整余地。
            Width = MaxWidth = _width * 2;
            Height = MaxHeight = MinHeight = _height;
        }

        private void InitializeFormControlButton()
        {
            // 句柄到手后才能改样式，因此挂在 SourceInitialized 上；此时 Show 还没返回，不会闪一帧。
            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int currentStyle = GetWindowLong(hwnd, GWL_STYLE);
                SetWindowLong(hwnd, GWL_STYLE, currentStyle & ~WS_MAXIMIZEBOX);
            };
        }

        #endregion
        #region 键盘处理
        /// <summary>关于窗口只有「确认」一个动作，回车与 Esc 都该关窗。</summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled) return;
            if (e.Key == Key.Enter || e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e) => Close();

        #endregion
        #region 链接跳转
        private void GithubLink_Click(object sender, MouseButtonEventArgs e) => OpenLink("https://github.com/Latte-Yogurt");

        private void LicenseLink_Click(object sender, MouseButtonEventArgs e) => OpenLink("https://www.gnu.org/licenses/gpl-3.0.html");

        private void OpenLink(string url)
        {
            try
            {
                WindowState = WindowState.Minimized;
                using (Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true })) { }
            }
            catch (Exception ex)
            {
                try
                {
                    WindowState = WindowState.Normal;
                    Activate();
                }
                catch
                {
                    // 窗口可能正在关闭，此时恢复状态没有意义；忽略这条收尾异常。
                }

                _msgService.ShowError(ex.Message, out string log);
                _logService.WriteLog(log, LogService.ErrorLevel.Error);
            }
        }
        #endregion
    }

    /// <summary>关于窗口专用的轻量绑定模型。</summary>
    internal sealed class AboutWindowViewModel : WindowChromeViewModel
    {
        private int _eggClickCount;
        private bool _isEggMode;

        public string FullTitle { get; }
        public string CopyRightText { get; }
        public ICommand EggClickCommand { get; }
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

            string baseTitle = EnumText.GetResourceText("AboutTitle", "About Auto7z");
            Version version = Assembly.GetExecutingAssembly().GetName().Version;
            string versionText = version != null ? $"v{version.Major}.{version.Minor}.{version.Build}" : string.Empty;
            FullTitle = $"{baseTitle} {versionText}";

            const int startYear = 2024;
            int year = DateTime.Now.Year;
            string yearRange = year == startYear ? startYear.ToString(CultureInfo.InvariantCulture) : $"{startYear}-{year}";
            string rights = EnumText.GetResourceText("CopyRightText", "All rights reserved.");
            CopyRightText = $"Copyright © {yearRange} LatteYogurt, {rights}";

            EggClickCommand = new RelayCommand<object>(_ =>
            {
                if (_isEggMode) return;
                _eggClickCount++;
                if (_eggClickCount >= 7) IsEggMode = true;
            });
        }
    }
}
