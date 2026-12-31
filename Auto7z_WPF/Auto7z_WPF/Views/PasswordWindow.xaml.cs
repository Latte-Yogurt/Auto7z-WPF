using Auto7z_WPF.Services;
using System.Windows;
using System.Windows.Input;

namespace Auto7z_WPF
{
    public partial class PasswordWindow : Window
    {
        private readonly PasswordWindowViewModel _vm;

        public PasswordWindow()
        {
            InitializeComponent();
            WindowTheme.Attach(this);

            _vm = new PasswordWindowViewModel();
            DataContext = _vm;
            _vm.RequestClose += (s, e) => Cancel();
            _vm.RequestMinimize += (s, e) => WindowState = WindowState.Minimized;

            Loaded += (s, e) => PasswordInput.Focus();
            WindowHelper.EnableWindowDragging(this);
            WindowHelper.EnableArrowNavigation(this, ConfirmButton, CancelButton);
            WindowHelper.EnableKeyboardActivation(this, MinimizeButton, CloseButton);
        }

        public string Password => _vm.Password;
        public bool Confirmed => _vm.Confirmed;
        public void SetPrompt(string text) => _vm.Prompt = text;

        // 结果先于 Closed 生效；空密码也可以确认。
        public void Confirm(string password)
        {
            _vm.Complete(true, password);
            Close();
        }

        public void Cancel()
        {
            _vm.Complete(false, null);
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel();
                return;
            }

            if (e.Key == Key.Enter && !CancelButton.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                ConfirmWithInput();
                return;
            }

            base.OnKeyDown(e);
        }

        // 为中文输入法保留原来的明文 TextBox；只在确认时读取，不作双向绑定。
        private void ConfirmWithInput() => Confirm(PasswordInput.Text);
        private void ConfirmButton_Click(object sender, RoutedEventArgs e) => ConfirmWithInput();
        private void CancelButton_Click(object sender, RoutedEventArgs e) => Cancel();
    }
}
