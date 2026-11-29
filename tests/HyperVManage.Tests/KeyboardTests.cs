using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HyperVManage.ViewModels;
using HyperVManage.Views;
using Xunit;

namespace HyperVManage.Tests;

/// <summary>
/// Real keystrokes, through WPF's own input pipeline, at a real window. They need the window to be
/// active, which takes focus from whatever else is on screen, so they only run when
/// HYPERVMANAGE_RUN_INPUT_TESTS=1 is set.
/// </summary>
public static class InputTests
{
    public const string SkipReason = "Keyboard tests take focus; set HYPERVMANAGE_RUN_INPUT_TESTS=1 to run them.";
    public static bool Enabled => Environment.GetEnvironmentVariable("HYPERVMANAGE_RUN_INPUT_TESTS") == "1";
}

[Collection("Wpf")]
public class KeyboardTests
{
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static void Press(Window window, Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        var source = PresentationSource.FromVisual(window)!;
        // Shift+Tab: WPF reads the modifier state from the keyboard device, so it can't be faked
        // here; Shift+Tab is covered by moving focus backwards from the element after the group.
        // One event: the input manager raises the preview and bubbling halves itself. Sending
        // both would press the key twice, and a two-item radio group would cycle straight back.
        InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
        Pump();
        Pump();
    }

