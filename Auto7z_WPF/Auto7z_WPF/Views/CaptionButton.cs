using Auto7z_WPF.Services;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;

namespace Auto7z_WPF
{
    // 普通 Grid 即使设置了 AutomationProperties.Name，也不会单独出现在辅助功能树中。
    // 保留自绘标题栏的命中区、焦点样式和鼠标绑定，仅增加按钮语义。
    public sealed class CaptionButton : Grid
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new CaptionPeer(this);

        private sealed class CaptionPeer : FrameworkElementAutomationPeer, IInvokeProvider
        {
            public CaptionPeer(CaptionButton owner) : base(owner) { }

            protected override string GetClassNameCore() => nameof(CaptionButton);
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

            public override object GetPattern(PatternInterface pattern) =>
                pattern == PatternInterface.Invoke ? this : base.GetPattern(pattern);

            void IInvokeProvider.Invoke() => WindowHelper.InvokeFromAutomation(Owner);
        }
    }
}
