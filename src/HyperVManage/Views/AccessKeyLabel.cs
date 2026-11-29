using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace HyperVManage.Views;

/// <summary>
/// A Label exposed as a native static text label is: its name, with no children. WPF's own Label
/// also exposes the AccessText inside it, which shows the underlined access key, as a text child
/// of its own named with the raw underscore ("_Name for the copy:"), so the label was read twice,
/// the second time with the underscore. Its name and its Target, which gives the access key and
/// labels the box, are WPF's own and unchanged. Only for text: other content keeps its children,
/// since the name then comes from them.
/// </summary>
public class AccessKeyLabel : Label
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(Label owner) : LabelAutomationPeer(owner)
    {
        protected override List<AutomationPeer>? GetChildrenCore() =>
            ((Label)Owner).Content is string ? null : base.GetChildrenCore();
    }
}
