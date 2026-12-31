using System.Collections.Generic;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Auto7z_WPF
{
    // 收起后 WPF 仍能枚举已生成的页签和设置项。只隔离自动化子树，保留页面和滚动状态。
    public sealed class SettingsPanel : Border
    {
        public SettingsPanel()
        {
            IsVisibleChanged += (s, e) => UIElementAutomationPeer.FromElement(this)?.ResetChildrenCache();
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new PanelPeer(this);

        private sealed class PanelPeer : FrameworkElementAutomationPeer
        {
            public PanelPeer(SettingsPanel owner) : base(owner) { }

            // 布局边框本身不作为控件朗读。展开时仍由原生 TabControl 提供选择和导航。
            protected override bool IsControlElementCore() => false;
            protected override bool IsContentElementCore() => false;
            protected override List<AutomationPeer> GetChildrenCore() => Owner.IsVisible ? base.GetChildrenCore() : null;
        }
    }
}
