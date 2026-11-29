using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace HyperVManage.Helpers;

/// <summary>
/// Keeps keys that aren't text, such as Escape and Backspace, from moving a list's selection.
/// They arrive as text too (the Escape and backspace characters), and every list and combo box's
/// type-to-find (WPF's TextSearch) looks for an item starting with them. .NET's ICU comparison
/// ignores control characters, so every item "starts with" one, and the selection jumped to the
/// first item. A native list doesn't move on Escape or Backspace.
/// </summary>
public static class TypeToFind
{
    private static bool _installed;

    /// <summary>Once per process, for every ItemsControl in it: lists, list views and combo boxes.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        EventManager.RegisterClassHandler(typeof(ItemsControl), UIElement.PreviewTextInputEvent,
            new TextCompositionEventHandler(OnPreviewTextInput));
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        // Typing in a text box inside one, such as an editable combo box's, is the text box's:
        // a multi-line one takes Enter as "\r".
        if (e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (IsNotText(e.Text)) e.Handled = true;
    }

    /// <summary>Empty, or nothing but control characters.</summary>
    internal static bool IsNotText(string text) => text.All(char.IsControl);
}
