using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Meshwork.Backend.Core;
using Meshwork.Client.Avalonia;
using Meshwork.Client.Avalonia.Controls;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Client.Avalonia.ViewModels;
using Meshwork.Client.Avalonia.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Meshwork.Tests.TestAppBuilder))]

namespace Meshwork.Tests;

public class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public class AvaloniaUiHeadlessTests
{
    [AvaloniaFact]
    public void MainWindowAndAllNineSectionsRenderAndBindCleanly()
    {
        using var harness = new TestNodeHarness("UiAlice");
        using var peerHarness = new TestNodeHarness("UiBob");

        using var vm = new MainViewModel(harness.Core, harness.Settings, harness.Core.AvatarManager as Meshwork.Client.Avalonia.Services.AvaloniaAvatarManager, ownsCore: false);
        var window = new MainWindow { DataContext = vm };

        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("UiAlice", vm.LocalNickName);
        Assert.Equal(harness.Core.MyNodeID, vm.LocalNodeId);
        Assert.StartsWith("meshwork://invite/", vm.MyInviteUri);
        Assert.Equal(9, vm.Sections.Count);

        // Exercise navigating across all 9 UI sections
        for (int idx = 0; idx < 9; idx++)
        {
            vm.SelectSectionCommand.Execute(idx);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(idx, vm.SelectedSectionIndex);
        }

        // Test Invite URI import in UI ViewModel
        var bobPub = new PublicKey("UiBob", peerHarness.Core.MyNodeID);
        vm.InviteOrKeyInput = bobPub.ToInviteUri("MeshworkTestNet", $"127.0.0.1:{peerHarness.Core.TcpListener.LocalPort}");
        vm.ImportInviteCommand.Execute(null);
        Assert.Contains(vm.TrustedPeers, t => t.NodeId == peerHarness.Core.MyNodeID);

        // Switch back to Overview & verify ZoomableNetworkMapControl exists and renders cleanly
        vm.SelectSectionCommand.Execute(0);
        Dispatcher.UIThread.RunJobs();

        var mainView = Assert.IsType<MainView>(window.Content);
        var map = mainView.FindControl<ZoomableNetworkMapControl>("NetworkMap");
        Assert.NotNull(map);
        map!.RefreshLayout(autoArrangeIfEmpty: true);
        map.AutoArrange();
        map.ResetView();
        Dispatcher.UIThread.RunJobs();
        Assert.True(window.Bounds.Width > 0 && window.Bounds.Height > 0);

        window.Close();
    }

    [AvaloniaFact]
    public async Task LiveThreeNodeUiExercisesBestPathHighlightMemosChatroomsConnectionsAndSettings()
    {
        using var alice = new TestNodeHarness("UiLiveAlice", networkName: "UiLiveNet");
        using var bob = new TestNodeHarness("UiLiveBob", networkName: "UiLiveNet");
        using var charlie = new TestNodeHarness("UiLiveCharlie", networkName: "UiLiveNet");

        TestNodeHarness.MutualTrust(alice, bob);
        TestNodeHarness.MutualTrust(bob, charlie);
        TestNodeHarness.MutualTrust(alice, charlie, allowAutoConnect: false);

        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, bob);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(bob, charlie);

        await TestNodeHarness.WaitUntilAsync(
            () => TestNodeHarness.IsE2EReady(alice.Network, charlie.Core.MyNodeID) &&
                  TestNodeHarness.IsE2EReady(charlie.Network, alice.Core.MyNodeID),
            timeoutMs: 12000,
            timeoutMessage: "3-node UI topology did not become ready.");

