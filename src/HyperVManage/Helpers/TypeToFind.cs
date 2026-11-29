using System.Windows;
using System.Windows.Controls.Primitives;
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

    /// <summary>Once per process, for every Selector in it: lists, list views and combo boxes,
    /// which are what have type-to-find. Not menus, whose letters are their own.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        EventManager.RegisterClassHandler(typeof(Selector), UIElement.PreviewTextInputEvent,
            new TextCompositionEventHandler(OnPreviewTextInput));
    }

    private static void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        // Typing in a text box inside one, such as an editable combo box's, is the text box's:
        // a multi-line one takes Enter as "\r".
        if (e.OriginalSource is TextBoxBase) return;
        if (IsControlCharacters(e.Text)) e.Handled = true;
    }

    /// <summary>Some text, all of it control characters. Not empty: Alt+letter and Ctrl+letter
    /// arrive with empty text and the letter elsewhere (SystemText, ControlText), and handling
    /// them here would stop the text event that access keys and menus are read from.</summary>
    internal static bool IsControlCharacters(string text) => text.Length > 0 && text.All(char.IsControl);
}