    private static (NewVmWindow window, NewVmViewModel vm) Open()
    {
        TestApp.Ensure();
        var vm = new NewVmViewModel([]);
        var window = new NewVmWindow(vm) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        return (window, vm);
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public void NetworkChoice_ArrowsMoveAndChoose_TabLandsOnTheChoiceWithoutChangingIt()
    {
        var (window, vm) = Open();
        try
        {
            var yours = (RadioButton)window.FindName("YourNetworkRadio");
            var hostOnly = (RadioButton)window.FindName("HostOnlyRadio");
            yours.Focus();
            Pump();
            Assert.True(yours.IsKeyboardFocused, "couldn't put focus on the first choice");

            Press(window, Key.Down);
            Assert.True(hostOnly.IsKeyboardFocused, "Down didn't reach the second choice");
            Assert.True(vm.HostOnly);

            Press(window, Key.Up);
            Assert.True(yours.IsKeyboardFocused);
            Assert.True(vm.OnYourNetwork);

            // Tab into the group must land on the choice made and never change it. One test with
            // the arrows above: WPF's Application belongs to the thread that made it, and each
            // StaFact runs on a thread of its own that ends with it.
            vm.HostOnly = true; // the second choice is the one made

            // Forwards, from the field before the group: Location's Choose Folder button.
            ((Button)window.FindName("ChooseFolderButton")).Focus();
            Pump();
            Press(window, Key.Tab);
            Assert.True(hostOnly.IsKeyboardFocused, "Tab didn't land on the chosen radio");
            Assert.True(vm.HostOnly, "Tabbing in changed the choice");

            // Backwards: focus moving in from the check box after the group.
            var after = (CheckBox)((Panel)((GroupBox)LogicalTreeHelper.GetParent(LogicalTreeHelper.GetParent(hostOnly))).Parent)
                .Children.OfType<CheckBox>().First();
            after.Focus();
            Pump();
            after.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Pump();
            Pump();
            Assert.True(hostOnly.IsKeyboardFocused, "Shift+Tab didn't land on the chosen radio");
            Assert.True(vm.HostOnly, "Shift+Tab in changed the choice");
        }
        finally { window.Close(); }
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_TabNeverLandsOnTheMenuBar()
    {
        // The menu bar is reached with Alt or F10, as in any Windows app. Tab stopping on
        // File, VM and Help puts three extra stops between the user and the list.
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var list = (ListView)window.FindName("VmList");
            list.SelectedIndex = 0;
            Pump();
            ((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)).Focus();
            Pump();
            Assert.True(list.IsKeyboardFocusWithin, "couldn't put focus on the list");

            for (var i = 0; i < 6; i++)
            {
                Press(window, Key.Tab);
                var focused = Keyboard.FocusedElement as DependencyObject;
                for (var d = focused; d is not null; d = System.Windows.Media.VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
                {
                    Assert.False(d is Menu, $"Tab {i + 1} landed on the menu bar ({focused})");
                }
            }
        }
        finally { window.Close(); }
    }
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_ArrowsFromTheCheckpointListItself_StayInIt()
    {
        // Ctrl+click can leave no checkpoint chosen, and Tab then lands on the list itself.
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            vm.Selected = vm.Vms.Single(v => v.Name == "Build Agent");
            Pump();
            var list = (ListView)window.FindName("CheckpointList");
            Assert.True(list.Items.Count > 1);
            foreach (var key in new[] { Key.Up, Key.Down })
            {
                list.SelectedItems.Clear();
                Pump();
                list.Focus();
                Pump();
                Press(window, key);
                Assert.True(list.IsKeyboardFocusWithin, $"{key} from the checkpoint list itself moved focus to {Keyboard.FocusedElement}");
            }
        }
        finally { window.Close(); }
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_ArrowsStopAtTheEndsOfTheLists()
    {
        // Up on the first row or Down on the last stays put, as in any Windows list; focus must
        // never wander out to the menu bar or the other list.
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            vm.Selected = vm.Vms.Single(v => v.Name == "Build Agent");
            Pump();
            foreach (var name in new[] { "VmList", "CheckpointList" })
            {
                var list = (ListView)window.FindName(name);
                Assert.True(list.Items.Count > 1, $"{name} needs two rows for this test");
                foreach (var (start, key) in new[] { (0, Key.Up), (list.Items.Count - 1, Key.Down) })
                {
                    list.SelectedIndex = start;
                    Pump();
                    ((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(start)).Focus();
                    Pump();
                    for (var i = 0; i < 2; i++)
                    {
                        Press(window, key);
                        var row = Keyboard.FocusedElement as ListViewItem;
                        Assert.True(row is not null && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(row), list),
                            $"{key} at the end of {name} moved focus to {Keyboard.FocusedElement}");
                        Assert.Equal(start, list.ItemContainerGenerator.IndexFromContainer(row));
                    }
                }
            }
        }
        finally { window.Close(); }
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_ArrowsOnTheOnlyVmStayOnIt()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            while (vm.Vms.Count > 1) vm.Vms.RemoveAt(vm.Vms.Count - 1);
            vm.Selected = vm.Vms[0];
            Pump();
            var list = (ListView)window.FindName("VmList");
            foreach (var key in new[] { Key.Up, Key.Down, Key.Up })
            {
                ((ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0)).Focus();
                Pump();
                Press(window, key);
                Assert.True(Keyboard.FocusedElement is ListViewItem row && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(row), list),
                    $"{key} on the only VM moved focus to {Keyboard.FocusedElement}");
            }
        }
        finally { window.Close(); }
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_ArrowsInEmptyListsStayInThem()
    {
        // With no VMs, focus is on the list itself: no row to stop on, so WPF would move it to
        // the nearest control that way, the menu bar above or the checkpoint list below.
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            vm.Vms.Clear();
            vm.Selected = null;
            Pump();
            foreach (var name in new[] { "VmList", "CheckpointList" })
            {
                var list = (ListView)window.FindName(name);
                Assert.Empty(list.Items);
                foreach (var key in new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End, Key.PageUp, Key.PageDown })
                {
                    list.Focus();
                    Pump();
                    Press(window, key);
                    Assert.True(list.IsKeyboardFocused, $"{key} in the empty {name} moved focus to {Keyboard.FocusedElement}");
                }
            }
        }
        finally { window.Close(); }
    }

    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_TabGoesFromTheVmsToTheirCheckpoints_WhereDeleteDeletesACheckpoint()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var agent = vm.Vms.Single(v => v.Name == "Build Agent");
            vm.Selected = agent;
            Pump();
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(agent)).Focus();
            Pump();

            Press(window, Key.Tab);
            var checkpoints = (ListView)window.FindName("CheckpointList");
            // On the selected row itself, so a screen reader reads the checkpoint, not just the list.
            var row = Assert.IsType<ListViewItem>(Keyboard.FocusedElement);
            Assert.Same(checkpoints, ItemsControl.ItemsControlFromItemContainer(row));
            Assert.Same(vm.Checkpoints[0], row.DataContext);

            var asked = false;
            vm.ConfirmDelete = (_, _) => throw new InvalidOperationException("Delete in the checkpoint list asked to delete the VM");
            vm.ConfirmDeleteCheckpoints = (_, going, _) => { asked = true; return true; };
            // Real input raises the preview half first, which is where the list handles its keys.
            var source = PresentationSource.FromVisual(window)!;
            var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Delete) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            InputManager.Current.ProcessInput(preview);
            if (!preview.Handled) Press(window, Key.Delete);
            for (var i = 0; i < 5 && vm.Checkpoints.Count == 3; i++) Pump();

            Assert.True(asked);
            Assert.Equal(2, vm.Checkpoints.Count);
            Assert.Contains(agent, vm.Vms);
            // Focus moved to the row that took its place, so Delete can be pressed again.
            Assert.True(checkpoints.IsKeyboardFocusWithin, $"focus left the checkpoint list for {Keyboard.FocusedElement}");
        }
        finally { window.Close(); }
    }

    /// <summary>Escape in the VM list leaves the selection where it is, as a native list does.
    /// Found by the 1.0.1 acceptance test: it moved to the first VM.</summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_EscapeInTheVmList_LeavesTheSelectionAlone()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var third = vm.Vms[2];
            vm.Selected = third;
            Pump();
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(third)).Focus();
            Pump();
            string? stack = null;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Selected)) stack ??= Environment.StackTrace; };

            // A real Escape is a key and a character, as is Backspace. The list's type-to-find
            // matched the character against every name: .NET's ICU comparison ignores control
            // characters, so each name "starts with" it, and the first VM was chosen.
            foreach (var (key, text) in new[] { (Key.Escape, "\u001b"), (Key.Back, "\b") })
            {
                Press(window, key);
                TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, Keyboard.FocusedElement, text));
                Pump();
                Assert.True(ReferenceEquals(third, vm.Selected), $"{key} moved the selection to {vm.Selected?.Name}. Stack:\n{stack}");
                Assert.Same(third, Assert.IsType<ListViewItem>(Keyboard.FocusedElement).DataContext);
            }

            // Alt+letter arrives as text with empty Text (its letter in SystemText), and access keys
            // and the menu are read from the TextInput event that follows. It must still come
            // from a row: the first version of the fix stopped it, so Alt+W did nothing there.
            var reachedText = false;
            window.AddHandler(UIElement.TextInputEvent, new TextCompositionEventHandler((_, _) => reachedText = true));
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, Keyboard.FocusedElement, ""));
            Pump();
            Assert.True(reachedText, "An Alt+letter's text event was stopped in the list");

            // A letter still finds a VM by its name, as in a native list.
            TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, Keyboard.FocusedElement, "T"));
            Pump();
            Assert.Equal("Test2", vm.Selected?.Name);
        }
        finally { window.Close(); }
    }

    /// <summary>Both lists are NativeListView now: focus reaching the VM list itself goes on to the
    /// selected row, as it always did for the checkpoint list, and as a native list's focus is
    /// always on an item. Focus reaching the list itself is what this tests: Shift+Tab back from
    /// the checkpoint list goes to the row Tab left from, which WPF remembers, without passing the
    /// list. Once that row has gone, WPF's Shift+Tab lands on the first row rather than the
    /// selected one, as it did before; that's for Kelly to decide.</summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_FocusOnTheVmListItself_GoesToTheSelectedRow()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var agent = vm.Vms.Single(v => v.Name == "Build Agent");
            vm.Selected = agent;
            Pump();

            vms.Focus();
            Pump();
            Pump();
            Assert.Same(agent, Assert.IsType<ListViewItem>(Keyboard.FocusedElement).DataContext);

            // From the checkpoint list too, after it had focus.
            var checkpoints = (ListView)window.FindName("CheckpointList");
            Press(window, Key.Tab);
            Assert.True(checkpoints.IsKeyboardFocusWithin, $"Tab went to {Keyboard.FocusedElement}");
            vms.Focus();
            Pump();
            Pump();
            Assert.Same(agent, Assert.IsType<ListViewItem>(Keyboard.FocusedElement).DataContext);

            // A key pressed before the move happens (a quick Tab on) isn't undone by it.
            vms.Focus();
            checkpoints.Focus();
            Pump();
            Pump();
            Assert.True(checkpoints.IsKeyboardFocusWithin, $"focus was pulled back to {Keyboard.FocusedElement}");
        }
        finally { window.Close(); }
    }

    /// <summary>Deleting the VM whose row has focus puts focus on the row that took its place.</summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_DeletingTheFocusedVm_FocusesTheRowThatTookItsPlace()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var test2 = vm.Vms.Single(v => v.Name == "Test2");
            var index = vm.Vms.IndexOf(test2);
            vm.Selected = test2;
            Pump();
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(test2)).Focus();
            Pump();
            vm.ConfirmDelete = (_, _) => true;

            await vm.DeleteCommand.ExecuteAsync(null);
            for (var i = 0; i < 5; i++) Pump();

            Assert.DoesNotContain(test2, vm.Vms);
            var took = vm.Vms[Math.Min(index, vm.Vms.Count - 1)];
            Assert.Same(took, vm.Selected);
            Assert.Same(took, Assert.IsType<ListViewItem>(Keyboard.FocusedElement).DataContext);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Kelly's report on 1.0.1-test.7: arrow to a VM, press Tab, and sometimes nothing happened,
    /// while Shift+Tab reached the checkpoints. Tab and Shift+Tab between the lists must work every
    /// time, from every VM with checkpoints, however the user got there: so go back and forth
    /// between two such VMs, several times, as he did.
    /// </summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_TabAndShiftTabBetweenTheLists_WorkEveryTime()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero });
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var checkpoints = (ListView)window.FindName("CheckpointList");
            var test2 = vm.Vms.Single(v => v.Name == "Test2");
            var agent = vm.Vms.Single(v => v.Name == "Build Agent");
            Assert.Equal(vm.Vms.IndexOf(test2) + 1, vm.Vms.IndexOf(agent));   // next to each other
            vm.Selected = test2;
            Pump();
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(test2)).Focus();
            for (var i = 0; i < 5; i++) Pump();

            var steps = new List<string>();
            void Settle() { for (var i = 0; i < 6; i++) Pump(); }
            for (var round = 0; round < 4; round++)
            {
                foreach (var (here, key) in new[] { (test2, Key.Down), (agent, Key.Up) })
                {
                    Assert.Same(here, vm.Selected);
                    Press(window, Key.Tab);
                    Settle();
                    var onCheckpoint = Keyboard.FocusedElement is ListViewItem { DataContext: CheckpointRow } r
                        && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(r), checkpoints);
                    steps.Add($"round {round}, {here.Name}: Tab went to {Describe(Keyboard.FocusedElement)}");
                    Assert.True(onCheckpoint, string.Join("\n", steps));

                    // Shift+Tab, as KeyboardNavigation does it (the Shift state can't be faked here).
                    ((UIElement)Keyboard.FocusedElement).MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                    Settle();
                    steps.Add($"round {round}, {here.Name}: Shift+Tab went to {Describe(Keyboard.FocusedElement)}");
                    Assert.True(Keyboard.FocusedElement is ListViewItem { DataContext: HyperVManage.Models.VmInfo v } && ReferenceEquals(v, here),
                        string.Join("\n", steps));

                    // On to the other VM, whose checkpoints replace these.
                    Press(window, key);
                    Settle();
                }
            }
        }
        finally { window.Close(); }

        static string Describe(IInputElement? e) => e switch
        {
            ListViewItem { DataContext: HyperVManage.Models.VmInfo v } => $"VM row {v.Name}",
            ListViewItem { DataContext: CheckpointRow c } => $"checkpoint row {c.Name}",
            FrameworkElement f => $"{f.GetType().Name} '{f.Name}'",
            null => "nothing",
            _ => e.GetType().Name,
        };
    }

    /// <summary>
    /// Kelly's report on 1.0.1-test.7, as it really happened: reading a VM's checkpoints from
    /// Hyper-V takes a second or two, and the list is empty meanwhile. Tab pressed then went round
    /// the window and back to the VM row: "nothing happens". Tab must reach the checkpoint list
    /// while it's being read, and go on to the first checkpoint when it arrives.
    /// </summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_TabWhileTheCheckpointsAreBeingRead_ReachesThem()
    {
        TestApp.Ensure();
        var vm = new MainViewModel(new SlowCheckpoints(TimeSpan.FromMilliseconds(800)));
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        // As the app has it: a read that really takes time carries on on the window's thread. No
        // awaits from here on: their continuations would wait for a pump.
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            var vms = (ListView)window.FindName("VmList");
            var checkpoints = (ListView)window.FindName("CheckpointList");
            var test2 = vm.Vms.Single(v => v.Name == "Test2");
            // Selecting it reads its checkpoints. Waited on this thread, pumping the window's
            // queue: an await of a read that really takes time would carry on on another thread.
            vm.Selected = test2;
            for (var i = 0; i < 40 && vm.Checkpoints.Count == 0; i++) { Thread.Sleep(50); Pump(); }
            Assert.NotEmpty(vm.Checkpoints);
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(test2)).Focus();
            Pump();

            // On to Build Agent, and Tab at once, while its checkpoints are being read.
            Press(window, Key.Down);
            Assert.Equal("Build Agent", vm.Selected?.Name);
            Assert.Empty(vm.Checkpoints);
            Press(window, Key.Tab);
            Assert.True(checkpoints.IsKeyboardFocusWithin,
                $"Tab while reading went to {Keyboard.FocusedElement}; the list is a Tab stop: {checkpoints.IsTabStop}");
            Assert.Equal("Checkpoints of Build Agent. Reading Build Agent's checkpoints.",
                System.Windows.Automation.AutomationProperties.GetName(checkpoints));

            // Shift+Tab from there, still reading, goes back to the VM row; Tab returns to the list.
            checkpoints.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            Pump();
            Assert.True(Keyboard.FocusedElement is ListViewItem { DataContext: HyperVManage.Models.VmInfo { Name: "Build Agent" } },
                $"Shift+Tab from the reading list went to {Keyboard.FocusedElement}");
            Press(window, Key.Tab);
            Assert.Same(checkpoints, Keyboard.FocusedElement);

            // They arrive: on to the selected one, as when it was tabbed to while being read.
            // Waited on this thread, pumping the window's queue.
            for (var i = 0; i < 40 && vm.Checkpoints.Count == 0; i++) { Thread.Sleep(50); Pump(); }
            for (var i = 0; i < 5; i++) Pump();
            Assert.True(Keyboard.FocusedElement is ListViewItem { DataContext: CheckpointRow } r && ReferenceEquals(r.DataContext, checkpoints.SelectedItem),
                $"After they arrived, focus was on {Keyboard.FocusedElement}");

            // On to Win11-RDP, which has none: Tab reaches its empty list and its note.
            Press(window, Key.Tab);   // back round to the VM list
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(vm.Selected)).Focus();
            Pump();
            vm.Selected = vm.Vms.Single(v => v.Name == "Win11-RDP");
            Pump();
            ((ListViewItem)vms.ItemContainerGenerator.ContainerFromItem(vm.Selected)).Focus();
            Pump();
            for (var i = 0; i < 40 && vm.CheckpointsNote.StartsWith("Reading", StringComparison.Ordinal); i++) { Thread.Sleep(50); Pump(); }
            Press(window, Key.Tab);
            Assert.Same(checkpoints, Keyboard.FocusedElement);
            Assert.Equal("Checkpoints of Win11-RDP. Win11-RDP has no checkpoints. Ctrl+K makes one.",
                System.Windows.Automation.AutomationProperties.GetName(checkpoints));

            // The VM goes (the last one, say) while focus is on its empty list: the list stops being
            // a Tab stop, and focus goes back to the VM list rather than being left on it.
            vm.Selected = null;
            for (var i = 0; i < 5; i++) Pump();
            Assert.False(checkpoints.IsTabStop);
            Assert.True(vms.IsKeyboardFocusWithin, $"With no VM selected, focus was left on {Keyboard.FocusedElement}");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
            window.Close();
        }
    }

    /// <summary>Someone on the empty checkpoint list itself is moved onto the first row when rows
    /// arrive.</summary>
    [StaFact(Skip = InputTests.SkipReason, SkipUnless = nameof(InputTests.Enabled), SkipType = typeof(InputTests))]
    public async Task MainWindow_CheckpointsArrivingWhileOnTheEmptyList_FocusTheRow()
    {
        TestApp.Ensure();
        var demo = new HyperVManage.Services.DemoHyperVService { Delay = TimeSpan.Zero };
        var vm = new MainViewModel(demo);
        await vm.RefreshAsync();
        var window = new MainWindow(vm, demo: true) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0 };
        window.Show();
        window.Activate();
        Pump();
        try
        {
            var none = vm.Vms.Single(v => v.Name == "Win11-RDP");   // the demo VM with no checkpoints
            vm.Selected = none;
            await vm.LoadCheckpointsAsync();
            Pump();
            var checkpoints = (ListView)window.FindName("CheckpointList");
            checkpoints.Focus();
            Pump();
            Assert.Same(checkpoints, Keyboard.FocusedElement);

            await demo.CreateCheckpointAsync(none.Id, "Fresh");
            await vm.LoadCheckpointsAsync();
            for (var i = 0; i < 5; i++) Pump();

            var row = Assert.IsType<ListViewItem>(Keyboard.FocusedElement);
            Assert.Equal("Fresh", ((CheckpointRow)row.DataContext).Name);
        }
        finally { window.Close(); }
    }
}
