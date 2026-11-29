using System.IO;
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
    /// <summary>A VM Get-VM never shows, as WSL's and Windows Sandbox's are: it has settings.</summary>
    private const string HiddenId = "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0";
    /// <summary>One Get-VM never shows that may have no settings in WMI: it's running, as they only are.</summary>
    private const string SandboxId = "1a2b3c4d-5e6f-7081-92a3-b4c5d6e7f809";

    /// <summary>Get-VM as Hyper-V runs it with a VM whose files are gone: one error, written the
    /// way the real cmdlet writes it (non-terminating), then the VMs it could read. WMI as this PC
    /// showed it: every VM in Msvm_ComputerSystem, named with its id in upper case, and settings
    /// for each but the lost one.</summary>
    private static string Stubs(bool error, bool lostVmRegistered, bool cimMayBeRead = true, bool cimFails = false) => $$"""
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
            param($Namespace, $ClassName, $Filter)
            {{(cimMayBeRead ? "" : "throw 'Get-CimInstance was called with no error to explain.'")}}
            {{(cimFails ? "throw 'Access denied'" : "")}}
            if ($ClassName -eq 'Msvm_VirtualSystemSettingData') {
                [pscustomobject]@{ VirtualSystemIdentifier = '{{GoodId.ToUpperInvariant()}}' }
                [pscustomobject]@{ VirtualSystemIdentifier = '{{HiddenId.ToUpperInvariant()}}' }
                return
            }
            [pscustomobject]@{ Name = 'PC'; ElementName = 'PC' }
            [pscustomobject]@{ Name = '{{GoodId.ToUpperInvariant()}}'; ElementName = 'ClaudeTesting'; EnabledState = 2 }
            [pscustomobject]@{ Name = '{{HiddenId.ToUpperInvariant()}}'; ElementName = 'WSL'; EnabledState = 2 }
            [pscustomobject]@{ Name = '{{SandboxId.ToUpperInvariant()}}'; ElementName = 'Sandbox'; EnabledState = 2 }
            {{(lostVmRegistered ? $"[pscustomobject]@{{ Name = '{LostId.ToUpperInvariant()}'; ElementName = 'toybox'; EnabledState = 6 }}" : "")}}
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
        Assert.Equal(2, vms.Count);   // not WSL's, which has settings Get-VM doesn't show, nor a running one with none
        Assert.Equal(GoodId, vms[0].Id);
        Assert.Equal("Running", vms[0].State);
        Assert.Equal(LostId, vms[1].Id);   // the same form as Get-VM's ids, so a refresh matches it
        Assert.Equal("toybox", vms[1].Name);
        Assert.Equal(VmStates.FilesMissing, vms[1].State);
        Assert.Equal("Files not found", vms[1].StateText);
    }

    /// <summary>Right after its drive goes, before Hyper-V's service restarts, Get-VM still lists
    /// the VM, as OffCritical, as the 1.0.1 acceptance test and a test VM showed.</summary>
    [Fact]
    public async Task AVmHyperVShowsAsOffCritical_IsFilesNotFound()
    {
        var vms = await List($$"""
            function Get-VM {
                [CmdletBinding()] param()
                [pscustomobject]@{
                    Id = [guid]'{{LostId}}'; Name = 'toybox'; State = 'OffCritical'; ProcessorCount = 1
                    MemoryStartup = 512MB; MemoryAssigned = 0; DynamicMemoryEnabled = $false; Uptime = [timespan]::Zero
                    AutomaticStartAction = 'Nothing'; AutomaticCheckpointsEnabled = $false; NetworkAdapters = @(); Generation = 2
                    Path = 'D:\VMs'; HardDrives = @()
                }
            }
            function Get-VMSnapshot { param($VM, $ErrorAction) }

            """);
        var toybox = Assert.Single(vms);
        Assert.Equal(VmStates.FilesMissing, toybox.State);
        Assert.Equal("Files not found", toybox.StateText);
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
    public async Task IfWmiCantBeReadEither_HyperVsOwnErrorIsShown()
    {
        var ex = await Assert.ThrowsAsync<HyperVException>(() => List(Stubs(error: true, lostVmRegistered: true, cimFails: true)));
        Assert.Contains("object was not found", ex.Message);
        Assert.DoesNotContain("Access denied", ex.Message);
    }

    /// <summary>Every script that walks all the VMs: with one VM's files missing, a bare Get-VM
    /// throws under the runner's Stop, which made Delete fail halfway (after turning the VM off
    /// and removing its checkpoints), and Clone and New VM fail outright.</summary>
    [Fact]
    public void EveryScriptThatListsAllVms_KeepsGoingPastOneWhoseFilesAreMissing()
    {
        var scripts = new Dictionary<string, string>
        {
            ["list"] = PowerShellHyperVService.ListScript,
            ["clone"] = PowerShellHyperVService.BuildCloneScript(GoodId, "Copy"),
            ["delete"] = PowerShellHyperVService.BuildDeleteScript(GoodId),
            ["new VM precheck"] = NewVmScript.BuildPrecheckScript("Lab", "", @"D:\Hyper-V"),
            ["new VM cleanup"] = NewVmScript.BuildCleanupScript("Lab", "", @"D:\Lab.vhdx", ownFolder: @"D:\Lab"),
            ["New-HyperVRdpVM.ps1"] = NewVmScript.ScriptText(),
        };
        var checkedCalls = 0;
        foreach (var (what, script) in scripts)
        {
            var code = string.Join("\n", script.Split('\n').Where(l => !l.TrimStart().StartsWith('#')));
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(code, @"Get-VM(?![-\w])(?! -Id\b)(?! -Name\b)[^\r\n|)]*"))
            {
                Assert.True(m.Value.Contains("-ErrorAction SilentlyContinue"), $"{what}: {m.Value}");
                checkedCalls++;
            }
        }
        Assert.True(checkedCalls >= 7, $"Only {checkedCalls} calls were found; the pattern no longer finds them.");
    }

    [Fact]
    public async Task Delete_WithAVmWhoseFilesAreMissing_KeepsTheDiskItsDisksAreBasedOn()
    {
        var script = PowerShellHyperVService.BuildDeleteScript(GoodId);
        var start = script.IndexOf("$inUse = @{}", StringComparison.Ordinal);
        var end = script.IndexOf("$deleted = @()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "The delete script's in-use check wasn't found.");
        var said = await UbuntuBuildTests.RunPsForTests($$"""
            $ErrorActionPreference = 'Stop'
            function Get-VM { [CmdletBinding()] param() Write-Error 'The object was not found.' -Category ObjectNotFound }
            function Get-VMHardDiskDrive { [CmdletBinding()] param($VM) [pscustomobject]@{ Path = 'D:\Lab\child.vhdx' } }
            function Get-VHD { param($Path, $ErrorAction) }
            $vm = [pscustomobject]@{ Id = 'me' }
            $disks = @('D:\Lab\child.vhdx', 'D:\Base\parent.vhdx')
            {{script[start..end]}}
            $disks | ForEach-Object { "$_=$($inUse[$_.ToLowerInvariant()])" }

            """);
        Assert.Contains(@"D:\Lab\child.vhdx=" + "\r\n", said);   // its own: deleted as before
        Assert.Contains(@"D:\Base\parent.vhdx=which a VM whose files can't be found may use", said);
    }

    /// <summary>Right after its drive goes, Get-VM still lists the other VM, as OffCritical, with
    /// no error, and gives its disk's old path; but the disk can't be read, so nor can the parent
    /// it may share. Seen in a test VM.</summary>
    [Fact]
    public async Task Delete_WithAnOffCriticalVm_KeepsTheDiskItsDisksAreBasedOn()
    {
        var script = PowerShellHyperVService.BuildDeleteScript(GoodId);
        var start = script.IndexOf("$inUse = @{}", StringComparison.Ordinal);
        var end = script.IndexOf("$deleted = @()", StringComparison.Ordinal);
        var said = await UbuntuBuildTests.RunPsForTests($$"""
            $ErrorActionPreference = 'Stop'
            function Get-VM { [CmdletBinding()] param() [pscustomobject]@{ Id = 'lost'; Name = 'toybox'; State = 'OffCritical' } }
            function Get-VMHardDiskDrive {
                [CmdletBinding()] param($VM)
                [pscustomobject]@{ Path = $(if ($VM.Id -eq 'lost') { 'E:\toybox\toybox.vhdx' } else { 'D:\Lab\child.vhdx' }) }
            }
            function Get-VHD { param($Path, $ErrorAction) }
            $vm = [pscustomobject]@{ Id = 'me' }
            $disks = @('D:\Lab\child.vhdx', 'D:\Base\parent.vhdx')
            {{script[start..end]}}
            $disks | ForEach-Object { "$_=$($inUse[$_.ToLowerInvariant()])" }

            """);
        Assert.Matches(@"D:\\Lab\\child\.vhdx=\r?\n", said);   // its own: deleted as before
        Assert.Contains(@"D:\Base\parent.vhdx=which a VM whose files can't be found may use", said);
    }

    private static string RemoveStubs(bool readable, int returnValue = 0, int jobState = 7, bool settings = false, int enabledState = 6, bool critical = false, string configFolder = "") => $$"""
        function Get-CimInstance {
            param($Namespace, $ClassName, $Filter)
            switch ($ClassName) {
                'Msvm_ComputerSystem' { if ($Filter -eq "Name='{{LostId.ToUpperInvariant()}}'") { [pscustomobject]@{ ElementName = 'toybox'; EnabledState = {{enabledState}} } } }
                'Msvm_VirtualSystemSettingData' { {{(settings ? "[pscustomobject]@{ VirtualSystemIdentifier = 'x' }" : "")}} }
                'Msvm_VirtualSystemManagementService' { [pscustomobject]@{ Name = 'vsms' } }
                'Msvm_ConcreteJob' { [pscustomobject]@{ JobState = {{jobState}}; ErrorDescription = 'The job failed.' } }
            }
        }
        function Get-VM { [CmdletBinding()] param($Id) {{(critical ? $"[pscustomobject]@{{ Name = 'toybox'; State = 'OffCritical'; ConfigurationLocation = '{configFolder}' }}" : readable ? "[pscustomobject]@{ Name = 'toybox'; State = 'Off' }" : "Write-Error 'The object was not found.' -Category ObjectNotFound")}} }
        function Remove-VM { param($VM, [switch]$Force) [Console]::Out.WriteLine("called Remove-VM on $($VM.Name)") }
        function Invoke-CimMethod {
            param($InputObject, $MethodName, $Arguments)
            [Console]::Out.WriteLine("called $MethodName on $($Arguments.AffectedSystem.ElementName)")
            [pscustomobject]@{ ReturnValue = {{returnValue}}; Job = [pscustomobject]@{ InstanceID = 'job-1' } }
        }

        """;

    [Fact]
    public async Task RemoveMissing_DestroysOnlyHyperVsEntry()
    {
        var said = await PowerShellRunner.RunAsync(RemoveStubs(readable: false) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct);
        Assert.Contains("called DestroySystem on toybox", said);
        // Started as a job that finishes: fine. One that fails: its own words.
        await PowerShellRunner.RunAsync(RemoveStubs(readable: false, returnValue: 4096) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct);
        var failed = await Assert.ThrowsAsync<HyperVException>(() =>
            PowerShellRunner.RunAsync(RemoveStubs(readable: false, returnValue: 4096, jobState: 10) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
        Assert.Contains("The job failed.", failed.Message);
        var refused = await Assert.ThrowsAsync<HyperVException>(() =>
            PowerShellRunner.RunAsync(RemoveStubs(readable: false, returnValue: 32775) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
        Assert.Contains("couldn't remove toybox (error 32775)", refused.Message);
    }

    /// <summary>Before Hyper-V's service restarts, it still lists the VM (OffCritical), so
    /// Remove-VM removes it; in a test VM, every file stayed on the drive.</summary>
    [Fact]
    public async Task RemoveMissing_WhileHyperVStillListsItAsOffCritical_UsesRemoveVm()
    {
        var said = await PowerShellRunner.RunAsync(RemoveStubs(readable: true, critical: true, settings: true, enabledState: 3) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct);
        Assert.Contains("called Remove-VM on toybox", said);
        Assert.DoesNotContain("DestroySystem", said);

        // As it really is: its folder is on a drive letter that no longer exists. Join-Path and
        // Test-Path under Stop both throw "Cannot find drive" for that; the test VM showed it.
        var gone = Enumerable.Range('D', 23).Select(c => (char)c)
            .First(c => !DriveInfo.GetDrives().Any(d => char.ToUpperInvariant(d.Name[0]) == c));
        said = await PowerShellRunner.RunAsync(RemoveStubs(readable: true, critical: true, settings: true, enabledState: 3,
            configFolder: $@"{gone}:\VMs\toybox") + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct);
        Assert.Contains("called Remove-VM on toybox", said);
    }

    /// <summary>It stays OffCritical for a while after its drive comes back, when Remove-VM could
    /// reach its settings files and delete them.</summary>
    [Fact]
    public async Task RemoveMissing_OffCriticalButItsSettingsFileIsBack_IsRefused()
    {
        var folder = Directory.CreateTempSubdirectory("hvm-config-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "Virtual Machines"));
            File.WriteAllText(Path.Combine(folder, "Virtual Machines", LostId.ToUpperInvariant() + ".vmcx"), "");
            var ex = await Assert.ThrowsAsync<HyperVException>(() => PowerShellRunner.RunAsync(
                RemoveStubs(readable: true, critical: true, settings: true, enabledState: 3, configFolder: folder) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
            Assert.Contains("Hyper-V can find toybox's files again, so it wasn't removed.", ex.Message);
            Assert.DoesNotContain("called Remove-VM", ex.Message);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RemoveMissing_IsRefused_OnceItsFilesAreBack()
    {
        var ex = await Assert.ThrowsAsync<HyperVException>(() =>
            PowerShellRunner.RunAsync(RemoveStubs(readable: true) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
        Assert.Contains("Hyper-V can find toybox's files again, so it wasn't removed.", ex.Message);
        // Settings back, though Get-VM can't read it yet: Hyper-V is loading it again.
        ex = await Assert.ThrowsAsync<HyperVException>(() =>
            PowerShellRunner.RunAsync(RemoveStubs(readable: false, settings: true) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
        Assert.Contains("Hyper-V can find toybox's files again, so it wasn't removed.", ex.Message);
        // Running: never one whose files are missing, and perhaps WSL's or Sandbox's.
        ex = await Assert.ThrowsAsync<HyperVException>(() =>
            PowerShellRunner.RunAsync(RemoveStubs(readable: false, enabledState: 2) + PowerShellHyperVService.BuildRemoveMissingScript(LostId), Ct));
        Assert.Contains("doesn't show toybox as a VM whose files are missing", ex.Message);
        Assert.DoesNotContain("called DestroySystem", ex.Message);
        Assert.Throws<FormatException>(() => PowerShellHyperVService.BuildRemoveMissingScript("x' OR 1=1"));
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
                     vm.ApplyCheckpointCommand, vm.CloneCommand })
            Assert.False(c.CanExecute(null));
        Assert.True(vm.DeleteCommand.CanExecute(null));   // removes it from Hyper-V
        Assert.Contains("Files not found", vm.Selected!.AccessibleName);
        Assert.Equal("", vm.Selected.CheckpointsText);   // not "No checkpoints": they can't be counted
        Assert.Equal("Hyper-V can't find toybox's files. If they're on a drive that's unplugged, plug it back in. It comes back by itself, within about half a minute.",
            vm.CheckpointActionUnavailable(vm.DeleteCheckpointsCommand));
        Assert.Equal(0, service.CheckpointReads);
        Assert.Equal("Checkpoints of toybox. Hyper-V can't find toybox's files. If they're on a drive that's unplugged, plug it back in. It comes back by itself, within about half a minute.",
            vm.CheckpointsListName);

        // The drive is plugged back in: the next read finds it, and its checkpoints are read.
        service.Lost = false;
        await vm.RefreshAsync();
        Assert.Equal("Off", vm.Selected.State);
        Assert.True(vm.StartCommand.CanExecute(null));
        await WaitFor(() => service.CheckpointReads > 0 && vm.CheckpointsNote.Length > 0);
        Assert.Equal("toybox has no checkpoints. Ctrl+K makes one.", vm.CheckpointsNote);
        Assert.Equal("No checkpoints", vm.Selected.CheckpointsText);
    }

    [Fact]
    public async Task Delete_OnIt_AsksToRemoveItFromHyperV_AndTouchesNoFiles()
    {
        var service = new LostDrive();
        var vm = new MainViewModel(service);
        await vm.RefreshAsync();
        vm.Selected = vm.Vms.Single(v => v.Name == "toybox");
        string? asked = null;
        vm.ConfirmDelete = (v, disks) => { Assert.Empty(disks); asked = Views.MainWindow.DeleteVmQuestion(v, disks); return true; };
        var said = new List<string>();
        vm.Announce += said.Add;

        await vm.DeleteCommand.ExecuteAsync(null);

        Assert.StartsWith("Remove toybox from Hyper-V?\n\nHyper-V can't find toybox's files, so this removes its entry in Hyper-V. Hyper-V never deletes a VM's disks. If the drive it was on is plugged in again", asked);
        Assert.Equal(0, service.DiskReads);   // nothing to read them from
        Assert.True(service.Removed);
        Assert.DoesNotContain(vm.Vms, v => v.Name == "toybox");
        Assert.Equal(["Removing toybox from Hyper-V.", "toybox is removed from Hyper-V. Hyper-V never deletes a VM's disks."], said);
    }

    [Fact]
    public async Task Delete_OnIt_SaidNo_RemovesNothing()
    {
        var service = new LostDrive();
        var vm = new MainViewModel(service);
        await vm.RefreshAsync();
        vm.Selected = vm.Vms.Single(v => v.Name == "toybox");
        vm.ConfirmDelete = (_, _) => false;
        await vm.DeleteCommand.ExecuteAsync(null);
        Assert.False(service.Removed);
        Assert.Contains(vm.Vms, v => v.Name == "toybox");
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
        public int DiskReads { get; private set; }
        public bool Removed { get; private set; }

        public async Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default)
        {
            var list = (await _demo.GetVmsAsync(ct)).ToList();
            if (!Removed) list.Add(Lost ? new VmInfo(LostId) { Name = "toybox", State = VmStates.FilesMissing }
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
        public Task<IReadOnlyList<string>> GetDiskPathsAsync(string vmId, CancellationToken ct = default) { DiskReads++; return _demo.GetDiskPathsAsync(vmId, ct); }
        public Task<DeleteResult> DeleteAsync(string vmId, CancellationToken ct = default) => _demo.DeleteAsync(vmId, ct);
        public Task RemoveMissingAsync(string vmId, CancellationToken ct = default)
        {
            Assert.Equal(LostId, vmId);
            Removed = true;
            return Task.CompletedTask;
        }
        public Task<string> CreateExternalSwitchAsync(CancellationToken ct = default) => _demo.CreateExternalSwitchAsync(ct);
        public Task<ScreenPicture> TakeScreenshotAsync(string vmId, CancellationToken ct = default) => _demo.TakeScreenshotAsync(vmId, ct);
        public Task<SessionScreenshot> TakeSessionScreenshotAsync(string vmId, GuestCredential credential, CancellationToken ct = default) => _demo.TakeSessionScreenshotAsync(vmId, credential, ct);
        public Task ConnectAsync(VmInfo vm, CancellationToken ct = default) => _demo.ConnectAsync(vm, ct);
        public void OpenConsole(VmInfo vm) => _demo.OpenConsole(vm);
        public Task<SavedConnection> SaveConnectionFileAsync(VmInfo vm, CancellationToken ct = default) => _demo.SaveConnectionFileAsync(vm, ct);
    }
}
