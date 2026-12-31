using Auto7z_WPF.Services;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace Auto7z_WPF
{
    // 保留整行文本的点击区域与焦点样式；名称随 Text 的语言资源变化。
    public sealed class AboutLink : TextBlock
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new LinkPeer(this);

        private sealed class LinkPeer : TextBlockAutomationPeer, IInvokeProvider
        {
            public LinkPeer(AboutLink owner) : base(owner) { }

            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Hyperlink;

            public override object GetPattern(PatternInterface pattern) =>
                pattern == PatternInterface.Invoke ? this : base.GetPattern(pattern);

            void IInvokeProvider.Invoke() => WindowHelper.InvokeFromAutomation(Owner);
        }
    }
}
