using HyperVManage.Models;
using HyperVManage.Services;

namespace HyperVManage.Tests;

/// <summary>The demo, but reading checkpoints takes as long as it does from real Hyper-V. The
/// demo's own read is instant, which hid Kelly's Tab problem on 1.0.1-test.7: Tab pressed while a
/// VM's checkpoints were still being read did nothing.</summary>
internal sealed class SlowCheckpoints(TimeSpan delay) : IHyperVService
{
    private readonly DemoHyperVService _demo = new() { Delay = TimeSpan.Zero };

    public async Task<IReadOnlyList<CheckpointInfo>> GetCheckpointsAsync(string vmId, CancellationToken ct = default)
    {
        await Task.Delay(delay, ct);
        return await _demo.GetCheckpointsAsync(vmId, ct);
    }

    public Task<IReadOnlyList<VmInfo>> GetVmsAsync(CancellationToken ct = default) => _demo.GetVmsAsync(ct);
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
    public Task RemoveMissingAsync(string vmId, CancellationToken ct = default) => _demo.RemoveMissingAsync(vmId, ct);
    public Task<string> CreateExternalSwitchAsync(CancellationToken ct = default) => _demo.CreateExternalSwitchAsync(ct);
    public Task<ScreenPicture> TakeScreenshotAsync(string vmId, CancellationToken ct = default) => _demo.TakeScreenshotAsync(vmId, ct);
    public Task<SessionScreenshot> TakeSessionScreenshotAsync(string vmId, GuestCredential credential, CancellationToken ct = default) => _demo.TakeSessionScreenshotAsync(vmId, credential, ct);
    public Task ConnectAsync(VmInfo vm, CancellationToken ct = default) => _demo.ConnectAsync(vm, ct);
    public void OpenConsole(VmInfo vm) => _demo.OpenConsole(vm);
    public Task<SavedConnection> SaveConnectionFileAsync(VmInfo vm, CancellationToken ct = default) => _demo.SaveConnectionFileAsync(vm, ct);
}
