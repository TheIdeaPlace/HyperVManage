using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HyperVManage.Helpers;
using HyperVManage.Models;
using HyperVManage.Services;
using HyperVManage.ViewModels;

namespace HyperVManage.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly bool _demo;
    private NewVmWindow? _newVmWindow;
    /// <summary>The open screenshot viewers, one per VM id.</summary>
    private readonly Dictionary<string, ScreenshotWindow> _screenshots = [];

    private readonly UpdateChecker? _updates;
    /// <summary>The ISOs New Virtual Machine has built from; in demo mode, only until the app closes.</summary>
    private readonly IIsoHistory _isoHistory;
    private readonly IBugReportService? _bugReports;

    /// <param name="updates">Checks for updates at start and from Help; without it, Check for
    /// Updates says it isn't available.</param>
    /// <param name="bugReports">Sends Report a Bug's reports; without it, one that only goes
    /// through the browser is made when asked.</param>
    public MainWindow(MainViewModel vm, bool demo, UpdateChecker? updates = null, IBugReportService? bugReports = null)
    {
        InitializeComponent();
        _vm = vm;
        _demo = demo;
        _updates = updates;
        _bugReports = bugReports;
        _isoHistory = demo ? new InMemoryIsoHistory() : new IsoHistory();
        if (updates is not null)
        {
            updates.Report = text => { _vm.StatusText = text; Announcer.Announce(this, text); };
            updates.Confirm = question => ConfirmWindow.Ask(this, question, "Check for Updates", yesFirst: true);
            updates.Busy = () => _newVmWindow is { IsBuilding: true } || _vm.Vms.Any(v => v.IsBusy);
            updates.OpenPage = Browser.Open;
        }

        // Access keys D, W and N: Help already uses K, B, U and A.
        var downloads = IsoDownloads.ForThisPcFirst(IsoFinder.HostIsArm64);
        IsoMenuThisPc.Header = "_" + downloads[0].Text;
        IsoMenuThisPc.Tag = downloads[0].Page;
        IsoMenuOther.Header = downloads[1].Text.Replace("Download Windows", "Download _Windows");
        IsoMenuOther.Tag = downloads[1].Page;
        var ubuntu = IsoDownloads.UbuntuForThisPc(IsoFinder.HostIsArm64);
        IsoMenuUbuntu.Header = ubuntu.Text.Replace("Ubuntu", "Ubu_ntu");
        IsoMenuUbuntu.Tag = ubuntu.Page;
        DataContext = vm;
        if (demo) Title = "Hyper-V Manage (demo, pretend VMs)";

        vm.Announce += text => Announcer.Announce(this, text);
        vm.RequestClone = (v, location) => CloneWindow.Ask(this, v, location);
        BuildColumns();
        vm.ColumnsChanged += BuildColumns;
        vm.RequestCheckpointName = AskCheckpointName;
        vm.RequestCheckpointToApply = (v, checkpoints, chosen) => ApplyCheckpointWindow.Ask(this, v, checkpoints, chosen);
        vm.RequestCheckpointRename = AskCheckpointRename;
        vm.ConfirmDeleteCheckpoints = (v, going, withLater) => ConfirmWindow.Ask(this,
            MainViewModel.DeleteCheckpointsQuestion(v, going, withLater),
            going.Count == 1 ? "Delete checkpoint" : "Delete checkpoints", warning: true);
        vm.CheckpointSelectionReplaced += () =>
        {
            if (IsActive && (CheckpointList.IsKeyboardFocusWithin || Keyboard.FocusedElement is null || ReferenceEquals(Keyboard.FocusedElement, this)))
                FocusSelectedCheckpoint();
        };
        // Someone who tabbed to the list while it was being read is on the list itself; move them
        // onto the first row when it arrives, so it's read. Nobody else is moved.
        vm.CheckpointsArrived += () =>
        {
            if (IsActive && CheckpointList.IsKeyboardFocused) FocusSelectedCheckpoint();
        };
        vm.ConfirmDelete = AskDelete;
        vm.SelectionReplaced += () =>
        {
            // Only if focus was in the list (on the row that just went) or nowhere at all.
            if (IsActive && (VmList.IsKeyboardFocusWithin || Keyboard.FocusedElement is null || ReferenceEquals(Keyboard.FocusedElement, this)))
                FocusSelectedRow();
        };
        vm.OpenSettings = ShowSettings;
        vm.OpenNewVm = () => ShowNewVm(ubuntu: false);
        vm.OpenNewUbuntuVm = () => ShowNewVm(ubuntu: true);
        vm.ShowScreenshot = ShowScreenshot;
        // Asked from whichever of the app's windows is in front: the list, or a viewer's Take Again.
        // Asked from whichever of the app's windows is in front; the dialog brings itself forward
        // and, when asking again, says why.
        vm.Screenshots.AskSignIn = (v, why, user) => GuestSignInWindow.Ask(
            Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? this, v, why, user ?? DefaultGuestUser);

        Loaded += async (_, _) =>
        {
            await vm.StartAsync();
            FocusSelectedRow();
            // After the list, so its count is heard first; quiet unless there is an update.
            if (!demo && updates is not null) await updates.CheckAtStartAsync();
        };
        Closed += (_, _) =>
        {
            // Widths dragged this session are saved as the app closes.
            vm.RememberColumnWidths(CurrentWidths(), saveNow: true);
            // They have no owner, so they don't go with this window by themselves.
            foreach (var viewer in _screenshots.Values.ToList()) viewer.Close();
            _newVmWindow?.Close();
            vm.Dispose();
        };
    }

    /// <summary>The account New Virtual Machine makes, so the usual answer is already filled in.</summary>
    private const string DefaultGuestUser = "vmuser";

    /// <summary>Called with each New VM and screenshot window just before it is shown. The tests
    /// move them off-screen.</summary>
    internal Action<Window>? Placing { get; set; }

    internal IReadOnlyCollection<ScreenshotWindow> OpenScreenshots => _screenshots.Values;

    internal NewVmWindow? OpenNewVmWindow => _newVmWindow;

    /// <summary>
    /// Shows a window that works alongside this one: New Virtual Machine and the screenshot
    /// viewers. They have no owner, so each is its own window in Alt+Tab and on the taskbar and
    /// this one can come in front of them; an owned window stays in front of its owner and goes
    /// with it in Alt+Tab, which left no way back to the list while a build ran. Closing one
    /// brings the list back, but only if the user was in it: not if they'd moved on.
    /// </summary>
    private void ShowAlongside(Window window)
    {
        window.ShowActivated = IsActive;
        var wasActive = false;
        window.Closing += (_, e) => { if (!e.Cancel) wasActive = window.IsActive; };
        window.Closed += (_, _) =>
        {
            if (!wasActive || !IsLoaded) return;
            Activate();
            FocusSelectedRow();
        };
        if (IsLoaded && WindowState == WindowState.Normal && !double.IsNaN(window.Width) && !double.IsNaN(window.Height))
        {
            // Centred on this window, so it opens on the same monitor; CenterScreen means the
            // primary one. Kept on screen when this window is near an edge.
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = Math.Max(SystemParameters.VirtualScreenLeft, Left + (ActualWidth - window.Width) / 2);
            window.Top = Math.Max(SystemParameters.VirtualScreenTop, Top + (ActualHeight - window.Height) / 2);
        }
        Placing?.Invoke(window);
        window.Show();
    }

    /// <summary>Puts keyboard focus on the selected row itself, not just the list, so arrowing
    /// starts from there and a screen reader reads the VM.</summary>
    private void FocusSelectedRow()
    {
        if (_vm.Selected is null) { VmList.Focus(); return; }
        VmList.ScrollIntoView(_vm.Selected);
        Dispatcher.BeginInvoke(() =>
        {
            if (VmList.ItemContainerGenerator.ContainerFromItem(_vm.Selected) is ListViewItem row) row.Focus();
            else VmList.Focus();
        }, DispatcherPriority.Input);
    }

    /// <summary>
    /// An arrow or paging key a list can't act on, such as Up with no VMs, when focus is on the
    /// empty list itself, is moved on by WPF to the nearest control that way: the menu bar above,
    /// or the other list. Any Windows list keeps them. Taken as the key bubbles up: the list has
    /// already marked every key it acted on as handled, and WPF moves focus only once the key is
    /// through.
    /// </summary>
    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)) return;
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) return;
        e.Handled = true;
    }

    private void VmList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        // Enter connects, the thing you most often want to do with a VM; Delete deletes, after
        // asking. Both only while focus is in the list, so they never fire from a menu.
        if (e.Key == Key.Enter && _vm.ConnectCommand.CanExecute(null))
        {
            _vm.ConnectCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _vm.DeleteCommand.CanExecute(null))
        {
            _vm.DeleteCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Like <see cref="FocusSelectedRow"/>, for the checkpoint list.</summary>
    private void FocusSelectedCheckpoint()
    {
        if (_vm.SelectedCheckpoint is not { } selected) { CheckpointList.Focus(); return; }
        CheckpointList.ScrollIntoView(selected);
        Dispatcher.BeginInvoke(() =>
        {
            if (CheckpointList.ItemContainerGenerator.ContainerFromItem(selected) is ListViewItem row) row.Focus();
            else CheckpointList.Focus();
        }, DispatcherPriority.Input);
    }

    private void CheckpointList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // As in the VM list: only while focus is in the list, so they never fire from a menu.
        var command = (Keyboard.Modifiers, e.Key) switch
        {
            (ModifierKeys.None, Key.Enter) => _vm.ApplySelectedCheckpointCommand,
            (ModifierKeys.None, Key.F2) => _vm.RenameCheckpointCommand,
            (ModifierKeys.None, Key.Delete) => _vm.DeleteCheckpointsCommand,
            (ModifierKeys.Shift, Key.Delete) => _vm.DeleteCheckpointAndLaterCommand,
            _ => (CommunityToolkit.Mvvm.Input.IRelayCommand?)null,
        };
        if (command is null) return;
        // Handled even when it can't run now, so Enter never falls through to anything else; and
        // then it says why, rather than nothing.
        e.Handled = true;
        if (command.CanExecute(null)) command.Execute(null);
        else _vm.ExplainCheckpointAction(command);
    }

    /// <summary>Shift+F10 on a row that has focus but isn't chosen (Ctrl+arrows move focus
    /// alone) chooses it, so the menu acts on the row it was opened on.</summary>
    private void CheckpointRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not ListViewItem { IsSelected: false } row) return;
        CheckpointList.SelectedItems.Clear();
        row.IsSelected = true;
    }

    private void CheckpointList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.SelectedCheckpoints = CheckpointList.SelectedItems.Cast<CheckpointRow>().ToList();

    /// <summary>Tabbing to the list lands on the list itself the first time, or after its rows
    /// were replaced by another VM's: move on to the selected row, so a screen reader reads it
    /// and arrowing starts there.</summary>
    private void CheckpointList_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ReferenceEquals(e.NewFocus, CheckpointList) && _vm.SelectedCheckpoint is not null) FocusSelectedCheckpoint();
    }

    private void CheckpointRow_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.ApplySelectedCheckpointCommand.CanExecute(null)) _vm.ApplySelectedCheckpointCommand.Execute(null);
    }

    private void VmList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.ConnectCommand.CanExecute(null)) _vm.ConnectCommand.Execute(null);
    }

    // ── Columns ──────────────────────────────────────────────────────────────

    /// <summary>Which column each of the list's columns is, for saving widths.</summary>
    private readonly Dictionary<GridViewColumn, string> _columnIds = [];

    private Dictionary<string, double> CurrentWidths() =>
        _columnIds.Where(c => double.IsFinite(c.Key.ActualWidth) && c.Key.ActualWidth > 0)
                  .ToDictionary(c => c.Value, c => c.Key.ActualWidth);

    /// <summary>
    /// Makes the list's columns from View, Columns…, in the order the row's name is read, at the
    /// widths last dragged to. Type-ahead goes by the first column, which is what's read first.
    /// </summary>
    internal void BuildColumns()
    {
        if (_columnIds.Count > 0) _vm.RememberColumnWidths(CurrentWidths());
        VmGrid.Columns.Clear();
        _columnIds.Clear();
        foreach (var c in _vm.RowFormat.Columns)
        {
            var column = new GridViewColumn
            {
                Header = c.Heading,
                Width = _vm.ColumnWidths.TryGetValue(c.Id, out var width) ? width : c.Width,
                DisplayMemberBinding = new System.Windows.Data.Binding(c.Property),
            };
            _columnIds[column] = c.Id;
            VmGrid.Columns.Add(column);
        }
        TextSearch.SetTextPath(VmList, _vm.RowFormat.Columns.FirstOrDefault()?.Property ?? nameof(VmInfo.Name));
    }

    private void Columns_Click(object sender, RoutedEventArgs e)
    {
        var sample = _vm.Selected ?? _vm.Vms.FirstOrDefault();
        var editor = new ColumnsViewModel(VmColumns.Set, _vm.RowFormat.Columns.Select(c => c.Id), _vm.RowFormat.SpeakNames,
            (columns, speak) => sample is null ? "There's no virtual machine to show." : new VmRowFormat(columns, speak).Compose(sample));
        if (ColumnsWindow.Ask(this, editor)) _vm.ApplyColumns(editor.ShownIds, editor.SpeakNames);
        FocusSelectedRow();
    }

    private string? AskCheckpointName(VmInfo vm) =>
        PromptWindow.Ask(this, $"Checkpoint {vm.Name}",
            "Checkpoint name:",
            $"{vm.Name} {DateTime.Now:yyyy-MM-dd HH.mm}",
            "A checkpoint saves the VM as it is now, so you can go back to it later with Apply Checkpoint.");

    private string? AskCheckpointRename(VmInfo vm, CheckpointInfo checkpoint) =>
        PromptWindow.Ask(this, $"Rename checkpoint {checkpoint.Name}",
            "New name:",
            checkpoint.Name,
            $"Only the name changes. {vm.Name} and what the checkpoint kept stay as they are.");

    private bool AskDelete(VmInfo vm, IReadOnlyList<string> disks) =>
        ConfirmWindow.Ask(this, DeleteVmQuestion(vm, disks),
            VmStates.HasFiles(vm.State) ? "Delete virtual machine" : "Remove virtual machine", warning: true);

    /// <summary>
    /// Only what will happen to this VM. A disk another VM turns out to rely on is kept, and the
    /// message after the delete says so; saying it here for every VM read as if it applied.
    /// Turning off is mentioned only for a VM that is on.
    /// </summary>
    internal static string DeleteVmQuestion(VmInfo vm, IReadOnlyList<string> disks)
    {
        if (!VmStates.HasFiles(vm.State))
            // Hyper-V deletes a VM's settings files when it can reach them, and it may not have
            // noticed a drive that's just been plugged back in; so only the disks are promised.
            return $"Remove {vm.Name} from Hyper-V?\n\nHyper-V can't find {vm.Name}'s files, so this removes its entry " +
                "in Hyper-V. Hyper-V never deletes a VM's disks. If the drive it was on is plugged in again, Hyper-V may " +
                $"delete {vm.Name}'s settings files on it, so unplug it first, or wait until {vm.Name} shows as usual and " +
                "use Delete.\n\nThis can't be undone.";
        var what = disks.Count == 0
            ? "This permanently deletes the virtual machine and its checkpoints. It has no disk files."
            : $"This permanently deletes the virtual machine, its checkpoints, and {(disks.Count == 1 ? "this disk file" : "these disk files")}:\n"
              + string.Join("\n", disks);
        var off = VmStates.CanTurnOff(vm.State) ? $"{vm.Name} is {vm.StateText.ToLowerInvariant()}, so it's turned off first. " : "";
        return $"Delete {vm.Name}?\n\n{what}\n\n{off}The desktop connection file {vm.Name}.rdp and its saved sign-in " +
            "are deleted too, if they connect to this VM.\n\nThis can't be undone.";
    }

    private void ShowSettings(VmInfo vm)
    {
        var settingsVm = new VmSettingsViewModel(_vm.HyperV, vm);
        var dialog = new VmSettingsWindow(settingsVm) { Owner = this };
        var saved = dialog.ShowDialog() == true;
        if (saved) _ = _vm.RefreshAsync(quiet: true);
        FocusSelectedRow();
    }

    private void ShowNewVm(bool ubuntu)
    {
        // One at a time, Windows or Ubuntu: the script works on disks and switches that a second
        // run would trip over.
        if (_newVmWindow is not null)
        {
            _newVmWindow.Activate();
            // Said, since it may be the other kind of VM from the one asked for.
            Announcer.Announce(_newVmWindow, $"{_newVmWindow.Title} is already open. One virtual machine is built at a time.");
            return;
        }
        var newVm = new NewVmViewModel(_vm.Vms.Select(v => v.Name), _isoHistory, ubuntu, _vm.OfferedLocation)
        {
            LocationChosen = location => _vm.VmLocation = location,
        };
        if (_demo) newVm.RunScript = Services.DemoNewVmScript.RunAsync;
        else
        {
            newVm.LogFolder = NewVmViewModel.DefaultLogFolder;
            newVm.ReadEditions = Services.WindowsEditions.ReadAsync;
        }
        // async void, as an event handler is: everything in it is caught, so nothing can end the app.
        newVm.Finished += async outcome =>
        {
            try
            {
                await _vm.RefreshAsync(quiet: true, mustRead: true);
                // The sign-in it was built with is the one screenshots need, so it's kept: no asking later.
                // Screenshots of Ubuntu never sign in, so its sign-in isn't kept.
                if (outcome == BuildOutcome.Succeeded && newVm.IsWindows && _vm.Vms.FirstOrDefault(v => v.Name == newVm.VmName.Trim()) is { } made)
                    _vm.Screenshots.Credentials.Save(made.Id, new GuestCredential(newVm.UserName.Trim(), newVm.Password));
            }
            catch (Exception ex)
            {
                _vm.StatusText = $"Couldn't keep the new VM's sign-in for screenshots, so Screenshot will ask for it: {ex.Message}";
                Announcer.Announce(this, _vm.StatusText);
            }
        };
        // Modeless and unowned, so the list stays usable during the 15 to 30 minutes a build takes.
        _newVmWindow = new NewVmWindow(newVm);
        _newVmWindow.Closed += (_, _) => _newVmWindow = null;
        ShowAlongside(_newVmWindow);
    }

    /// <summary>
    /// Opens the viewer for the VM, or, if one is already open, shows the new picture there.
    /// Modeless, so the list stays usable: start a VM, then take its picture again as it boots.
    /// It comes to the front only if this window still is: someone who switched to another app
    /// while the picture was taken keeps their place there.
    /// </summary>
    private void ShowScreenshot(VmInfo vm, ScreenPicture picture)
    {
        if (_screenshots.TryGetValue(vm.Id, out var open))
        {
            open.ViewModel.Show(picture);
            if (IsActive) open.Activate();
            return;
        }
        var window = new ScreenshotWindow(new ScreenshotViewModel(_vm.Screenshots, vm, picture));
        _screenshots[vm.Id] = window;
        window.Closed += (_, _) => _screenshots.Remove(vm.Id);
        ShowAlongside(window);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing the app would end a build without its cleanup and without asking. Send the user
        // to the build's own window, which asks and then cleans up properly.
        if (_newVmWindow is { IsBuilding: true } building)
        {
            e.Cancel = true;
            building.Activate();
            Announcer.Announce(building, "A virtual machine is still being built. Close this window to stop it first, or wait for it to finish.");
            return;
        }
        base.OnClosing(e);
    }

    private void Shortcuts_Click(object sender, RoutedEventArgs e) => new ShortcutsWindow { Owner = this }.ShowDialog();

    private void IsoMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem { Tag: Uri page }) return;
        try
        {
            HyperVManage.Services.IsoDownloads.Open(page);
            Announcer.Announce(this, ReferenceEquals(sender, IsoMenuUbuntu)
                ? "Opening Ubuntu's download folder in your browser. New Ubuntu Virtual Machine downloads Ubuntu itself, " +
                  "but uses the newest desktop ISO, ending in desktop-" + (IsoFinder.HostIsArm64 ? "arm64" : "amd64") +
                  ".iso, from your Downloads folder instead, if it keeps the name it downloads with."
                : "Opening the download page in your browser.");
        }
        catch (Exception ex) { Announcer.Announce(this, $"Couldn't open the download page: {ex.Message}"); }
    }

    private void ReportBug_Click(object sender, RoutedEventArgs e)
    {
        var service = _bugReports ?? new BugReportService(_demo, installed: false);
        try { ReportBugWindow.Show(this, new ReportBugViewModel(service)); }
        finally { if (_bugReports is null) ((IDisposable)service).Dispose(); }
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        // async void, as an event handler is: UpdateChecker never throws, but nothing here may end the app.
        try
        {
            if (_updates is null) Announcer.Announce(this, "Checking for updates isn't available in this window.");
            else await _updates.CheckNowAsync();
        }
        catch (Exception ex)
        {
            _vm.StatusText = $"Couldn't check for updates. {ex.Message}";
            Announcer.Announce(this, _vm.StatusText);
        }
    }

    internal static string AppVersion => AppInfo.Version;

    private void About_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this,
            $"Hyper-V Manage {AppVersion}\n\nManages Hyper-V virtual machines, and builds new Windows VMs ready for Remote Desktop " +
            "with New-HyperVRdpVM.ps1. Everything it does goes through Hyper-V's own PowerShell commands.",
            "About Hyper-V Manage", MessageBoxButton.OK, MessageBoxImage.Information);
}
