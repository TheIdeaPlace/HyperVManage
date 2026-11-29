using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HyperVManage.Models;
using HyperVManage.Services;

namespace HyperVManage.ViewModels;

/// <summary>
/// The VM list and everything that can be done to the selected VM. Dialogs are the window's job:
/// this asks for them through the Request* callbacks and gets plain answers back.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IHyperVService _hyperV;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _reading;

    private readonly ISettingsStore _settingsStore;
    private readonly SettingsData _settings;

    /// <param name="credentials">Where VMs' sign-ins for screenshots are kept; in memory if not given.</param>
    /// <param name="settings">Where the columns and the last location are remembered; in memory if not given.</param>
    public MainViewModel(IHyperVService hyperV, IGuestCredentialStore? credentials = null, ISettingsStore? settings = null)
    {
        _hyperV = hyperV;
        _settingsStore = settings ?? new InMemorySettingsStore();
        _settings = _settingsStore.Load();
        _rowFormat = new VmRowFormat(VmColumns.Set.Defs(VmColumns.Set.Reconcile(_settings.VmListColumns)), _settings.SpeakColumnNames ?? true);
        Screenshots = new ScreenshotTaker(hyperV, credentials ?? new InMemoryCredentialStore());
        Checkpoints.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsCheckpointListEmpty));
            OnPropertyChanged(nameof(CheckpointsListName));
            RefreshCheckpointCommandStates();
        };
    }

    /// <summary>Takes Screenshot's pictures, asking for a VM's sign-in through its AskSignIn.</summary>
    public ScreenshotTaker Screenshots { get; }

    public ObservableCollection<VmInfo> Vms { get; } = [];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsVmSelected))] private VmInfo? _selected;

    /// <summary>A VM is selected, so the checkpoint list has a VM's checkpoints to show, or to say
    /// it's reading or has none: it's a Tab stop then, even while empty.</summary>
    public bool IsVmSelected => Selected is not null;

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private bool _hasLoaded;
    [ObservableProperty] private bool _isEmpty;

    /// <summary>Raised with text a screen reader should speak: an operation finishing or failing.</summary>
    public event Action<string>? Announce;

    /// <summary>Raised when the selected VM left the list (deleted here or elsewhere) and another
    /// was selected in its place. Keyboard focus was on the row that went, so the window moves it
    /// to the new one rather than leaving it nowhere.</summary>
    public event Action? SelectionReplaced;

    // ── Columns and remembered choices ───────────────────────────────────────

    private VmRowFormat _rowFormat;

    /// <summary>The columns the list shows, in order, and whether their names are spoken; every
    /// row's accessible name is made from it, so what's heard is what's on screen.</summary>
    public VmRowFormat RowFormat => _rowFormat;

    /// <summary>Raised when the columns change, for the window to rebuild the list's columns.</summary>
    public event Action? ColumnsChanged;

    /// <summary>Shows these columns, in this order, and saves them. Unknown ids are dropped, and at
    /// least one column always stays.</summary>
    public void ApplyColumns(IEnumerable<string> ids, bool speakNames)
    {
        var shown = VmColumns.Set.Reconcile(ids);
        _rowFormat = new VmRowFormat(VmColumns.Set.Defs(shown), speakNames);
        foreach (var vm in Vms) vm.RowFormat = _rowFormat;
        _settings.VmListColumns = [.. shown];
        _settings.SpeakColumnNames = speakNames;
        SaveSettings();
        ColumnsChanged?.Invoke();
    }

    /// <summary>The widths the user has dragged columns to, by column id.</summary>
    public IReadOnlyDictionary<string, double> ColumnWidths => _settings.VmListColumnWidths ?? [];

    /// <summary>Keeps column widths for next time; saved with the next save, or now if asked.</summary>
    public void RememberColumnWidths(IReadOnlyDictionary<string, double> widths, bool saveNow = false)
    {
        var all = new Dictionary<string, double>(ColumnWidths);
        foreach (var (id, width) in widths)
            if (VmColumns.Set.Find(id) is not null && double.IsFinite(width) && width > 0) all[id] = Math.Round(width);
        _settings.VmListColumnWidths = all;
        if (saveNow) SaveSettings();
    }

    /// <summary>The folder New VM and Clone offer: the one used last, or empty for Hyper-V's default folders.</summary>
    public string VmLocation
    {
        get => _settings.VmLocation ?? "";
        set
        {
            var location = LocationText.Normalize(value);
            if (location == VmLocation) return;
            _settings.VmLocation = location;
            SaveSettings();
        }
    }

    /// <summary>The location to fill in for New VM and Clone: the last one, unless it can't be used
    /// now (its drive is unplugged, say), when it's Hyper-V's default folders rather than a box that
    /// has to be cleared before anything works.</summary>
    public string OfferedLocation => CheckLocation(VmLocation) is null ? VmLocation : "";

    /// <summary>Checks a location; swapped in tests, which can't count on the drives.</summary>
    internal Func<string, string?> CheckLocation { get; set; } = l => NewVmScript.LocationProblem(l);

    /// <summary>A save that fails isn't undone for the session; the next save tries again.</summary>
    internal bool SaveSettings() => _settingsStore.Save(_settings);

    // The window answers these. Null means the user cancelled.
    public Func<VmInfo, string, CloneRequest?>? RequestClone { get; set; }
    public Func<VmInfo, string?>? RequestCheckpointName { get; set; }
    /// <summary>Asked which of the VM's checkpoints to apply, newest first, with the one chosen in
    /// the checkpoint list already chosen, or null to start from the newest.</summary>
    public Func<VmInfo, IReadOnlyList<CheckpointInfo>, CheckpointInfo?, CheckpointChoice?>? RequestCheckpointToApply { get; set; }
    /// <summary>Asked before deleting, with the disk files that would go.</summary>
    public Func<VmInfo, IReadOnlyList<string>, bool>? ConfirmDelete { get; set; }
    public Action<VmInfo>? OpenSettings { get; set; }
    public Action? OpenNewVm { get; set; }
    public Action? OpenNewUbuntuVm { get; set; }
    /// <summary>Shows a picture just taken of the VM's screen.</summary>
    public Action<VmInfo, ScreenPicture>? ShowScreenshot { get; set; }

    public IHyperVService HyperV => _hyperV;

    partial void OnSelectedChanged(VmInfo? oldValue, VmInfo? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnSelectedPropertyChanged;
        if (newValue is not null) newValue.PropertyChanged += OnSelectedPropertyChanged;
        RefreshCommandStates();
        _ = LoadCheckpointsAsync();
    }

    private void OnSelectedPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VmInfo.State) or nameof(VmInfo.IsBusy) or nameof(VmInfo.IpAddresses) or nameof(VmInfo.CheckpointCount))
            RefreshCommandStates();
        // Taken or deleted elsewhere, as the ten-second read shows; or renamed.
        // Or its files were found again, or lost: the list says why it's empty, or can now be read.
        if (e.PropertyName is nameof(VmInfo.CheckpointCount) or nameof(VmInfo.Name)
            || (e.PropertyName is nameof(VmInfo.State) && Selected is { } vm && VmStates.HasFiles(vm.State) == _checkpointsShowFilesMissing))
            _ = LoadCheckpointsAsync();
    }

    private void RefreshCommandStates()
    {
        foreach (var c in new IRelayCommand[] { StartCommand, ShutDownCommand, TurnOffCommand, SaveCommand,
                     PauseCommand, ResumeCommand, RestartCommand, ConnectCommand, OpenConsoleCommand, SaveConnectionFileCommand, ScreenshotCommand,
                     SettingsCommand, CheckpointCommand, ApplyCheckpointCommand, CloneCommand, DeleteCommand })
            c.NotifyCanExecuteChanged();
        RefreshCheckpointCommandStates();
    }

    // ── Loading ──────────────────────────────────────────────────────────────

    /// <summary>Loads the list, then keeps it current every ten seconds until disposed.</summary>
    public async Task StartAsync()
    {
        await RefreshAsync();
        _ = AutoRefreshAsync(_lifetime.Token);
    }

    private async Task AutoRefreshAsync(CancellationToken ct)
    {
        // Started from the UI thread, so each tick resumes there; no dispatcher needed.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                await RefreshAsync(quiet: true);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>F5: the VMs, and the selected one's checkpoints, which the ten-second read
    /// leaves alone unless their number changes.</summary>
    [RelayCommand]
    private async Task Refresh()
    {
        await RefreshAsync();
        await LoadCheckpointsAsync();
    }

    /// <summary>
    /// Reads the VMs and merges them into the list: existing rows are updated in place, new ones
    /// added, gone ones removed. Replacing the list would reset the selection and move a screen
    /// reader back to the top every ten seconds.
    /// </summary>
    /// <param name="mustRead">If a read is already under way, wait for it and then read again,
    /// rather than skipping. After an action the list has to show its result, and a read that
    /// began before the action finished doesn't.</param>
    public async Task RefreshAsync(bool quiet = false, bool mustRead = false)
    {
        if (_reading is { IsCompleted: false })
        {
            if (!mustRead) return;
            await _reading;
        }
        _reading = ReadAsync(quiet);
        await _reading;
    }

    private async Task ReadAsync(bool quiet)
    {
        try
        {
            var fresh = await _hyperV.GetVmsAsync(_lifetime.Token);
            Merge(fresh);
            if (!quiet || StatusText.StartsWith("Couldn't read", StringComparison.Ordinal))
                StatusText = Vms.Count == 1 ? "1 virtual machine." : $"{Vms.Count} virtual machines.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            var text = $"Couldn't read the virtual machines: {ex.Message}";
            // Speak a failure once, not on every ten-second retry.
            if (text != StatusText) { StatusText = text; Announce?.Invoke(text); }
        }
        finally
        {
            HasLoaded = true;
        }
    }

    internal void Merge(IReadOnlyList<VmInfo> fresh)
    {
        var byId = fresh.ToDictionary(v => v.Id);
        var selectedIndex = Selected is null ? -1 : Vms.IndexOf(Selected);
        var selectedGone = Selected is not null && !byId.ContainsKey(Selected.Id);
        for (var i = Vms.Count - 1; i >= 0; i--)
            if (!byId.ContainsKey(Vms[i].Id)) Vms.RemoveAt(i);
        foreach (var vm in fresh)
        {
            var existing = Vms.FirstOrDefault(v => v.Id == vm.Id);
            if (existing is null)
            {
                vm.RowFormat = _rowFormat;
                Vms.Add(vm);
            }
            else existing.UpdateFrom(vm);
        }
        IsEmpty = Vms.Count == 0;
        if (selectedGone)
        {
            // The row that took its place, or the one before it at the end of the list.
            Selected = Vms.Count == 0 ? null : Vms[Math.Clamp(selectedIndex, 0, Vms.Count - 1)];
            SelectionReplaced?.Invoke();
        }
        Selected ??= Vms.FirstOrDefault();
    }

    // ── Actions ──────────────────────────────────────────────────────────────

    private bool Can(Func<string, bool> stateAllows) => Selected is { IsBusy: false } vm && stateAllows(vm.State);

    [RelayCommand(CanExecute = nameof(CanStart))] private Task Start() => Act(VmAction.Start, "Starting", "is running");
    private bool CanStart() => Can(VmStates.CanStart);

    [RelayCommand(CanExecute = nameof(CanShutDown))] private Task ShutDown() => Act(VmAction.ShutDown, "Shutting down", "is off");
    private bool CanShutDown() => Can(VmStates.CanShutDown);

    [RelayCommand(CanExecute = nameof(CanTurnOff))] private Task TurnOff() => Act(VmAction.TurnOff, "Turning off", "is off");
    private bool CanTurnOff() => Can(VmStates.CanTurnOff);

    [RelayCommand(CanExecute = nameof(CanSave))] private Task Save() => Act(VmAction.Save, "Saving", "is saved");
    private bool CanSave() => Can(VmStates.CanSave);

    [RelayCommand(CanExecute = nameof(CanPause))] private Task Pause() => Act(VmAction.Pause, "Pausing", "is paused");
    private bool CanPause() => Can(VmStates.CanPause);

    [RelayCommand(CanExecute = nameof(CanResume))] private Task Resume() => Act(VmAction.Resume, "Resuming", "is running");
    private bool CanResume() => Can(VmStates.CanResume);

    [RelayCommand(CanExecute = nameof(CanRestart))] private Task Restart() => Act(VmAction.Restart, "Restarting", "has restarted");
    private bool CanRestart() => Can(VmStates.CanRestart);

    private Task Act(VmAction action, string doing, string done) =>
        RunAsync(Selected!, $"{doing} {Selected!.Name}.", vm => _hyperV.RunActionAsync(action, vm.Id), vm => $"{vm.Name} {done}.");

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task Connect()
    {
        var vm = Selected!;
        try
        {
            await _hyperV.ConnectAsync(vm);
            StatusText = $"Opening Remote Desktop to {vm.Name}.";
        }
        catch (Exception ex) { Fail(vm, "Couldn't open Remote Desktop", ex); }
    }
    private bool CanConnect() => Can(VmStates.CanConnect);

    [RelayCommand(CanExecute = nameof(CanOpenConsole))]
    private void OpenConsole()
    {
        var vm = Selected!;
        try { _hyperV.OpenConsole(vm); StatusText = $"Opening the console for {vm.Name}."; }
        catch (Exception ex) { Fail(vm, "Couldn't open the console", ex); }
    }
    private bool CanOpenConsole() => Selected is { } vm && VmStates.HasFiles(vm.State);

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task SaveConnectionFile()
    {
        var vm = Selected!;
        try
        {
            var saved = await _hyperV.SaveConnectionFileAsync(vm);
            var name = System.IO.Path.GetFileName(saved.Path);
            StatusText = saved.AlreadyThere
                ? $"{name} on the desktop already connects to {vm.Name}, so it was left as it is."
                : $"Saved {name} on the desktop. Opening it connects to {vm.Name}.";
            Announce?.Invoke(StatusText);
        }
        catch (Exception ex) { Fail(vm, "Couldn't save a connection file", ex); }
    }

    /// <summary>Allowed while the VM is busy: it only looks, and a VM partway through something
    /// is when its screen is most worth seeing.</summary>
    [RelayCommand(CanExecute = nameof(CanScreenshot))]
    private async Task Screenshot()
    {
        var vm = Selected!;
        // From inside the VM it takes a few seconds; say it has started.
        StatusText = $"Taking a picture of {vm.Name}'s screen.";
        Announce?.Invoke(StatusText);
        try
        {
            var picture = await Screenshots.TakeAsync(vm, _lifetime.Token);
            StatusText = (picture.Info is { } info
                    ? $"Took a picture of {info.User}'s {(info.RemoteDesktop ? "Remote Desktop session" : "session")} in {vm.Name}."
                    : $"Took a picture of {vm.Name}'s own screen." + (picture.Note.Length > 0 ? " " + picture.Note : "")) +
                (picture.IsBlank ? $" It's {ScreenPicture.BlankNote}, which usually means the VM's display is asleep or off." : "");
            ShowScreenshot?.Invoke(vm, picture);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(vm, $"Couldn't take a picture of {vm.Name}'s screen", ex); }
    }
    private bool CanScreenshot() => Selected is { } vm && VmStates.CanScreenshot(vm.State);

    [RelayCommand(CanExecute = nameof(CanSettle))]
    private void Settings() => OpenSettings?.Invoke(Selected!);
    private bool CanSettle() => Can(VmStates.IsSettled);

    /// <summary>A settled VM is deleted; one whose files are missing is removed from Hyper-V.</summary>
    private bool CanDelete() => Can(s => VmStates.IsSettled(s) || !VmStates.HasFiles(s));

    [RelayCommand(CanExecute = nameof(CanSettle))]
    private Task Checkpoint()
    {
        var vm = Selected!;
        var name = RequestCheckpointName?.Invoke(vm);
        if (string.IsNullOrWhiteSpace(name)) return Task.CompletedTask;
        return RunAsync(vm, $"Creating checkpoint {name} of {vm.Name}.",
            v => _hyperV.CreateCheckpointAsync(v.Id, name.Trim()), v => $"Checkpoint {name.Trim()} created for {v.Name}.", checkpoints: true);
    }

    [RelayCommand(CanExecute = nameof(CanApplyCheckpoint))]
    private Task ApplyCheckpoint() => ApplyAsync(chosenId: null);

    /// <param name="chosenId">The checkpoint chosen in the list, to start from; null for the newest.</param>
    private async Task ApplyAsync(string? chosenId)
    {
        var vm = Selected!;
        IReadOnlyList<CheckpointInfo> checkpoints;
        // Reading them takes a moment; say so, rather than leaving the key press unanswered.
        StatusText = $"Reading {vm.Name}'s checkpoints.";
        try { checkpoints = await _hyperV.GetCheckpointsAsync(vm.Id, _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Fail(vm, $"Couldn't read {vm.Name}'s checkpoints", ex); return; }
        if (checkpoints.Count == 0)
        {
            StatusText = $"{vm.Name} has no checkpoints.";
            Announce?.Invoke(StatusText);
            return;
        }
        var chosen = chosenId is null ? null : checkpoints.FirstOrDefault(c => c.Id == chosenId);
        if (chosenId is not null && chosen is null)
        {
            StatusText = "That checkpoint no longer exists.";
            Announce?.Invoke(StatusText);
            await LoadCheckpointsAsync();
            return;
        }
        if (RequestCheckpointToApply?.Invoke(vm, checkpoints, chosen) is not { } choice) return;

        var name = choice.Checkpoint.Name;
        var savedAs = choice.SaveCurrentFirst ? $"Before applying {name}, {DateTime.Now:yyyy-MM-dd HH.mm}" : null;
        await RunAsync(vm, $"Applying checkpoint {name} to {vm.Name}.",
            async v =>
            {
                try { await _hyperV.ApplyCheckpointAsync(v.Id, choice.Checkpoint.Id, savedAs); }
                // It may have got partway: say what could already have happened, so nobody has
                // to work it out from the list.
                catch (Exception ex) when (savedAs is not null || VmStates.CanTurnOff(v.State))
                {
                    throw new HyperVException(ex.Message + PartwayNote(v, savedAs));
                }
            },
            v => $"{v.Name} is back at checkpoint {name}, and is {v.StateText.ToLowerInvariant()}." +
                 (savedAs is null ? "" : $" How it was before is kept as checkpoint {savedAs}."), checkpoints: true);
    }

    internal static string PartwayNote(VmInfo vm, string? savedAs) =>
        (savedAs is null ? "" : $" How it was may already be kept as checkpoint {savedAs}.") +
        (VmStates.CanTurnOff(vm.State) ? $" {vm.Name} may already have been turned off." : "");

    /// <summary>Only for a VM with checkpoints, in a settled state.</summary>
    private bool CanApplyCheckpoint() => Can(VmStates.IsSettled) && Selected!.CheckpointCount > 0;

    [RelayCommand(CanExecute = nameof(CanClone))]
    private Task Clone()
    {
        var vm = Selected!;
        if (RequestClone?.Invoke(vm, OfferedLocation) is not { } request) return Task.CompletedTask;
        var name = request.Name.Trim();
        var location = LocationText.Normalize(request.Location);
        if (NewVmScript.NameProblem(name) is { } problem)
        {
            StatusText = problem;
            Announce?.Invoke(problem);
            return Task.CompletedTask;
        }
        VmLocation = location;
        var where = location.Length == 0 ? "" : $" in {NewVmScript.VmFolder(location, name)}";
        return RunAsync(vm, $"Cloning {vm.Name} as {name}{where}. This copies the whole disk and can take several minutes.",
            v => _hyperV.CloneAsync(v.Id, name, location.Length == 0 ? null : location), v => $"{name} is ready, a copy of {v.Name}{where}.");
    }

    /// <summary>Only from off or saved: a copy of a running VM would join the network as a
    /// second machine with the same name.</summary>
    private bool CanClone() => Can(VmStates.CanClone);

    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task Delete()
    {
        var vm = Selected!;
        if (!VmStates.HasFiles(vm.State))
        {
            // No disks to name or delete: only Hyper-V's entry for it goes.
            if (ConfirmDelete?.Invoke(vm, []) != true) return;
            await RunAsync(vm, $"Removing {vm.Name} from Hyper-V.", v => _hyperV.RemoveMissingAsync(v.Id),
                v => $"{v.Name} is removed from Hyper-V. Hyper-V never deletes a VM's disks.");
            return;
        }
        IReadOnlyList<string> disks;
        try { disks = await _hyperV.GetDiskPathsAsync(vm.Id); }
        catch (Exception ex) { Fail(vm, $"Couldn't read {vm.Name}'s disks, so nothing was deleted", ex); return; }
        if (ConfirmDelete?.Invoke(vm, disks) != true) return;

        DeleteResult? result = null;
        await RunAsync(vm, $"Deleting {vm.Name}.", async v => result = await _hyperV.DeleteAsync(v.Id),
            v => DescribeDelete(v.Name, result!));
    }

    internal static string DescribeDelete(string name, DeleteResult r)
    {
        var text = new System.Text.StringBuilder($"{name} is deleted.");
        if (r.Kept.Count > 0) text.Append(" Kept ").Append(string.Join("; ", r.Kept)).Append('.');
        if (r.Failed.Count > 0) text.Append(" Couldn't delete ").Append(string.Join("; ", r.Failed)).Append('.');
        return text.ToString();
    }

    [RelayCommand]
    private void NewVm() => OpenNewVm?.Invoke();

    [RelayCommand]
    private void NewUbuntuVm() => OpenNewUbuntuVm?.Invoke();

    /// <summary>Runs one operation on a VM: marks it busy, says what is happening, then refreshes
    /// and says how it ended. Failures carry Hyper-V's own message.</summary>
    /// <param name="checkpoints">It changes checkpoints: read the list of them again before saying
    /// it's done. A rename, or which one the VM is based on, changes no count for the VM list's
    /// read to notice.</param>
    internal async Task RunAsync(VmInfo vm, string starting, Func<VmInfo, Task> op, Func<VmInfo, string> finished, bool checkpoints = false)
    {
        vm.IsBusy = true;
        StatusText = starting;
        Announce?.Invoke(starting);
        try
        {
            await op(vm);
            vm.IsBusy = false;
            await RefreshAsync(quiet: true, mustRead: true);
            if (checkpoints && ReferenceEquals(vm, Selected)) await LoadCheckpointsAsync();
            var text = finished(vm);
            StatusText = text;
            Announce?.Invoke(text);
        }
        catch (Exception ex)
        {
            vm.IsBusy = false;
            Fail(vm, $"{vm.Name}: that didn't work", ex);
            await RefreshAsync(quiet: true, mustRead: true);
            if (checkpoints && ReferenceEquals(vm, Selected)) await LoadCheckpointsAsync();
        }
    }

    private void Fail(VmInfo vm, string what, Exception ex)
    {
        var text = $"{what}. {ex.Message}";
        StatusText = text;
        Announce?.Invoke(text);
    }

    public void Dispose()
    {
        _checkpointRead?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

/// <summary>The checkpoint to apply, and whether to keep how the VM is now as a checkpoint first.</summary>
public sealed record CheckpointChoice(CheckpointInfo Checkpoint, bool SaveCurrentFirst);

/// <summary>A clone's name, and where to keep it: empty for Hyper-V's default folders.</summary>
public sealed record CloneRequest(string Name, string Location);