        using var vm = new MainViewModel(alice.Core, alice.Settings, alice.Core.AvatarManager as Meshwork.Client.Avalonia.Services.AvaloniaAvatarManager, ownsCore: false);
        var window = new MainWindow { DataContext = vm, Width = 1100, Height = 720 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // 1. Select Charlie on the map -> verify 2-hop best path highlight renders without error!
        var charlieNode = alice.Network.GetNode(charlie.Core.MyNodeID);
        vm.SelectedMapNode = charlieNode;
        Dispatcher.UIThread.RunJobs();

        Assert.Contains("2 hops", vm.PeerSummaryHeader);
        var bestPath = alice.Network.GetBestPath(charlie.Core.MyNodeID);
        Assert.NotNull(bestPath);
        Assert.Equal(3, bestPath!.NodeIds.Count);

        var mainView = Assert.IsType<MainView>(window.Content);
        var map = mainView.FindControl<ZoomableNetworkMapControl>("NetworkMap");
        Assert.NotNull(map);
        map!.RefreshLayout(autoArrangeIfEmpty: true);
        var tip = map.BuildNodeTooltip(charlieNode);
        Assert.NotNull(tip);
        Assert.Contains("UiLiveAlice → UiLiveBob → UiLiveCharlie", tip);
        Assert.Contains("2 hops", tip);
        using (var rtb = new RenderTargetBitmap(new PixelSize(800, 500), new Vector(96, 96)))
        {
            rtb.Render(map);
        }

        // Clearing SelectedMapNode also clears SelectedPeer
        vm.SelectedMapNode = null;
        Dispatcher.UIThread.RunJobs();
        Assert.Null(vm.SelectedPeer);

        // 2. Memos: post & delete own memo (must NOT NRE!), and refuse deleting Charlie's memo
        vm.NewMemoSubject = "Alice Own Memo";
        vm.NewMemoText = "Testing memo deletion without NRE";
        vm.PostMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.NotNull(vm.SelectedMemo);
        vm.DeleteSelectedMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Deleted memo 'Alice Own Memo'", vm.StatusBanner);

        var charlieMemo = new Memo(charlie.Network) { Subject = "Charlie Memo", Text = "Remote note" };
        charlieMemo.Sign();
        charlie.Network.PostMemo(charlieMemo);
        await TestNodeHarness.WaitUntilAsync(() => alice.Network.Memos.Any(m => m.Subject == "Charlie Memo"), timeoutMs: 8000);
        Dispatcher.UIThread.RunJobs();
        vm.SelectedMemo = vm.Memos.First(m => m.Subject == "Charlie Memo");
        vm.DeleteSelectedMemoCommand.Execute(null);
        Assert.Contains("only delete memos posted by your own node", vm.StatusBanner);

        // 3. Password-protected chatroom + active tab highlight + room members
        vm.JoinRoomName = "#vault";
        vm.JoinRoomPassword = "secret-password";
        vm.JoinOrCreateChatCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(string.Empty, vm.JoinRoomPassword); // cleared after join
        Assert.NotNull(vm.SelectedConversation);
        Assert.True(vm.SelectedConversation!.IsActive);
        Assert.Contains("UiLiveAlice", vm.SelectedConversation.RoomMembers);

        var vaultConvo = vm.SelectedConversation;
        vm.SelectedMapNode = charlieNode;
        vm.OpenDirectMessageCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vaultConvo.IsActive);
        Assert.True(vm.SelectedConversation!.IsActive);

        // 4. Split ClearPacketLogs vs ClearAppLogs
        vm.PacketLogs.Add(new PacketLogEntry("12:00:00", "SENT", "Ping", "aaaa", "bbbb", 1, "0 B", "Plain", "sig"));
        vm.AppLogs.Add(new AppLogEntry("12:00:00", "INFO", "Keep me"));
        vm.ClearPacketLogsCommand.Execute(null);
        Assert.Empty(vm.PacketLogs);
        Assert.NotEmpty(vm.AppLogs);
        vm.ClearAppLogsCommand.Execute(null);
        Assert.Empty(vm.AppLogs);

        // 5. Trusted peer permissions & revoke without NRE
        var dummyNodeId = CryptoIdentity.Generate().NodeId;
        var dummyPub = new PublicKey("DummyPeer", dummyNodeId);
        vm.InviteOrKeyInput = dummyPub.ToInviteUri("UiLiveNet");
        vm.ImportInviteCommand.Execute(null);
        vm.SelectedTrustedPeer = vm.TrustedPeers.First(t => t.NodeId == dummyNodeId);
        vm.SelectedTrustedAllowAutoConnect = false;
        vm.ApplyTrustedPeerPermissionsCommand.Execute(null);
        Assert.False(vm.SelectedTrustedPeer!.TrustedRef.AllowAutoConnect);
        vm.RemoveSelectedTrustedPeerCommand.Execute(null);
        Assert.Contains("Removed trust for DummyPeer", vm.StatusBanner);

        // 6. SaveSettings preserves trusted peers and updates LocalNickName cleanly
        var trustedCountBefore = alice.Network.TrustedNodes.Count;
        vm.SettingsNickName = "UiLiveAliceRenamed";
        vm.SaveSettingsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("UiLiveAliceRenamed", vm.LocalNickName);
        Assert.Equal(trustedCountBefore, alice.Network.TrustedNodes.Count);

        // 7. Disconnect selected connection without NRE
        vm.SelectedConnection = vm.ActiveConnections.FirstOrDefault();
        Assert.NotNull(vm.SelectedConnection);
        vm.DisconnectSelectedConnectionCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Disconnected", vm.StatusBanner);

        window.Close();
    }

    [Fact]
    public void BrowserSettingsPersistAndReloadViaCustomSaveHandler()
    {
        string? stored = null;
        var initial = AvaloniaSettings.LoadBrowserOrDefault(null, json => stored = json);
        Assert.False(string.IsNullOrWhiteSpace(stored));
        Assert.False(string.IsNullOrWhiteSpace(initial.PrivateKey));
        Assert.Equal(-1, initial.TcpListenPort);

        initial.NickName = "SavedBrowserNode";
        var friendId = CryptoIdentity.Generate().NodeId;
        initial.Networks[0].TrustedNodes[friendId] = new TrustedNodeInfo(new PublicKey("DesktopFriend", friendId));
        initial.SaveSettings();

        var reloaded = AvaloniaSettings.LoadBrowserOrDefault(stored, json => stored = json);
        Assert.Equal(initial.PrivateKey, reloaded.PrivateKey);
        Assert.Equal("SavedBrowserNode", reloaded.NickName);
        Assert.False(reloaded.FirstRun);
        Assert.True(reloaded.Networks[0].TrustedNodes.ContainsKey(friendId));
    }
}
