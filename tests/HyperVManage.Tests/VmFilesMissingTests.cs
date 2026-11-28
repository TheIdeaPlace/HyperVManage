using HyperVManage.Models;
using HyperVManage.Services;
using HyperVManage.ViewModels;
using Xunit;

namespace HyperVManage.Tests;

/// <summary>A VM whose files are on a drive that's been unplugged. Get-VM reports an error for it
/// and still lists the others; that error used to hide every VM.</summary>
public class VmFilesMissingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string GoodId = "373460f7-d2a3-4b9d-abac-f63a50ed6f2b";
    private const string LostId = "265d9d8c-9151-4c81-805a-5213ce483801";

    /// <summary>Get-VM as Hyper-V runs it with a VM whose files are gone: one error, written the
    /// way the real cmdlet writes it (non-terminating), then the VMs it could read.</summary>
    private static string Stubs(bool error, bool lostVmRegistered, bool cimMayBeRead = true) => $$"""
        function Get-VM {
            [CmdletBinding()] param()
            {{(error ? "Write-Error -Message 'Hyper-V encountered an error trying to access an object on computer ''PC'' because the object was not found.' -Category ObjectNotFound" : "")}}
            [pscustomobject]@{
                Id = [guid]'{{GoodId}}'; Name = 'ClaudeTesting'; State = 'Running'; ProcessorCount = 2
                MemoryStartup = 4GB; MemoryAssigned = 4GB; DynamicMemoryEnabled = $false; Uptime = [timespan]::FromMinutes(5)
                AutomaticStartAction = 'Nothing'; AutomaticCheckpointsEnabled = $false; NetworkAdapters = @(); Generation = 2
                Path = 'C:\VMs'; HardDrives = @()
            }
        }
        function Get-VMSnapshot { param($VM, $ErrorAction) }
        function Get-CimInstance {
            param($Namespace, $ClassName)
            {{(cimMayBeRead ? "" : "throw 'Get-CimInstance was called with no error to explain.'")}}
            [pscustomobject]@{ Name = 'PC'; ElementName = 'PC' }
            [pscustomobject]@{ Name = '{{GoodId.ToUpperInvariant()}}'; ElementName = 'ClaudeTesting' }
            {{(lostVmRegistered ? $"[pscustomobject]@{{ Name = '{LostId.ToUpperInvariant()}'; ElementName = 'toybox' }}" : "")}}
        }

        """;

    /// <summary>Run through the app's own runner, with its ErrorActionPreference Stop, as the
    /// list is read.</summary>
    private static async Task<IReadOnlyList<VmInfo>> List(string stubs) =>
        PowerShellHyperVService.ParseVms(await PowerShellRunner.RunAsync(stubs + PowerShellHyperVService.ListScript, Ct));

    [Fact]
    public async Task AVmWhoseFilesAreGone_IsListedByName_AndTheOthersStillShow()
    {
        var vms = await List(Stubs(error: true, lostVmRegistered: true));
        Assert.Equal(2, vms.Count);
        Assert.Equal(GoodId, vms[0].Id);
        Assert.Equal("Running", vms[0].State);
        Assert.Equal(LostId, vms[1].Id);   // the same form as Get-VM's ids, so a refresh matches it
        Assert.Equal("toybox", vms[1].Name);
        Assert.Equal(VmStates.FilesMissing, vms[1].State);
        Assert.Equal("Files not found", vms[1].StateText);
    }

    [Fact]
    public async Task AnErrorNoMissingVmExplains_StillFailsTheRead()
    {
        var ex = await Assert.ThrowsAsync<HyperVException>(() => List(Stubs(error: true, lostVmRegistered: false)));
        Assert.Contains("object was not found", ex.Message);
    }

    [Fact]
    public async Task WithNoErrors_OnlyGetVmIsAsked()
    {
        var vms = await List(Stubs(error: false, lostVmRegistered: true, cimMayBeRead: false));
        Assert.Equal(GoodId, Assert.Single(vms).Id);
    }

    [Fact]
    public void NothingCanBeDoneToIt()
    {
        const string s = VmStates.FilesMissing;
        Assert.False(VmStates.HasFiles(s));
        Assert.False(VmStates.CanStart(s) || VmStates.CanShutDown(s) || VmStates.CanTurnOff(s) || VmStates.CanSave(s)
            || VmStates.CanPause(s) || VmStates.CanResume(s) || VmStates.CanRestart(s) || VmStates.CanConnect(s)
            || VmStates.CanScreenshot(s) || VmStates.IsSettled(s) || VmStates.CanClone(s) || VmStates.CanChangeHardware(s));
        Assert.True(VmStates.HasFiles("Off"));
    }

    [Fact]
    public async Task SelectingIt_TurnsOffEveryCommand_AndTheCheckpointListSaysWhy_ThenItComesBack()
    {
        var service = new LostDrive();
        var vm = new MainViewModel(service);
        await vm.RefreshAsync();
        Assert.Equal("4 virtual machines.", vm.StatusText);
        vm.Selected = vm.Vms.Single(v => v.Name == "toybox");
        await vm.LoadCheckpointsAsync();

        foreach (var c in new CommunityToolkit.Mvvm.Input.IRelayCommand[] { vm.StartCommand, vm.ShutDownCommand, vm.TurnOffCommand,
                     vm.SaveCommand, vm.PauseCommand, vm.ResumeCommand, vm.RestartCommand, vm.ConnectCommand, vm.OpenConsoleCommand,
                     vm.SaveConnectionFileCommand, vm.ScreenshotCommand, vm.SettingsCommand, vm.CheckpointCommand,
                     vm.ApplyCheckpointCommand, vm.CloneCommand, vm.DeleteCommand })
            Assert.False(c.CanExecute(null));
        Assert.Contains("Files not found", vm.Selected!.AccessibleName);
        Assert.Equal(0, service.CheckpointReads);
        Assert.Equal("Checkpoints of toybox. Hyper-V can't find toybox's files. If they're on a drive that's unplugged, plug it back in.",
            vm.CheckpointsListName);

        // The drive is plugged back in: the next read finds it, and its checkpoints are read.
        service.Lost = false;
        await vm.RefreshAsync();
        Assert.Equal("Off", vm.Selected.State);
        Assert.True(vm.StartCommand.CanExecute(null));
        await WaitFor(() => service.CheckpointReads > 0 && vm.CheckpointsNote.Length > 0);
        Assert.Equal("toybox has no checkpoints. Ctrl+K makes one.", vm.CheckpointsNote);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20, Ct);
        Assert.True(condition());
    }

    /// <summary>The demo's VMs, and toybox, whose files go missing and come back.</summary>
    private sealed class LostDrive : IHyperVService
    {
        private readonly DemoHyperVService _demo = new() { Delay = TimeSpan.Zero };
        public bool Lost { get; set; } = true;
        public int CheckpointReads { get; private set; }

        public async Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default)
        {
            var list = (await _demo.GetVmsAsync(ct)).ToList();
            list.Add(Lost ? new VmInfo(LostId) { Name = "toybox", State = VmStates.FilesMissing }
                          : new VmInfo(LostId) { Name = "toybox", State = "Off", ProcessorCount = 2, MemoryStartupMB = 4096 });
            return list;
        }

        public Task<IReadOnlyList<CheckpointInfo>> GetCheckpointsAsync(string vmId, CancellationToken ct = default)
        {
            if (vmId != LostId) return _demo.GetCheckpointsAsync(vmId, ct);
            CheckpointReads++;
            return Lost ? throw new HyperVException("Hyper-V encountered an error trying to access an object.")
                        : Task.FromResult<IReadOnlyList<CheckpointInfo>>([]);
        }

        public Task<IReadOnlyList<SwitchInfo>> GetSwitchesAsync(CancellationToken ct = default) => _demo.GetSwitchesAsync(ct);
        public Task RunActionAsync(VmAction action, string vmId, CancellationToken ct = default) => _demo.RunActionAsync(action, vmId, ct);
        public Task ApplySettingsAsync(string vmId, VmSettings current, VmSettings wanted, CancellationToken ct = default) => _demo.ApplySettingsAsync(vmId, current, wanted, ct);
        public Task CreateCheckpointAsync(string vmId, string checkpointName, CancellationToken ct = default) => _demo.CreateCheckpointAsync(vmId, checkpointName, ct);
        public Task ApplyCheckpointAsync(string vmId, string checkpointId, string? saveCurrentAs, CancellationToken ct = default) => _demo.ApplyCheckpointAsync(vmId, checkpointId, saveCurrentAs, ct);
        public Task DeleteCheckpointsAsync(string vmId, IReadOnlyList<string> checkpointIds, bool includeLater, CancellationToken ct = default) => _demo.DeleteCheckpointsAsync(vmId, checkpointIds, includeLater, ct);
        public Task RenameCheckpointAsync(string vmId, string checkpointId, string newName, CancellationToken ct = default) => _demo.RenameCheckpointAsync(vmId, checkpointId, newName, ct);
        public Task CloneAsync(string vmId, string newName, string? location = null, CancellationToken ct = default) => _demo.CloneAsync(vmId, newName, location, ct);
        public Task<IReadOnlyList<string>> GetDiskPathsAsync(string vmId, CancellationToken ct = default) => _demo.GetDiskPathsAsync(vmId, ct);
        public Task<DeleteResult> DeleteAsync(string vmId, CancellationToken ct = default) => _demo.DeleteAsync(vmId, ct);
        public Task<string> CreateExternalSwitchAsync(CancellationToken ct = default) => _demo.CreateExternalSwitchAsync(ct);
        public Task<ScreenPicture> TakeScreenshotAsync(string vmId, CancellationToken ct = default) => _demo.TakeScreenshotAsync(vmId, ct);
        public Task<SessionScreenshot> TakeSessionScreenshotAsync(string vmId, GuestCredential credential, CancellationToken ct = default) => _demo.TakeSessionScreenshotAsync(vmId, credential, ct);
        public Task ConnectAsync(VmInfo vm, CancellationToken ct = default) => _demo.ConnectAsync(vm, ct);
        public void OpenConsole(VmInfo vm) => _demo.OpenConsole(vm);
        public Task<SavedConnection> SaveConnectionFileAsync(VmInfo vm, CancellationToken ct = default) => _demo.SaveConnectionFileAsync(vm, ct);
    }
}
