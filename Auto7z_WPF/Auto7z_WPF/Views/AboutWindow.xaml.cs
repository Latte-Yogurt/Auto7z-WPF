using Auto7z_WPF.Services;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace Auto7z_WPF
{
    public partial class AboutWindow : Window
    {
        private readonly LogService _logService = new LogService();
        private readonly MessageService _msgService = new MessageService();

        private const int GWL_STYLE = -16;
        private const int WS_MAXIMIZEBOX = 0x00010000;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        public AboutWindow()
        {
            InitializeComponent();
            WindowTheme.Attach(this);

            var vm = new AboutWindowViewModel();
            DataContext = vm;
            vm.RequestClose += (s, e) => Close();
            vm.RequestMinimize += (s, e) => WindowState = WindowState.Minimized;
            vm.RequestOpenLink += OpenLink;

            // ResizeMode 挡不住系统菜单里的最大化，等句柄就绪再去掉 WS_MAXIMIZEBOX。
            SourceInitialized += (s, e) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                int currentStyle = GetWindowLong(hwnd, GWL_STYLE);
                SetWindowLong(hwnd, GWL_STYLE, currentStyle & ~WS_MAXIMIZEBOX);
            };

            WindowHelper.EnableWindowDragging(this);
            WindowHelper.EnableKeyboardActivation(this, Auto7zTitle, MinimizeButton, CloseButton, GithubLink, LicenseLink);
        }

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
                    // 窗口可能正在关闭，此时恢复状态没有意义。
                }

                _msgService.ShowError(EnumText.GetErrorText("Err_OpenLink", "无法打开链接。请检查默认浏览器设置。"), out string log);
                _logService.WriteLog(log + " " + TaskErrors.Diagnostic(ex), LogService.ErrorLevel.Error);
            }
        }
    }
}
