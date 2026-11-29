using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace HyperVManage.Views;

/// <summary>
/// A ListView whose keyboard focus works as a native Windows list's does, in one place rather
/// than in each window. Where WPF's own ListView differs:
/// <list type="bullet">
/// <item>Where Tab goes, decided once. Tab into a list with rows is WPF's: the row focus last left
/// the list from, as a native list returns to its focused item, or the first row once that row
/// has gone (after the rows were replaced). An empty list isn't a Tab stop in WPF, which left Tab
/// doing nothing while a VM's checkpoints were still being read (Kelly, 1.0.1-test.7):
/// <see cref="IsTabStopWhenEmpty"/> makes it one, focus on the list itself goes on to the selected
/// row once there is one, and when it stops being one while it has focus, focus goes to
/// <see cref="FocusWhenNoLongerATabStop"/>.</item>
/// <item>An arrow or paging key the list can't act on, such as Up with no rows, stays in the list.
/// WPF moves focus on to the nearest control that way: the menu bar above, or another list.</item>
/// <item><see cref="FocusSelectedItem"/> puts focus on the selected row, and
/// <see cref="RefocusIfFocusWasHere"/> and <see cref="RefocusIfOnTheList"/> do so when the rows
/// change under someone who was in the list, as a native list keeps its focus when items go.</item>
/// </list>
/// Keys that aren't text (Escape, Backspace) not moving the selection is TypeToFind, for every
/// list and combo box.
/// </summary>
public class NativeListView : ListView
{
    /// <summary>A Tab stop even with no rows. The checkpoint list sets it while a VM is selected:
    /// its checkpoints may still be on their way (reading them takes a second or two), and Tab
    /// pressed then must reach the list, whose name says it's reading, and go on to the first
    /// checkpoint when they arrive. Not with no VM selected, when there'd be nothing to reach.</summary>
    public static readonly DependencyProperty IsTabStopWhenEmptyProperty = DependencyProperty.Register(
        nameof(IsTabStopWhenEmpty), typeof(bool), typeof(NativeListView),
        new PropertyMetadata(false, (d, _) => ((NativeListView)d).UpdateTabStop()));

    public bool IsTabStopWhenEmpty
    {
        get => (bool)GetValue(IsTabStopWhenEmptyProperty);
        set => SetValue(IsTabStopWhenEmptyProperty, value);
    }

    /// <summary>Where focus goes if the list is empty, has focus, and stops being a Tab stop, as
    /// the checkpoint list does when the last VM goes: otherwise it would be left on an empty list
    /// that Tab can't leave or come back to.</summary>
    public UIElement? FocusWhenNoLongerATabStop { get; set; }

    /// <summary>With rows, the list itself isn't a Tab stop, as WPF has it: Tab lands on a row.</summary>
    private void UpdateTabStop()
    {
        IsTabStop = !HasItems && IsTabStopWhenEmpty;
        if (!IsTabStop && !HasItems && IsKeyboardFocused && FocusWhenNoLongerATabStop is { } elsewhere)
            Dispatcher.BeginInvoke(() => { if (IsKeyboardFocused && !IsTabStop) elsewhere.Focus(); }, DispatcherPriority.Input);
    }

    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        UpdateTabStop();
    }

    protected override void OnItemsSourceChanged(System.Collections.IEnumerable oldValue, System.Collections.IEnumerable newValue)
    {
        base.OnItemsSourceChanged(oldValue, newValue);
        UpdateTabStop();
    }

    /// <summary>Puts keyboard focus on the selected row itself, or the list if none is selected.
    /// After the row is made, if it's scrolled out of view or has only just arrived.</summary>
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
            if (SelectedRow() is null) UpdateLayout();   // rows that have only just arrived
            if (SelectedRow() is { } row) row.Focus();
            else Focus();
        }, DispatcherPriority.Input);
    }

    private ListViewItem? SelectedRow() =>
        SelectedItem is { } item ? ItemContainerGenerator.ContainerFromItem(item) as ListViewItem : null;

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

    /// <summary>Focus coming to the list itself goes on to the selected row once it's there.</summary>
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
