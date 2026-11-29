using System.Text.Json;
using HyperVManage.Models;

namespace HyperVManage.Services;

/// <summary>The real backend: Hyper-V's own PowerShell cmdlets, run through powershell.exe.</summary>
public sealed class PowerShellHyperVService : IHyperVService
{
    // Every field is reduced to a plain string, number or bool before ConvertTo-Json, so the
    // JSON never depends on how Windows PowerShell serialises Hyper-V's own types and enums.
    // -InputObject with @() keeps a single VM an array.
    //
    // A VM whose files Hyper-V can't reach, because they were on a drive that's been unplugged
    // say, makes Get-VM report an error and still list the others. So its errors don't stop the
    // script: the VMs Hyper-V has registered but Get-VM couldn't read are listed by name, with
    // the state FilesMissing, rather than one lost drive hiding every VM. If the errors aren't
    // explained by such a VM (the service is stopped, or no permission), the first is thrown.
    internal const string ListScript = """
        $found = @(Get-VM -ErrorAction SilentlyContinue -ErrorVariable listErrors)
        $vms = @($found | ForEach-Object {
            $na = @($_.NetworkAdapters)
            [pscustomobject]@{
                Id = $_.Id.ToString()
                Name = $_.Name
                # OffCritical is how Hyper-V first shows a VM whose drive has gone ("Cannot connect
                # to virtual machine configuration storage"); after its service restarts, Get-VM
                # stops listing it and it's found below. Either way it's the same to the user.
                State = $(if ("$($_.State)" -eq 'OffCritical') { 'FilesMissing' } else { $_.State.ToString() })
                ProcessorCount = [int]$_.ProcessorCount
                MemoryStartupMB = [int64]($_.MemoryStartup / 1MB)
                MemoryAssignedMB = [int64]($_.MemoryAssigned / 1MB)
                DynamicMemory = [bool]$_.DynamicMemoryEnabled
                UptimeSeconds = [int64]$_.Uptime.TotalSeconds
                AutomaticStartAction = $_.AutomaticStartAction.ToString()
                AutomaticCheckpoints = [bool]$_.AutomaticCheckpointsEnabled
                SwitchName = $(if ($na.Count) { [string]$na[0].SwitchName } else { '' })
                IPAddresses = @($na | ForEach-Object { $_.IPAddresses } | Where-Object { $_ -and $_ -notmatch ':' } | ForEach-Object { [string]$_ })
                CheckpointCount = @(Get-VMSnapshot -VM $_ -ErrorAction SilentlyContinue | Where-Object { "$($_.SnapshotType)" -notmatch 'Recovery|Replica' }).Count
                Generation = [int]$_.Generation
                Location = [string]$_.Path
                Disks = @($_.HardDrives | ForEach-Object { [string]$_.Path } | Where-Object { $_ })
            }
        })
        if ($listErrors.Count) {
            $seen = @{}
            foreach ($v in $found) { $seen[$v.Id.ToString()] = $true }
            # Every VM's Msvm_ComputerSystem is named with its id; the host's is named with the
            # computer's name, so isn't a guid. A VM whose files are gone has no settings left;
            # requiring that leaves out the VMs Get-VM never shows, such as WSL's and Sandbox's.
            # If WMI can't be read either, Hyper-V's own error is the one to show.
            try {
                $realized = @{}
                Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemSettingData -Filter "VirtualSystemType='Microsoft:Hyper-V:System:Realized'" |
                    ForEach-Object { $realized[([string]$_.VirtualSystemIdentifier).ToLowerInvariant()] = $true }
                $missing = @(Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem |
                    Where-Object { $g = [guid]::Empty; [guid]::TryParse([string]$_.Name, [ref]$g) -and
                        -not $seen.ContainsKey($g.ToString()) -and -not $realized.ContainsKey($g.ToString()) -and
                        # A VM whose files are gone can't be running (EnabledState 2); WSL's and
                        # Sandbox's only exist while they are.
                        [int]$_.EnabledState -ne 2 })
            } catch { throw $listErrors[0] }
            if (-not $missing.Count) { throw $listErrors[0] }
            $vms += @($missing | ForEach-Object {
                [pscustomobject]@{
                    Id = ([guid][string]$_.Name).ToString()
                    Name = [string]$_.ElementName
                    State = 'FilesMissing'
                }
            })
        }
        ConvertTo-Json -InputObject $vms -Depth 3 -Compress
        """;

    internal const string SwitchScript = """
        $switches = @(Get-VMSwitch | ForEach-Object {
            [pscustomobject]@{
                Name = $_.Name
                SwitchType = $_.SwitchType.ToString()
                AdapterDescription = [string]$_.NetAdapterInterfaceDescription
            }
        })
        ConvertTo-Json -InputObject $switches -Depth 2 -Compress
        """;

