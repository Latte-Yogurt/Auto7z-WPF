using System;
using System.Windows.Input;

namespace Auto7z_WPF
{
    /// <summary>
    /// 自绘标题栏需要的最小视图模型：只负责「关闭 / 最小化 / 关于」三个按钮。
    ///
    /// **为什么单独抽出来（耦合修复）**
    ///
    /// 早先每个自绘窗口（主窗口、关于、密码框）都 `<c>new Auto7zViewModel()</c>`，
    /// 只为了让标题栏那几个 `<c>{Binding CloseCommand}</c>` 能解析。
    /// 后果有两个，都是真实的：
    ///
    ///   1. **循环依赖**：`Auto7zViewModel` 要弹密码框，就得引用 `PasswordWindow`；
    ///      而 `PasswordWindow` 为拿标题栏命令又引用 `Auto7zViewModel`。
    ///      两个文件互相依赖，无法独立演进、也无法单独测试。
    ///
    ///   2. **代价荒谬**：`PasswordWindow` 只是显示一个输入框，
    ///      却要连带构造 2800 行、22 个依赖的 `Auto7zViewModel`
    ///      （它会加载配置、初始化语言、构造各个服务）。
    ///      开一个密码框的启动成本，和开主窗口一样高。
    ///
    /// 辅助窗口可从这个基类取得标题栏命令，不必为此创建 `Auto7zViewModel`。
    /// `Auto7zViewModel` 继承它，所以主窗口的绑定**一行都不用改**。
    ///
    /// 它继承 <see cref="ObservableObject"/>，是为了让 `Auto7zViewModel`
    /// 改继承本类之后仍然保有 `SetProperty` / `PropertyChanged` —— 换基类
    /// 不该顺手丢掉通知能力，那会让整个 MVVM 绑定静默失效。
    /// </summary>
    public class WindowChromeViewModel : ObservableObject
    {
        /// <summary>请求关闭当前窗口。</summary>
        public event EventHandler RequestClose;

        /// <summary>请求最小化当前窗口。</summary>
        public event EventHandler RequestMinimize;

        /// <summary>请求显示关于对话框。</summary>
        public event EventHandler RequestShowAbout;

        /// <summary>标题栏关闭按钮。</summary>
        public ICommand CloseCommand { get; private set; }

        /// <summary>标题栏最小化按钮。</summary>
        public ICommand MinimizeCommand { get; private set; }

        /// <summary>标题栏关于按钮（只有主窗口会把它放到界面上）。</summary>
        public ICommand AboutCommand { get; private set; }

        /// <summary>
        /// 创建三个标题栏命令。
        ///
        /// **在构造函数里就调，不留给调用方。**
        ///
        /// 我第一版把它做成 protected 方法要求派生类自己调 —— 结果
        /// `PasswordWindow` 只 `new` 了这个类、忘了调，于是
        /// `CloseCommand` / `MinimizeCommand` 全是 null，点标题栏毫无反应。
        /// chromecheck 探针当场抓住了（"CloseCommand 缺失或为 null"）。
        ///
        /// 「创建对象」与「对象可用」必须是同一件事 ——
        /// 一个需要额外调用才能用的构造函数，迟早会有人漏掉那一步。
        /// </summary>
        public WindowChromeViewModel()
        {
            CloseCommand = new RelayCommand<object>(_ => RequestClose?.Invoke(this, EventArgs.Empty));
            MinimizeCommand = new RelayCommand<object>(_ => RequestMinimize?.Invoke(this, EventArgs.Empty));
            AboutCommand = new RelayCommand<object>(_ => RequestShowAbout?.Invoke(this, EventArgs.Empty));
        }
    }
}
