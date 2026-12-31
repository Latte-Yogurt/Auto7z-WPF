using Auto7z_WPF.Services;
using System.Windows;
using System.Windows.Input;

namespace Auto7z_WPF
{
    public partial class MessageWindow : Window
    {
        private readonly MessageWindowViewModel _vm;

        public MessageWindow()
        {
            InitializeComponent();
            WindowTheme.Attach(this);

            _vm = new MessageWindowViewModel();
            DataContext = _vm;
            _vm.RequestClose += (s, e) => Cancel();
            _vm.RequestMinimize += (s, e) => WindowState = WindowState.Minimized;

            WindowHelper.EnableWindowDragging(this);
            WindowHelper.EnableArrowNavigation(this, ConfirmButton, CancelButton);
            WindowHelper.EnableKeyboardActivation(this, MinimizeButton, CloseButton);
        }

        internal bool? Answer => _vm.Answer;
        public bool Confirmed => Answer == true;

        public void ApplyYesNoButtons() => _vm.IsOkOnly = false;
        public void ApplyOkButton() => _vm.IsOkOnly = true;
        public void SetMessage(string text) => _vm.Message = text;
        public void SetTitle(string text) => _vm.Title = text;

        public void Confirm()
        {
            _vm.Answer = true;
            Close();
        }

        public void Cancel()
        {
            _vm.Answer = null;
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

            // 焦点在「否」或其模板子元素上时不能抢走回车。
            if (e.Key == Key.Enter && !CancelButton.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                Confirm();
                return;
            }

            base.OnKeyDown(e);
        }

        // 自动驱动也会直接抛出 Click 事件，保留与真实按钮相同的记录及结果路径。
        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            _vm.RecordChoice(true);
            Confirm();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            _vm.RecordChoice(false);
            _vm.Answer = false;
            Close();
        }
    }
}
