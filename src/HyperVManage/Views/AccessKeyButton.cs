using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace HyperVManage.Views;

/// <summary>
/// A Button exposed as a native push button is: its name, with no children. WPF's own Button also
/// exposes the AccessText inside it, which shows the underlined access key, as a text child named
/// with the raw underscore ("_Clone"). Its name, access key, IsDefault and IsCancel are WPF's own
/// and unchanged. Only for text: other content keeps its children, since the name then comes from
/// them. The same fix as <see cref="AccessKeyLabel"/>.
/// </summary>
public class AccessKeyButton : Button
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Button owner) : ButtonAutomationPeer(owner)
    {
        protected override List<AutomationPeer>? GetChildrenCore() =>
            ((Button)Owner).Content is string ? null : base.GetChildrenCore();
    }
}
