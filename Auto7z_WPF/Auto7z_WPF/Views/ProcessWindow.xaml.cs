using Auto7z_WPF.Services;
using System.Windows;
using System.Windows.Input;

namespace Auto7z_WPF
{
    public partial class ProcessWindow : Window
    {
        private readonly ProcessWindowViewModel _vm;

        public ProcessWindow()
        {
            InitializeComponent();
            WindowTheme.Attach(this);

            // 进度窗没有普通关窗命令：只有任务运行器在后台任务结束后才能放行关闭。
            _vm = new ProcessWindowViewModel();
            MainGrid.DataContext = _vm;
            WindowHelper.EnableKeyboardActivation(this, MinimizeButton, CloseButton);
        }

        public bool Cancelled => _vm.Cancelled;
        internal event System.Action CancelRequested;

        public void RequestCancel()
        {
            if (Cancelled) return;
            _vm.RequestCancel();
            CancelRequested?.Invoke();
        }

        public void SetStatus(string text) => _vm.Status = text;
        public void SetProgress(int percent) => _vm.Progress = percent;

        // 保留 WindowHelper 的键盘事件回退，与鼠标按下走同一路径。
        private void MinimizeButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            WindowState = WindowState.Minimized;
            e.Handled = true;
        }

        private void CloseButton_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            RequestCancel();
            e.Handled = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => RequestCancel();
    }
}
