using Xunit;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Clipboard.Tests;

public sealed class ClipboardTransfersTests
{
    [Fact]
    public async Task Rejected_LAN_configuration_keeps_the_current_profile_services()
    {
        using var fixture = new TestProfile();
        await using var profile = await fixture.Open();
        await using var clipboard = new Win32ClipboardPort();
        var feedback = new List<string>();
        await using var transfers = new ClipboardTransfers(profile, clipboard, _ => false, () => { }, feedback.Add);
        await transfers.StartAsync(await profile.Settings.LoadAsync());
        var error = await Assert.ThrowsAsync<SettingsApplyException>(() => transfers.StageLanAsync(
            new Dictionary<string, string>
            {
                ["file_server_enabled"] = "true",
                [SettingsViewModel.LanInterface] = "test-interface-that-cannot-exist"
            }));

        Assert.Equal("LanInterfaceUnavailable", error.Message);
        Assert.Null(transfers.LanServer);
        Assert.Empty(feedback);
        Assert.Equal("SyncDisabled", transfers.ReadWebDavStatus().Key);
        Assert.Equal("SyncDisabled", transfers.ReadGoogleDriveStatus().Key);
        Assert.Equal("MqttDisabledStatus", transfers.ReadMqttStatus());
    }
}
