using HyperVManage.Models;

namespace HyperVManage.Services;

public enum VmAction { Start, ShutDown, TurnOff, Save, Pause, Resume, Restart }

/// <summary>A Hyper-V virtual switch. ToString is what the Network list shows and speaks.</summary>
public sealed record SwitchInfo(string Name, string SwitchType, string AdapterDescription)
{
    /// <summary>The "no switch" choice: a VM whose network adapter isn't connected.</summary>
    public static SwitchInfo NotConnected { get; } = new("", "None", "");

    public string Description => SwitchType switch
    {
        "External" => "your network: other computers can reach the VM",
        "Internal" => "this PC only",
        "Private" => "other VMs only",
        "Missing" => "which no longer exists",
        _ => SwitchType,
    };

    public override string ToString() =>
        Name.Length == 0 ? "Not connected"
        : Name == "Default Switch" ? "Default Switch, this PC only"
        : $"{Name}, {Description}";
}

/// <summary>The settings the Settings window can change. Hardware fields only apply while the VM
/// is off. An empty SwitchName means the network adapter is not connected.</summary>
public sealed record VmSettings(
    int ProcessorCount,
    long MemoryStartupMB,
    bool DynamicMemory,
    string SwitchName,
    string AutomaticStartAction,
    bool AutomaticCheckpoints);

/// <summary>One of a VM's checkpoints. ToString is what the Apply Checkpoint list shows and
/// speaks, with the date in the user's own format. IsCurrent marks the one the VM is running on from, which Hyper-V Manager shows as
/// "Now" under it. ParentId is the checkpoint this one was taken after, or empty for the first.</summary>
public sealed record CheckpointInfo(string Id, string Name, DateTime Created, bool IsCurrent, string ParentId = "")
{
    public override string ToString() =>
        $"{Name}, taken {Created:f}" + (IsCurrent ? ", the one the VM is now based on" : "");
}

/// <summary>What Delete did with each file: removed, kept because something else uses it, or
/// couldn't remove.</summary>
public sealed record DeleteResult(IReadOnlyList<string> Deleted, IReadOnlyList<string> Kept, IReadOnlyList<string> Failed);

/// <summary>Everything Hyper-V Manage asks of Hyper-V. VMs are addressed by id, never by name:
/// Hyper-V allows two VMs with the same name.</summary>
public interface IHyperVService
{
    Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SwitchInfo>> GetSwitchesAsync(CancellationToken ct = default);
    Task RunActionAsync(VmAction action, string vmId, CancellationToken ct = default);
    Task ApplySettingsAsync(string vmId, VmSettings current, VmSettings wanted, CancellationToken ct = default);
    Task CreateCheckpointAsync(string vmId, string checkpointName, CancellationToken ct = default);

    /// <summary>The VM's checkpoints, newest first.</summary>
    Task<IReadOnlyList<CheckpointInfo>> GetCheckpointsAsync(string vmId, CancellationToken ct = default);

    /// <summary>Puts the VM back as it was when the checkpoint was taken. A running or paused VM
    /// is turned off first. With saveCurrentAs, how it is now is first kept as a checkpoint of
    /// that name.</summary>
    Task ApplyCheckpointAsync(string vmId, string checkpointId, string? saveCurrentAs, CancellationToken ct = default);

    /// <summary>Deletes checkpoints. The VM itself doesn't change: what each one kept is merged
    /// into what came after it. With includeLater, the first checkpoint given goes with every
    /// checkpoint taken after it, and the rest given are those; if Hyper-V now has others after
    /// it, nothing is deleted. Nothing is deleted if any of them no longer exists.</summary>
    Task DeleteCheckpointsAsync(string vmId, IReadOnlyList<string> checkpointIds, bool includeLater, CancellationToken ct = default);

    Task RenameCheckpointAsync(string vmId, string checkpointId, string newName, CancellationToken ct = default);
    /// <summary>Copies a VM, disks and all, as a new VM. With a location, the copy goes in a folder
    /// named after it there, its disks in that folder's Virtual Hard Disks; without one, in
    /// Hyper-V's default folders.</summary>
    Task CloneAsync(string vmId, string newName, string? location = null, CancellationToken ct = default);

    /// <summary>The disk files attached to a VM, for the Delete confirmation to name.</summary>
    Task<IReadOnlyList<string>> GetDiskPathsAsync(string vmId, CancellationToken ct = default);
    Task<DeleteResult> DeleteAsync(string vmId, CancellationToken ct = default);

    /// <summary>Removes a VM whose files Hyper-V can't find from Hyper-V, touching no files: there
    /// are none it can reach. Refused if its files have been found again, when Delete is the way.</summary>
    Task RemoveMissingAsync(string vmId, CancellationToken ct = default);

    /// <summary>Creates an external switch on the adapter this PC uses for the internet and
    /// returns its name. This PC's connection drops for a few seconds while Windows does it.</summary>
    Task<string> CreateExternalSwitchAsync(CancellationToken ct = default);

    /// <summary>A picture of the VM's screen, taken by Hyper-V from the host, at the VM's own
    /// screen size where Hyper-V allows. The VM has to be running or paused.</summary>
    Task<ScreenPicture> TakeScreenshotAsync(string vmId, CancellationToken ct = default);

    /// <summary>A picture of the session someone is signed in to inside the VM, Remote Desktop
    /// included, taken from inside it with the VM's administrator sign-in, and what's in front.
    /// Throws <see cref="SessionScreenshotException"/> saying why when there isn't one to take.</summary>
    Task<SessionScreenshot> TakeSessionScreenshotAsync(string vmId, GuestCredential credential, CancellationToken ct = default);

    /// <summary>The operating system the VM says it runs, such as "Windows 11 Pro" or "Ubuntu", from
    /// Hyper-V's guest services; null when the VM isn't saying, as when it's off or has none.</summary>
    Task<string?> GetGuestOsAsync(string vmId, CancellationToken ct = default) => Task.FromResult<string?>(null);

    /// <summary>Opens Remote Desktop to the VM.</summary>
    Task ConnectAsync(VmInfo vm, CancellationToken ct = default);

    /// <summary>Opens the Hyper-V console window for the VM.</summary>
    void OpenConsole(VmInfo vm);

    /// <summary>Saves a Remote Desktop connection file for the VM on the desktop, or finds the
    /// one already there that connects to it.</summary>
    Task<SavedConnection> SaveConnectionFileAsync(VmInfo vm, CancellationToken ct = default);
}