    public async Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default) =>
        ParseVms(await PowerShellRunner.RunAsync(ListScript, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<SwitchInfo>> GetSwitchesAsync(CancellationToken ct = default) =>
        ParseSwitches(await PowerShellRunner.RunAsync(SwitchScript, ct).ConfigureAwait(false));

    public Task RunActionAsync(VmAction action, string vmId, CancellationToken ct = default)
    {
        var verb = action switch
        {
            VmAction.Start => "Start-VM -VM $vm",
            // Stop-VM without -TurnOff asks Windows inside the VM to shut down; -Force skips the
            // prompt it gives when someone is signed in.
            VmAction.ShutDown => "Stop-VM -VM $vm -Force",
            VmAction.TurnOff => "Stop-VM -VM $vm -TurnOff -Force",
            VmAction.Save => "Save-VM -VM $vm",
            VmAction.Pause => "Suspend-VM -VM $vm",
            VmAction.Resume => "Resume-VM -VM $vm",
            // -Type Reboot asks Windows inside the VM to restart, like Shut Down does. Without
            // it Restart-VM resets the VM, which is pulling the power and loses unsaved work.
            VmAction.Restart => "Restart-VM -VM $vm -Type Reboot -Force",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        return PowerShellRunner.RunAsync(GetVm(vmId) + verb, ct);
    }

    public Task ApplySettingsAsync(string vmId, VmSettings current, VmSettings wanted, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildSettingsScript(vmId, current, wanted), ct);

    /// <summary>Only what changed is sent, so a running VM's settings can be saved without
    /// touching the hardware ones Hyper-V refuses to change while it runs.</summary>
    internal static string BuildSettingsScript(string vmId, VmSettings current, VmSettings wanted)
    {
        var lines = new List<string> { GetVm(vmId).TrimEnd() };
        if (wanted.ProcessorCount != current.ProcessorCount)
            lines.Add($"Set-VMProcessor -VM $vm -Count {wanted.ProcessorCount}");
        if (wanted.MemoryStartupMB != current.MemoryStartupMB || wanted.DynamicMemory != current.DynamicMemory)
        {
            var startup = wanted.MemoryStartupMB * 1024L * 1024L;
            lines.Add(wanted.DynamicMemory
                // Keep the range the script sets up: from 2 GB (or less, if startup is smaller)
                // to twice startup, at least 8 GB.
                ? $"Set-VMMemory -VM $vm -DynamicMemoryEnabled $true -StartupBytes {startup} " +
                  $"-MinimumBytes {Math.Min(startup, 2048L * 1024 * 1024)} -MaximumBytes {Math.Max(startup * 2, 8192L * 1024 * 1024)}"
                : $"Set-VMMemory -VM $vm -DynamicMemoryEnabled $false -StartupBytes {startup}");
        }
        if (wanted.SwitchName != current.SwitchName)
            lines.Add(wanted.SwitchName.Length == 0
                ? "Get-VMNetworkAdapter -VM $vm | Select-Object -First 1 | Disconnect-VMNetworkAdapter"
                : $"Get-VMNetworkAdapter -VM $vm | Select-Object -First 1 | Connect-VMNetworkAdapter -SwitchName {Ps.Quote(wanted.SwitchName)}");
        if (wanted.AutomaticStartAction != current.AutomaticStartAction)
            lines.Add($"Set-VM -VM $vm -AutomaticStartAction {wanted.AutomaticStartAction}");
        if (wanted.AutomaticCheckpoints != current.AutomaticCheckpoints)
            lines.Add($"Set-VM -VM $vm -AutomaticCheckpointsEnabled {Ps.Bool(wanted.AutomaticCheckpoints)}");
        return string.Join("\n", lines);
    }

    public Task CreateCheckpointAsync(string vmId, string checkpointName, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(GetVm(vmId) + $"Checkpoint-VM -VM $vm -SnapshotName {Ps.Quote(checkpointName)}", ct);

    // The time goes as ISO 8601 text with its offset, so it never depends on how Windows
    // PowerShell serialises a DateTime. Backup (Recovery) and Replica checkpoints are left out,
    // as Hyper-V Manager leaves them out: they aren't the user's to go back to. The list's
    // CheckpointCount leaves out the same ones.
    internal const string CheckpointsScript = """
        $checkpoints = @(Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue |
            Where-Object { "$($_.SnapshotType)" -notmatch 'Recovery|Replica' } | Sort-Object CreationTime -Descending | ForEach-Object {
            [pscustomobject]@{
                Id = $_.Id.ToString()
                Name = $_.Name
                Created = $_.CreationTime.ToString('o')
                IsCurrent = [bool]($vm.ParentSnapshotId -and $_.Id -eq $vm.ParentSnapshotId)
                ParentId = if ($_.ParentSnapshotId) { $_.ParentSnapshotId.ToString() } else { '' }
            }
        })
        ConvertTo-Json -InputObject $checkpoints -Depth 2 -Compress
        """;

    public async Task<IReadOnlyList<CheckpointInfo>> GetCheckpointsAsync(string vmId, CancellationToken ct = default) =>
        ParseCheckpoints(await PowerShellRunner.RunAsync(GetVm(vmId) + CheckpointsScript, ct).ConfigureAwait(false));

    public Task ApplyCheckpointAsync(string vmId, string checkpointId, string? saveCurrentAs, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildApplyCheckpointScript(vmId, checkpointId, saveCurrentAs), ct);

    /// <summary>
    /// A VM that is running or paused is turned off first, as Hyper-V Manager's Apply does. The
    /// checkpoint is found by id, since two can share a name, and before anything changes, so a
    /// checkpoint deleted meanwhile changes nothing.
    /// </summary>
    internal static string BuildApplyCheckpointScript(string vmId, string checkpointId, string? saveCurrentAs)
    {
        var lines = new List<string>
        {
            GetVm(vmId).TrimEnd(),
            $"$checkpoint = Get-VMSnapshot -VM $vm | Where-Object {{ $_.Id.ToString() -eq {Ps.Quote(checkpointId)} }}",
            "if (-not $checkpoint) { throw 'That checkpoint no longer exists.' }",
        };
        if (saveCurrentAs is not null)
            lines.Add($"Checkpoint-VM -VM $vm -SnapshotName {Ps.Quote(saveCurrentAs)}");
        lines.Add("if ($vm.State -in 'Running', 'Paused') { Stop-VM -VM $vm -TurnOff -Force }");
        lines.Add("Restore-VMSnapshot -VMSnapshot $checkpoint -Confirm:$false");
        return string.Join("\n", lines);
    }

    public Task DeleteCheckpointsAsync(string vmId, IReadOnlyList<string> checkpointIds, bool includeLater, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildDeleteCheckpointsScript(vmId, checkpointIds, includeLater), ct);

    /// <summary>
    /// Every checkpoint is found by id before any is removed, so one deleted meanwhile deletes
    /// nothing. Remove-VMSnapshot works on a running VM too; Hyper-V merges the disks afterwards.
    /// </summary>
    internal static string BuildDeleteCheckpointsScript(string vmId, IReadOnlyList<string> checkpointIds, bool includeLater)
    {
        if (checkpointIds.Count == 0) throw new ArgumentException("No checkpoints to delete.", nameof(checkpointIds));
        var lines = new List<string>
        {
            GetVm(vmId).TrimEnd(),
            $"$ids = @({string.Join(", ", checkpointIds.Select(Ps.Quote))})",
            "$all = @(Get-VMSnapshot -VM $vm)",
            "$found = foreach ($id in $ids) { $all | Where-Object { $_.Id.ToString() -eq $id } | Select-Object -First 1 }",
            "if (@($found).Count -ne $ids.Count) { throw 'A checkpoint you chose no longer exists, so none were deleted.' }",
        };
        if (includeLater)
        {
            // The first is the one they follow; the rest are every one after it that the user was
            // asked about. Hyper-V removes every one after it, hidden backup ones and any taken
            // since the list was read included, so it goes ahead only if those are the same.
            lines.Add("""
                $later = @(); $next = @($found[0].Id.ToString())
                while ($next.Count) {
                    $children = @($all | Where-Object { $_.ParentSnapshotId -and $next -contains $_.ParentSnapshotId.ToString() } | ForEach-Object { $_.Id.ToString() })
                    $later += $children; $next = $children
                }
                if ((@($later | Sort-Object) -join ',') -ne (@($ids | Select-Object -Skip 1 | Sort-Object) -join ',')) { throw 'The checkpoints after it have changed since the list was read, so none were deleted. Press F5 and try again.' }
                Remove-VMSnapshot -VMSnapshot $found[0] -IncludeAllChildSnapshots -Confirm:$false
                """);
        }
        else lines.Add("foreach ($c in $found) { Remove-VMSnapshot -VMSnapshot $c -Confirm:$false }");
        return string.Join("\n", lines);
    }

    public Task RenameCheckpointAsync(string vmId, string checkpointId, string newName, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildRenameCheckpointScript(vmId, checkpointId, newName), ct);

    internal static string BuildRenameCheckpointScript(string vmId, string checkpointId, string newName) => string.Join("\n",
        GetVm(vmId).TrimEnd(),
        $"$checkpoint = Get-VMSnapshot -VM $vm | Where-Object {{ $_.Id.ToString() -eq {Ps.Quote(checkpointId)} }}",
        "if (-not $checkpoint) { throw 'That checkpoint no longer exists.' }",
        $"Rename-VMSnapshot -VMSnapshot $checkpoint -NewName {Ps.Quote(newName)}");

    public Task CloneAsync(string vmId, string newName, string? location = null, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildCloneScript(vmId, newName, location), ct);

    /// <summary>
    /// Hyper-V has no clone command. Export the VM, import that as a copy with a new id under the
    /// new name, then delete the export. Without a location the copy goes in folders named after it
    /// under Hyper-V's VM and disk folders; with one, in a folder named after it there, disks in its
    /// Virtual Hard Disks, as Hyper-V Manager lays out a VM it's told where to keep. The export goes
    /// on the same drive as the copy, not into TEMP, since it is a full copy of the disks and the
    /// system drive may be the small one; so that drive needs room for both for a moment, which is
    /// checked first. Anything made before a failure is removed again.
    /// </summary>
    internal static string BuildCloneScript(string vmId, string newName, string? location = null) => GetVm(vmId) + $$"""
        $newName = {{Ps.Quote(newName)}}
        $location = {{Ps.Quote(location ?? "")}}
        # Where-Object, not Get-VM -Name, which would read [ ] * ? in a name as wildcards. Get-VM's
        # error for a VM whose files are missing (on an unplugged drive) mustn't stop the clone.
        if (Get-VM -ErrorAction SilentlyContinue | Where-Object Name -eq $newName) { throw "There is already a VM named $newName." }
        if ($vm.State -notin 'Off', 'Saved') { throw "Shut down or save $($vm.Name) first, so the copy is taken from a VM that isn't changing." }
        $vmHost = Get-VMHost
        if ($location) {
            $vmFolder = Join-Path $location $newName
            $diskFolder = Join-Path $vmFolder 'Virtual Hard Disks'
            $exportParent = $location
        } else {
            $vmFolder = Join-Path $vmHost.VirtualMachinePath $newName
            $diskFolder = Join-Path $vmHost.VirtualHardDiskPath $newName
            $exportParent = $vmHost.VirtualHardDiskPath
        }
        foreach ($f in $vmFolder, $diskFolder) { if (Test-Path -LiteralPath $f) { throw "The folder $f already exists. Pick another name, or remove the folder." } }
        New-Item -ItemType Directory -Path $exportParent -Force | Out-Null
        # Every disk file the export copies: each drive's chain of checkpoint disks down to its
        # .vhdx, and those of the VM's checkpoints.
        $files = @{}
        $drives = @(Get-VMHardDiskDrive -VM $vm) + @(Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | Get-VMHardDiskDrive -ErrorAction SilentlyContinue)
        foreach ($drive in $drives) {
            $p = [string]$drive.Path
            while ($p -and -not $files.ContainsKey($p.ToLowerInvariant())) {
                $vhd = Get-VHD -Path $p -ErrorAction SilentlyContinue
                if (-not $vhd) { break }
                $files[$p.ToLowerInvariant()] = [uint64]$vhd.FileSize
                $p = $vhd.ParentPath
            }
        }
        $size = [uint64]0
        foreach ($s in $files.Values) { $size += $s }
        # And the VM's own files: its settings, and the memory a saved VM, or a checkpoint taken while
        # it ran, keeps, about the size of its memory. They're named after the VM's or a checkpoint's id.
        $ids = @([string]$vm.Id) + @(Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | ForEach-Object { [string]$_.Id })
        $stateFolders = @((Join-Path $vm.ConfigurationLocation 'Virtual Machines'), (Join-Path $vm.SnapshotFileLocation 'Snapshots')) | Select-Object -Unique
        foreach ($folder in $stateFolders) {
            Get-ChildItem -LiteralPath $folder -Recurse -File -Force -ErrorAction SilentlyContinue |
                Where-Object { $name = $_.FullName; $ids | Where-Object { $name -like "*$_*" } } |
                ForEach-Object { $size += [uint64]$_.Length }
        }
        {{NewVmScript.FreeSpaceFunction()}}
        $free = Get-FreeSpace $exportParent
        # The export and the copy made from it, both there until the export is deleted.
        $needed = [uint64]($size * 2 + 1GB)
        if ($null -ne $free -and $free -lt $needed) {
            throw ("Copying $($vm.Name) needs about {0} GB free in {1}, for the copy and a temporary export of it, and there's only {2} GB there. Make room, or choose another location." -f
                [Math]::Ceiling($needed / 1GB), $exportParent, [Math]::Floor($free / 1GB))
        }
        $export = Join-Path $exportParent ('.HyperVManage-clone-' + [guid]::NewGuid().ToString('N'))
        $copy = $null
        try {
            Export-VM -VM $vm -Path $export
            $config = Get-ChildItem -LiteralPath $export -Recurse -Filter *.vmcx | Where-Object { $_.Directory.Name -eq 'Virtual Machines' } | Select-Object -First 1
            if (-not $config) { throw "The export of $($vm.Name) has no VM configuration in it." }
            $copy = Import-VM -Path $config.FullName -Copy -GenerateNewId `
                -VirtualMachinePath $vmFolder -SnapshotFilePath $vmFolder -SmartPagingFilePath $vmFolder `
                -VhdDestinationPath $diskFolder
            Rename-VM -VM $copy -NewName $newName
        } catch {
            if ($copy) { Remove-VM -VM $copy -Force -ErrorAction SilentlyContinue }
            foreach ($f in $vmFolder, $diskFolder) { Remove-Item -LiteralPath $f -Recurse -Force -ErrorAction SilentlyContinue }
            throw
        } finally {
            Remove-Item -LiteralPath $export -Recurse -Force -ErrorAction SilentlyContinue
        }
        """;

    public async Task<IReadOnlyList<string>> GetDiskPathsAsync(string vmId, CancellationToken ct = default)
    {
        var output = await PowerShellRunner.RunAsync(GetVm(vmId) + DiskPathsScript, ct).ConfigureAwait(false);
        return ParseStringList(output);
    }

    // With checkpoints, a VM's attached disk is a checkpoint's .avhdx. Delete merges checkpoints
    // first, so the file that actually goes is the .vhdx at the end of that chain: name that one.
    internal const string DiskPathsScript = """
        $paths = @(Get-VMHardDiskDrive -VM $vm | ForEach-Object {
            $p = [string]$_.Path
            while ($p -and $p -like '*.avhdx') {
                $parent = (Get-VHD -Path $p -ErrorAction SilentlyContinue).ParentPath
                if (-not $parent) { break }
                $p = $parent
            }
            $p
        } | Where-Object { $_ })
        ConvertTo-Json -InputObject $paths -Compress
        """;

    internal static IReadOnlyList<string> ParseStringList(string json)
    {
        using var doc = JsonDocument.Parse(NonEmpty(json));
        var root = doc.RootElement;
        return root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList(),
            JsonValueKind.String => [root.GetString()!],
            _ => [],
        };
    }

    public async Task<DeleteResult> DeleteAsync(string vmId, CancellationToken ct = default) =>
        ParseDeleteResult(await PowerShellRunner.RunAsync(BuildDeleteScript(vmId), ct).ConfigureAwait(false));

    /// <summary>
    /// Matches New-HyperVRdpVM.ps1 -Remove. Checkpoints go first so their changes merge into the
    /// disks rather than leaving .avhdx files behind. A disk another VM relies on is kept: one it
    /// has attached, or the parent of one of its differencing disks. The desktop connection file
    /// and its saved sign-in go only when the file connects to this VM, by its name or address;
    /// a file that merely shares the VM's name belongs to something else. The VM's computer name
    /// is worked out by the script's own lines, taken from the embedded script, so the file the
    /// script made is always recognised, as is one an earlier version made (its computer name was
    /// the first 15 characters). The folders Clone makes, named after the VM under Hyper-V's VM and
    /// disk folders, go too once nothing is left in them, but only when this VM's configuration or
    /// one of its disks was in them, so an unrelated folder that happens to share the name stays.
    /// So does the VM's own folder, the one Hyper-V keeps it in, when that is named after the VM
    /// and isn't one of Hyper-V's own folders: a VM given a location by New VM or Clone, or one made
    /// in Hyper-V Manager with "Store the virtual machine in a different location". Checkpoint disks
    /// are merged first, and the disk each drive ends in is read before then, since for a moment
    /// after the merge a drive can still name a checkpoint disk that has gone.
    /// </summary>
    internal static string BuildDeleteScript(string vmId) => GetVm(vmId) + "$VMName = $vm.Name\n" + NewVmScript.ComputerNameRule() + """

        $name = $vm.Name
        $names = @($ComputerName, $LegacyComputerName) | Select-Object -Unique
        $ips = @(Get-VMNetworkAdapter -VM $vm | ForEach-Object { $_.IPAddresses })
        if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
        # The disk each drive's chain of checkpoint disks ends in, read before the checkpoints go:
        # Hyper-V merges them in the background, and for a moment after, the drive can still name a
        # checkpoint disk that has already gone, which would leave the real disk behind.
        $bases = @(Get-VMHardDiskDrive -VM $vm | ForEach-Object {
            $p = [string]$_.Path
            while ($p) {
                $parent = (Get-VHD -Path $p -ErrorAction SilentlyContinue).ParentPath
                if (-not $parent) { break }
                $p = $parent
            }
            $p
        } | Where-Object { $_ })
        Get-VMSnapshot -VM $vm -ErrorAction SilentlyContinue | Remove-VMSnapshot -IncludeAllChildSnapshots -ErrorAction SilentlyContinue
        $deadline = (Get-Date).AddMinutes(5)
        while ((Get-Date) -lt $deadline -and ((Get-VM -Id $vm.Id).Status -match 'Merging' -or
               (Get-VMHardDiskDrive -VM $vm | Where-Object { $_.Path -like '*.avhdx' }))) { Start-Sleep -Seconds 2 }
        $disks = @(@(Get-VMHardDiskDrive -VM $vm | Select-Object -ExpandProperty Path) + $bases |
            Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Sort-Object -Unique)
        $inUse = @{}
        # A VM whose files are missing (on an unplugged drive) makes Get-VM report an error and
        # still list the rest. Its disks can't be read, so a disk this VM's disks are based on,
        # which it might share, is kept rather than deleted on a guess.
        $others = @(Get-VM -ErrorAction SilentlyContinue -ErrorVariable unreadVms | Where-Object { $_.Id -ne $vm.Id })
        # The same goes for one Get-VM still lists, as OffCritical, right after its drive went:
        # Hyper-V still gives its disk's path, but the disk can't be read, so nor can its parent.
        $cantCheck = $unreadVms.Count -gt 0
        foreach ($other in $others) {
            foreach ($path in @(Get-VMHardDiskDrive -VM $other -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Path)) {
                $current = $path
                while ($current) {
                    $inUse[$current.ToLowerInvariant()] = "which $($other.Name) uses"
                    $vhd = Get-VHD -Path $current -ErrorAction SilentlyContinue
                    if (-not $vhd) { $cantCheck = $true; break }
                    $current = $vhd.ParentPath
                }
            }
        }
        if ($cantCheck) {
            $drives = @(Get-VMHardDiskDrive -VM $vm | ForEach-Object { ([string]$_.Path).ToLowerInvariant() })
            foreach ($d in $disks) {
                if ($drives -notcontains $d.ToLowerInvariant() -and -not $inUse.ContainsKey($d.ToLowerInvariant())) {
                    $inUse[$d.ToLowerInvariant()] = 'which a VM whose files can''t be found may use'
                }
            }
        }
        $deleted = @(); $kept = @(); $failed = @()
        $vmHost = Get-VMHost
        function Test-Inside([string]$child, [string]$parent) {
            $child -and $child.TrimEnd('\').StartsWith($parent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
        }
        $nameFolders = @()
        $vmFolder = Join-Path $vmHost.VirtualMachinePath $name
        if (Test-Inside $vm.ConfigurationLocation $vmFolder) { $nameFolders += $vmFolder }
        $diskFolder = Join-Path $vmHost.VirtualHardDiskPath $name
        if ($disks | Where-Object { Test-Inside $_ $diskFolder }) { $nameFolders += $diskFolder }
        # A VM given a location (New VM or Clone) is kept in a folder named after it there. Never
        # Hyper-V's own folders, even for a VM that happens to share their name.
        $own = [string]$vm.Path
        if ($own -and (Split-Path -Leaf $own.TrimEnd('\')) -eq $name -and
            ($vmHost.VirtualMachinePath, $vmHost.VirtualHardDiskPath | Where-Object { $_.TrimEnd('\') -eq $own.TrimEnd('\') }).Count -eq 0) {
            $nameFolders += $own
        }
        Remove-VM -VM $vm -Force
        foreach ($d in $disks) {
            if (-not $d) { continue }
            if ($inUse.ContainsKey($d.ToLowerInvariant())) { $kept += "$d, $($inUse[$d.ToLowerInvariant()])"; continue }
            try { Remove-Item -LiteralPath $d -Force -ErrorAction Stop; $deleted += $d }
            catch { $failed += "$d ($($_.Exception.Message))" }
        }
        $rdp = Join-Path ([Environment]::GetFolderPath('Desktop')) "$name.rdp"
        if (Test-Path -LiteralPath $rdp) {
            $address = Get-Content -LiteralPath $rdp | Where-Object { $_ -like 'full address:s:*' } |
                Select-Object -First 1 | ForEach-Object { $_.Substring(15) }
            $ours = @($names | ForEach-Object { "$_.local"; $_; "$_.mshome.net" }) + $ips
            # The script writes "username:s:<computer>\<user>". That identifies its file even when
            # the VM is off, has no address to compare, or its address has changed since.
            $madeForIt = [bool](Get-Content -LiteralPath $rdp | Where-Object { $line = $_; $names | Where-Object { $line -like "username:s:$_\*" } })
            if ($address -and (($ours -contains $address) -or $madeForIt)) {
                cmdkey /delete:"TERMSRV/$address" | Out-Null
                try { Remove-Item -LiteralPath $rdp -Force -ErrorAction Stop; $deleted += $rdp }
                catch { $failed += "$rdp ($($_.Exception.Message))" }
            } else {
                $kept += "$rdp, which connects to $address rather than this VM"
            }
        }
        # Only a folder with no files left anywhere in it: Hyper-V's shared folders themselves,
        # and anything another VM keeps there, are never touched.
        foreach ($folder in $nameFolders) {
            if ((Test-Path -LiteralPath $folder -PathType Container) -and
                -not (Get-ChildItem -LiteralPath $folder -Recurse -File -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) {
                try { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction Stop; $deleted += $folder }
                catch { $failed += "$folder ($($_.Exception.Message))" }
            }
        }
        ConvertTo-Json -InputObject ([pscustomobject]@{ Deleted = @($deleted); Kept = @($kept); Failed = @($failed) }) -Depth 3 -Compress
        """;

    public Task RemoveMissingAsync(string vmId, CancellationToken ct = default) =>
        PowerShellRunner.RunAsync(BuildRemoveMissingScript(vmId), ct);

    /// <summary>
    /// Remove-VM needs Get-VM's VM, which Hyper-V can't make without the VM's files, so this goes
    /// to WMI's DestroySystem with the VM's Msvm_ComputerSystem, as Hyper-V Manager does. It's
    /// refused if Hyper-V can read the VM after all, since then Delete is the way: that turns it
    /// off, merges its checkpoints and deletes its disks. Hyper-V itself deletes nothing it can't
    /// reach, so the VM's files, wherever they are, stay. Before Hyper-V's service restarts it
    /// still lists such a VM, as OffCritical, and Remove-VM is the way then.
    /// </summary>
    internal static string BuildRemoveMissingScript(string vmId)
    {
        // The id goes into a WQL filter, so only a real guid is let in; upper case, as WMI has it.
        var id = Guid.Parse(vmId).ToString().ToUpperInvariant();
        return $$"""
            $id = '{{id}}'
            $ns = 'root\virtualization\v2'
            $cs = Get-CimInstance -Namespace $ns -ClassName Msvm_ComputerSystem -Filter "Name='$id'"
            if (-not $cs) { throw 'Hyper-V no longer has that virtual machine.' }
            $name = $cs.ElementName
            # Until its service restarts, Hyper-V still lists a VM whose drive has gone, as
            # OffCritical. Remove-VM removes it then, and can't reach its files to delete any:
            # tried in a test VM, its disk and settings files were all still on the drive after.
            $critical = Get-VM -Id $id -ErrorAction SilentlyContinue
            if ($critical -and "$($critical.State)" -eq 'OffCritical') {
                # It stays OffCritical for a while after its drive comes back; by then Remove-VM
                # could reach its settings files and delete them.
                # Text, not Join-Path, and no stopping: both throw "Cannot find drive" for the drive
                # letter of a drive that's unplugged, which is just the case here.
                $config = ([string]$critical.ConfigurationLocation).TrimEnd('\')
                if ($config -and (Test-Path -LiteralPath "$config\Virtual Machines\$id.vmcx" -ErrorAction SilentlyContinue)) { throw "Hyper-V can find $name's files again, so it wasn't removed. Use Delete on it once it shows as usual." }
                Remove-VM -VM $critical -Force
                return
            }
            # After a restart Get-VM can't read it at all, and WMI shows it enabled but offline
            # (6). Anything else, running above all, isn't one to remove this way.
            if ([int]$cs.EnabledState -ne 6) { throw "Hyper-V doesn't show $name as a VM whose files are missing, so it wasn't removed." }
            $readable = Get-VM -Id $id -ErrorAction SilentlyContinue
            $settings = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemSettingData -Filter "VirtualSystemIdentifier='$id' AND VirtualSystemType='Microsoft:Hyper-V:System:Realized'"
            if ($readable -or $settings) { throw "Hyper-V can find $name's files again, so it wasn't removed. Use Delete on it now." }
            $service = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemManagementService
            $result = Invoke-CimMethod -InputObject $service -MethodName DestroySystem -Arguments @{ AffectedSystem = $cs }
            if ($result.ReturnValue -eq 4096) {
                # Started as a job: wait for it to end. 2 to 6 are new, starting, running, suspended
                # and shutting down; 7 is done. A job that's gone already leaves it to the list's
                # next read to show whether the VM went.
                $deadline = (Get-Date).AddMinutes(2)
                do {
                    Start-Sleep -Milliseconds 250
                    $job = Get-CimInstance -Namespace $ns -ClassName Msvm_ConcreteJob -Filter "InstanceID='$($result.Job.InstanceID)'"
                } while ($job -and $job.JobState -in 2, 3, 4, 5, 6 -and (Get-Date) -lt $deadline)
                if ($job -and $job.JobState -in 2, 3, 4, 5, 6) {
                    throw "Hyper-V is still removing $name. It may yet finish; the list will show when it has."
                }
                if ($job -and $job.JobState -ne 7) {
                    throw $(if ($job.ErrorDescription) { [string]$job.ErrorDescription } else { "Hyper-V couldn't remove $name." })
                }
            } elseif ($result.ReturnValue -ne 0) {
                throw "Hyper-V couldn't remove $name (error $($result.ReturnValue))."
            }
            """;
    }

    internal static DeleteResult ParseDeleteResult(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        var root = doc.RootElement;
        return new DeleteResult(Strings(root, "Deleted"), Strings(root, "Kept"), Strings(root, "Failed"));
    }

    public async Task<string> CreateExternalSwitchAsync(CancellationToken ct = default) =>
        (await PowerShellRunner.RunAsync(CreateSwitchScript, ct).ConfigureAwait(false)).Trim();

    // The same choices as New-HyperVRdpVM.ps1: reuse an external switch whose adapter is up;
    // otherwise create one on the adapter Windows prefers for the internet (route metric plus
    // interface metric, on a physical adapter that is up), then wait for this PC's own
    // connection to come back through it.
    internal const string CreateSwitchScript = """
        $existing = Get-VMSwitch -SwitchType External -ErrorAction SilentlyContinue | Where-Object {
            @(Get-NetAdapter -InterfaceDescription $_.NetAdapterInterfaceDescription -ErrorAction SilentlyContinue |
                Where-Object Status -eq 'Up').Count -gt 0
        } | Select-Object -First 1
        if ($existing) { $existing.Name; return }
        $routes = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | ForEach-Object {
            $interface = Get-NetIPInterface -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue
            [pscustomobject]@{ Index = $_.ifIndex; Metric = [int]$_.RouteMetric + [int]$interface.InterfaceMetric }
        } | Sort-Object Metric
        $adapter = $null
        foreach ($route in $routes) {
            $a = Get-NetAdapter -InterfaceIndex $route.Index -ErrorAction SilentlyContinue
            if ($a -and $a.Status -eq 'Up' -and -not $a.Virtual) { $adapter = $a; break }
        }
        if (-not $adapter) { throw "Can't find the network adapter this PC uses for the internet. Connect to a network first." }
        $name = 'External Network'
        if (Get-VMSwitch -Name $name -ErrorAction SilentlyContinue) { throw "A switch named '$name' already exists but isn't an external switch whose adapter is connected. Remove it in Hyper-V Manager, then try again." }
        try {
            New-VMSwitch -Name $name -NetAdapterName $adapter.Name -AllowManagementOS $true -ErrorAction Stop | Out-Null
        } catch {
            throw "Couldn't create the switch on $($adapter.Name): $($_.Exception.Message) If this PC has lost its network connection, remove what was made by running Remove-VMSwitch -Name '$name' -Force in an administrator PowerShell window."
        }
        $deadline = (Get-Date).AddSeconds(90)
        while (-not (Get-NetRoute -DestinationPrefix '0.0.0.0/0' -InterfaceAlias "vEthernet ($name)" -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }
        if (-not (Get-NetRoute -DestinationPrefix '0.0.0.0/0' -InterfaceAlias "vEthernet ($name)" -ErrorAction SilentlyContinue)) {
            throw "The switch $name was created, but this PC hasn't got its network connection back through it after 90 seconds. If it doesn't return, remove the switch by running Remove-VMSwitch -Name '$name' -Force in an administrator PowerShell window."
        }
        $name
        """;

    public async Task ConnectAsync(VmInfo vm, CancellationToken ct = default) =>
        await RemoteDesktop.ConnectAsync(vm.Name, await CurrentAddressesAsync(vm, ct).ConfigureAwait(false)).ConfigureAwait(false);

    public void OpenConsole(VmInfo vm) => RemoteDesktop.OpenConsole(vm.Id);

    public async Task<SavedConnection> SaveConnectionFileAsync(VmInfo vm, CancellationToken ct = default) =>
        await RemoteDesktop.SaveDesktopFileAsync(vm.Name, await CurrentAddressesAsync(vm, ct).ConfigureAwait(false)).ConfigureAwait(false);

    // Not ConfigureAwait(false): the picture is made with WPF's imaging classes, which tie
    // themselves to the thread that makes them, so it is made back on the caller's (UI) thread
    // rather than leaving a dispatcher behind on a thread-pool thread. It takes milliseconds.
    public async Task<ScreenPicture> TakeScreenshotAsync(string vmId, CancellationToken ct = default) =>
        ScreenPicture.Parse(await PowerShellRunner.RunAsync(GetVm(vmId) + ScreenshotScript, ct), DateTime.Now);

    public async Task<string?> GetGuestOsAsync(string vmId, CancellationToken ct = default)
    {
        var name = (await PowerShellRunner.RunAsync(GetVm(vmId) + GuestOsScript, ct).ConfigureAwait(false)).Trim();
        return name.Length > 0 ? name : null;
    }

    /// <summary>
    /// The guest's OSName, which Hyper-V's guest services report through the key-value exchange:
    /// "Windows 11 Pro", "Ubuntu" and so on. Ubuntu's installer runs no guest services, so while a
    /// VM New-HyperVRdpVM.ps1 made is still installing, the note the script gave it says Ubuntu
    /// instead. Nothing when neither says.
    /// </summary>
    internal const string GuestOsScript = """
        $system = Get-CimInstance -Namespace 'root\virtualization\v2' -ClassName Msvm_ComputerSystem -Filter "Name='$($vm.Id)'"
        $kvp = if ($system) { Get-CimAssociatedInstance -InputObject $system -ResultClassName Msvm_KvpExchangeComponent -ErrorAction SilentlyContinue }
        $os = $null
        foreach ($item in @($kvp | ForEach-Object { $_.GuestIntrinsicExchangeItems })) {
            $properties = ([xml]$item).INSTANCE.PROPERTY
            if (($properties | Where-Object Name -eq 'Name').VALUE -eq 'OSName') { $os = ($properties | Where-Object Name -eq 'Data').VALUE }
        }
        if (-not $os -and $vm.Notes -match '^Ubuntu .*made by Hyper-V Manage') { $os = 'Ubuntu' }
        $os
        """;

    /// <summary>How long a picture from inside the VM may take, all told. A VM still starting can
    /// keep PowerShell Direct waiting; this keeps Screenshot from waiting with it.</summary>
    internal static TimeSpan SessionTimeout { get; set; } = TimeSpan.FromSeconds(90);

    public async Task<SessionScreenshot> TakeSessionScreenshotAsync(string vmId, GuestCredential credential, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SessionTimeout);
        string output;
        try
        {
            output = await PowerShellRunner.RunAsync(SessionCapture.BuildScript(GetVm(vmId), Guid.NewGuid().ToString("N")), limit.Token,
                new Dictionary<string, string> { ["HVM_GUEST_USER"] = credential.UserName, ["HVM_GUEST_PASSWORD"] = credential.Password });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SessionScreenshotException(SessionFailure.Unreachable,
                $"Windows in the VM didn't answer within {SessionTimeout.TotalSeconds:0} seconds.");
        }
        // Not ConfigureAwait(false): the picture is checked with WPF's imaging classes, on the caller's thread.
        return SessionCapture.Parse(output, DateTime.Now);
    }

    /// <summary>
    /// Hyper-V's own picture of the screen, from the host, so nothing is needed inside the VM.
    /// Hyper-V refuses a picture larger than the VM's screen is now, so it asks for exactly that
    /// size, read from the VM's video head; failing that, the same shape fitted within 1024 by
    /// 768, and last 640 by 480, which any screen holds (firmware and early boot can be that
    /// small, and a VM with no video head to read has nothing better to go on). Cmdlets don't
    /// offer this, so it goes through Hyper-V's WMI classes. The JSON is put together by hand:
    /// ConvertTo-Json is slow on megabytes of base64.
    /// </summary>
    internal const string ScreenshotScript = """
        $ns = 'root\virtualization\v2'
        $system = Get-CimInstance -Namespace $ns -ClassName Msvm_ComputerSystem -Filter "Name='$($vm.Id)'"
        if (-not $system) { throw "Hyper-V can't find the virtual machine to take a picture of." }
        $settings = Get-CimAssociatedInstance -InputObject $system -ResultClassName Msvm_VirtualSystemSettingData |
            Where-Object VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' | Select-Object -First 1
        $service = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemManagementService
        $head = Get-CimAssociatedInstance -InputObject $system -ResultClassName Msvm_VideoHead -ErrorAction SilentlyContinue |
            Where-Object { $_.CurrentHorizontalResolution -gt 0 -and $_.CurrentVerticalResolution -gt 0 } | Select-Object -First 1
        $sizes = @()
        if ($head) {
            $w = [int]$head.CurrentHorizontalResolution
            $h = [int]$head.CurrentVerticalResolution
            $sizes += ,@($w, $h)
            $scale = [Math]::Min(1.0, [Math]::Min(1024 / $w, 768 / $h))
            if ($scale -lt 1) { $sizes += ,@([Math]::Max(1, [int][Math]::Floor($w * $scale)), [Math]::Max(1, [int][Math]::Floor($h * $scale))) }
        } else {
            $sizes += ,@(1024, 768)
        }
        $sizes += ,@(640, 480)
        $refused = @()
        foreach ($size in $sizes) {
            $r = Invoke-CimMethod -InputObject $service -MethodName GetVirtualSystemThumbnailImage -Arguments @{
                TargetSystem = $settings; WidthPixels = [uint16]$size[0]; HeightPixels = [uint16]$size[1] }
            if ($r.ReturnValue -eq 0 -and $r.ImageData) {
                '{"Width":' + $size[0] + ',"Height":' + $size[1] + ',"Data":"' + [Convert]::ToBase64String([byte[]]$r.ImageData) + '"}'
                return
            }
            $refused += $(if ($r.ReturnValue -eq 0) { "$($size[0]) by $($size[1]) (an empty picture)" } else { "$($size[0]) by $($size[1]) (error $($r.ReturnValue))" })
        }
        throw "Hyper-V wouldn't give a picture at any size it was asked for: $($refused -join ', ')."
        """;

    /// <summary>
    /// The VM's IPv4 addresses as Hyper-V reports them now. The list's copy can be up to ten
    /// seconds old, and Windows inside a VM that has just started or resumed reports its address
    /// only once it is up, so a connection made from the list's copy can find none yet.
    /// </summary>
    private static async Task<IReadOnlyList<string>> CurrentAddressesAsync(VmInfo vm, CancellationToken ct)
    {
        try
        {
            var output = await PowerShellRunner.RunAsync(GetVm(vm.Id) + AddressesScript, ct).ConfigureAwait(false);
            var fresh = ParseStringList(output);
            return fresh.Count > 0 ? fresh : vm.IpAddresses;
        }
        catch (HyperVException) { return vm.IpAddresses; }
    }

    internal const string AddressesScript = """
        $addresses = @(Get-VMNetworkAdapter -VM $vm | ForEach-Object { $_.IPAddresses } |
            Where-Object { $_ -and $_ -notmatch ':' } | ForEach-Object { [string]$_ })
        ConvertTo-Json -InputObject $addresses -Compress
        """;

    private static string GetVm(string vmId) => $"$vm = Get-VM -Id {Ps.Quote(vmId)}\n";

    // ── Parsing ──────────────────────────────────────────────────────────────

    internal static IReadOnlyList<VmInfo> ParseVms(string json)
    {
        var list = new List<VmInfo>();
        using var doc = JsonDocument.Parse(NonEmpty(json));
        foreach (var e in AsArray(doc.RootElement))
        {
            var vm = new VmInfo(Str(e, "Id"))
            {
                Name = Str(e, "Name"),
                State = Str(e, "State"),
                ProcessorCount = (int)Num(e, "ProcessorCount"),
                MemoryStartupMB = Num(e, "MemoryStartupMB"),
                MemoryAssignedMB = Num(e, "MemoryAssignedMB"),
                DynamicMemory = Flag(e, "DynamicMemory"),
                UptimeSeconds = Num(e, "UptimeSeconds"),
                AutomaticStartAction = Str(e, "AutomaticStartAction"),
                AutomaticCheckpoints = Flag(e, "AutomaticCheckpoints"),
                SwitchName = Str(e, "SwitchName"),
                IpAddresses = Strings(e, "IPAddresses"),
                CheckpointCount = (int)Num(e, "CheckpointCount"),
                Generation = (int)Num(e, "Generation"),
                Location = Str(e, "Location"),
                DiskPaths = Strings(e, "Disks"),
            };
            list.Add(vm);
        }
        return list;
    }

    internal static IReadOnlyList<SwitchInfo> ParseSwitches(string json)
    {
        using var doc = JsonDocument.Parse(NonEmpty(json));
        return AsArray(doc.RootElement)
            .Select(e => new SwitchInfo(Str(e, "Name"), Str(e, "SwitchType"), Str(e, "AdapterDescription")))
            .ToList();
    }

    internal static IReadOnlyList<CheckpointInfo> ParseCheckpoints(string json)
    {
        using var doc = JsonDocument.Parse(NonEmpty(json));
        return AsArray(doc.RootElement)
            .Select(e => new CheckpointInfo(Str(e, "Id"), Str(e, "Name"),
                DateTimeOffset.TryParse(Str(e, "Created"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var created) ? created.LocalDateTime : default,
                Flag(e, "IsCurrent"), Str(e, "ParentId")))
            .ToList();
    }

    internal static string NonEmpty(string json) => string.IsNullOrWhiteSpace(json) ? "[]" : json;

    // Windows PowerShell can still unwrap a one-item array in some paths; accept a bare object too.
    internal static IEnumerable<JsonElement> AsArray(JsonElement root) =>
        root.ValueKind == JsonValueKind.Array ? root.EnumerateArray()
        : root.ValueKind == JsonValueKind.Object ? [root]
        : [];

    internal static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    internal static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    internal static string[] Strings(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return [];
        return v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                                    .Select(x => x.GetString()!).Where(s => s.Length > 0).ToArray(),
            JsonValueKind.String when v.GetString() is { Length: > 0 } s => [s],
            _ => [],
        };
    }
}
