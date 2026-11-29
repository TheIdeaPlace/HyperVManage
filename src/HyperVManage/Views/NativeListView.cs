using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HyperVManage.Views;

/// <summary>
/// A ListView whose keyboard focus works as a native Windows list's does, in one place rather
/// than in each window. Where WPF's own ListView differs:
/// <list type="bullet">
/// <item>Focus reaching the list itself, as Tab does the first time or after its rows were
/// replaced, goes on to the selected row, so a screen reader reads the row and arrowing starts
/// there. A native list's focus is always on an item.</item>
/// <item>An arrow or paging key the list can't act on, such as Up with no rows, stays in the list.
/// WPF moves focus on to the nearest control that way: the menu bar above, or another list.</item>
/// <item><see cref="FocusSelectedItem"/> puts focus on the selected row, and
/// <see cref="RefocusIfFocusWasHere"/> and <see cref="RefocusIfOnTheList"/> do so when the rows
/// change under someone who was in the list, as a native list keeps its focus when items go.</item>
/// </list>
/// Keys that aren't text (Escape, Backspace) not moving the selection is TypeToFind, for every
/// list and combo box. An empty list isn't a Tab stop, as WPF has it: Kelly's choice for 1.0.1.
/// </summary>
public class NativeListView : ListView
{
    /// <summary>Puts keyboard focus on the selected row itself, or the list if none is selected.
    /// After the row is made, if it's scrolled out of view.</summary>
    public void FocusSelectedItem() => FocusSelectedItem(onlyIfStillOnTheList: false);

    /// <param name="onlyIfStillOnTheList">Move on only if focus is still on the list itself when
    /// the row is ready, so a key pressed meanwhile, such as a quick Tab on, isn't undone.</param>
    private void FocusSelectedItem(bool onlyIfStillOnTheList)
    {
        if (SelectedItem is null) { Focus(); return; }
        ScrollIntoView(SelectedItem);
        Dispatcher.BeginInvoke(() =>
        {
            if (onlyIfStillOnTheList && !IsKeyboardFocused) return;
            if (SelectedItem is { } item && ItemContainerGenerator.ContainerFromItem(item) is ListViewItem row) row.Focus();
            else Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>The selected row was replaced, as when it was deleted: focus goes to the row that
    /// took its place, but only if focus was in the list (on the row that went) or nowhere, and
    /// the window is the active one. Anyone elsewhere stays where they are.</summary>
    public void RefocusIfFocusWasHere()
    {
        if (IsInActiveWindow() && (IsKeyboardFocusWithin || Keyboard.FocusedElement is null
            || ReferenceEquals(Keyboard.FocusedElement, Window.GetWindow(this))))
            FocusSelectedItem();
    }

    /// <summary>Rows arrived in a list that was empty: someone on the list itself (who tabbed to it
    /// while it was being read) goes on to the selected row. Nobody else is moved.</summary>
    public void RefocusIfOnTheList()
    {
        if (IsInActiveWindow() && IsKeyboardFocused) FocusSelectedItem();
    }

    private bool IsInActiveWindow() => Window.GetWindow(this) is { IsActive: true };

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (ReferenceEquals(e.NewFocus, this) && SelectedItem is not null) FocusSelectedItem(onlyIfStillOnTheList: true);
    }

    /// <summary>Taken as the key comes back from the list: the list has already marked every key
    /// it acted on as handled, and WPF moves focus only once the key is through.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) return;
        e.Handled = true;
    }
}
