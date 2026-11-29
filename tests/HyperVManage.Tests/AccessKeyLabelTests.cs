using System.Windows.Automation.Peers;
using System.Windows.Controls;
using HyperVManage.Helpers;
using HyperVManage.Views;
using Xunit;

namespace HyperVManage.Tests;

/// <summary>Item 9 of the 1.0.1 acceptance test: JAWS read the Clone dialog's label as "Name for the
/// copy: _Name for the copy:", from WPF exposing the label's AccessText as a child named with the
/// raw underscore. A native static text label has its name and no children.</summary>
public class AccessKeyLabelTests
{
    [StaFact]
    public void ALabel_IsItsNameWithoutTheUnderscore_AndHasNoChildren()
    {
        TestApp.Ensure();
        var box = new TextBox();
        var label = new AccessKeyLabel { Content = "_Name for the copy:", Target = box };
        Lay(label);
        var peer = UIElementAutomationPeer.CreatePeerForElement(label);
        Assert.Equal("Name for the copy:", peer.GetName());
        Assert.Equal(AutomationControlType.Text, peer.GetAutomationControlType());
        Assert.True(peer.GetChildren() is null or { Count: 0 });

        // WPF's own Label, for comparison: the child this removes, and everything else the same.
        var plain = new Label { Content = "_Name for the copy:", Target = box };
        Lay(plain);
        var plainPeer = UIElementAutomationPeer.CreatePeerForElement(plain);
        Assert.Contains(plainPeer.GetChildren() ?? [], c => c.GetName() == "_Name for the copy:");
        Assert.Equal(plainPeer.GetName(), peer.GetName());
        Assert.Equal(plainPeer.GetAccessKey(), peer.GetAccessKey());
    }

    /// <summary>A button with an access key, the same way: WPF's own exposes "_Clone" as a child.</summary>
    [StaFact]
    public void AButton_IsItsNameWithoutTheUnderscore_AndHasNoChildren()
    {
        TestApp.Ensure();
        var button = new AccessKeyButton { Content = "_Clone" };
        Lay(button);
        var peer = UIElementAutomationPeer.CreatePeerForElement(button);
        Assert.Equal("Clone", peer.GetName());
        Assert.Equal(AutomationControlType.Button, peer.GetAutomationControlType());
        Assert.True(peer.GetChildren() is null or { Count: 0 });

        var plain = new Button { Content = "_Clone" };
        Lay(plain);
        var plainPeer = UIElementAutomationPeer.CreatePeerForElement(plain);
        Assert.Contains(plainPeer.GetChildren() ?? [], c => c.GetName() == "_Clone");
        Assert.Equal(plainPeer.GetName(), peer.GetName());
        Assert.Equal(plainPeer.GetAccessKey(), peer.GetAccessKey());
    }

    /// <summary>Content that isn't text keeps its children: the name comes from them.</summary>
    [StaFact]
    public void NonTextContent_KeepsItsChildren()
    {
        TestApp.Ensure();
        var button = new AccessKeyButton { Content = new TextBlock { Text = "Picture" } };
        Lay(button);
        Assert.NotEmpty(UIElementAutomationPeer.CreatePeerForElement(button).GetChildren() ?? []);
        var label = new AccessKeyLabel { Content = new TextBlock { Text = "Picture" } };
        Lay(label);
        Assert.NotEmpty(UIElementAutomationPeer.CreatePeerForElement(label).GetChildren() ?? []);
    }

    /// <summary>Builds the control's insides, as showing it would, with no window.</summary>
    private static void Lay(Control control)
    {
        control.Measure(new System.Windows.Size(400, 100));
        control.Arrange(new System.Windows.Rect(0, 0, 400, 100));
        control.UpdateLayout();
    }

}
