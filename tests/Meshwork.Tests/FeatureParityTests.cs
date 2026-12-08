using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Feature.FileBrowsing.Filesystem;
using Meshwork.Backend.Feature.FileTransfer;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Client.Avalonia.ViewModels;
using Meshwork.Client.Avalonia.Views;
using Meshwork.Common.Serialization;
using Xunit;

namespace Meshwork.Tests;

public class FeatureParityTests
{
    // Valid 1x1 transparent PNG
    private static readonly byte[] TinyPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [AvaloniaFact]
    public void MultiNetworkManagementGroupedUsersAndInviteAutoJoin()
    {
        using var alice = new TestNodeHarness("MultiAlice", networkName: "FriendsNet");
        using var vm = new MainViewModel(alice.Core, alice.Settings, alice.Core.AvatarManager as AvaloniaAvatarManager, ownsCore: false);
        var window = new MainWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Single(vm.Networks);
        Assert.False(vm.HasMultipleNetworks);
        Assert.Single(vm.NetworkUserGroups);

        // Add a second network through the UI command
        vm.NewNetworkNameInput = "WorkNet";
        vm.AddNetworkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, vm.Networks.Count);
        Assert.True(vm.HasMultipleNetworks);
        Assert.Equal(2, vm.NetworkUserGroups.Count);
        Assert.Equal("WorkNet", vm.SelectedNetwork?.NetworkName);
        Assert.Contains(alice.Settings.Networks, n => n.NetworkName == "WorkNet");

        // Importing an invite for an unjoined third network auto-joins that network and trusts the peer there
        var peerId = CryptoIdentity.Generate().NodeId;
        var invite = new PublicKey("ClubFriend", peerId).ToInviteUri("SecretClub");
        vm.InviteOrKeyInput = invite;
        vm.ImportInviteCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3, vm.Networks.Count);
        Assert.Equal("SecretClub", vm.SelectedNetwork?.NetworkName);
        Assert.True(vm.SelectedNetwork!.TrustedNodes.ContainsKey(peerId));
        Assert.Contains("Joined network 'SecretClub'", vm.StatusBanner);

        // Removing a network updates both Core and Settings
        vm.SelectedNetworkItem = vm.NetworkItems.First(n => n.NetworkName == "WorkNet");
        vm.RemoveSelectedNetworkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, vm.Networks.Count);
        Assert.DoesNotContain(alice.Core.Networks, n => n.NetworkName == "WorkNet");
        Assert.DoesNotContain(alice.Settings.Networks, n => n.NetworkName == "WorkNet");

        // Removing down to 1 works, removing the final remaining network is guarded
        vm.SelectedNetworkItem = vm.NetworkItems.First(n => n.NetworkName == "SecretClub");
        vm.RemoveSelectedNetworkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.Networks);

        vm.SelectedNetworkItem = vm.NetworkItems.First();
        vm.RemoveSelectedNetworkCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.Networks);
        Assert.Contains("at least one active network", vm.StatusBanner);

        window.Close();
    }

    [AvaloniaFact]
    public async Task LiveParityFlowsChatInviteMemoEditAvatarSyncKeyApprovalAndDialogs()
    {
        using var alice = new TestNodeHarness("ParityAlice", networkName: "ParityNet");
        using var bob = new TestNodeHarness("ParityBob", networkName: "ParityNet");
        var aliceAvatars = new AvaloniaAvatarManager(alice.RootDir);
        var bobAvatars = new AvaloniaAvatarManager(bob.RootDir);
        alice.Core.AvatarManager = aliceAvatars;
        bob.Core.AvatarManager = bobAvatars;

        TestNodeHarness.MutualTrust(alice, bob);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, bob);

        using var aliceVm = new MainViewModel(alice.Core, alice.Settings, aliceAvatars, ownsCore: false);
        using var bobVm = new MainViewModel(bob.Core, bob.Settings, bobAvatars, ownsCore: false);

        // 1. Avatar persistence + live P2P avatar sync
        aliceVm.SetLocalAvatarBytes(TinyPngBytes);
        Dispatcher.UIThread.RunJobs();
        Assert.True(File.Exists(Path.Combine(alice.RootDir, "avatar.png")));
        Assert.True(aliceVm.HasLocalAvatar);

        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return bobAvatars.GetAvatarBytes(alice.Core.MyNodeID).Length == TinyPngBytes.Length;
        }, timeoutMs: 10000, timeoutMessage: "Bob did not automatically sync Alice's avatar.");

        // 2. Chatroom Invitation dialog flow
        aliceVm.JoinRoomName = "#lounge";
        aliceVm.JoinOrCreateChatCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(aliceVm.CanInviteToActiveChat);

        await TestNodeHarness.WaitUntilAsync(() =>
            bob.Network.ChatRooms.Any(r => r.Name == "#lounge"),
            timeoutMs: 8000,
            timeoutMessage: "Bob did not learn about #lounge.");

        aliceVm.OpenInviteToChatDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(aliceVm.IsInviteToChatDialogOpen);
        Assert.Contains(aliceVm.InvitablePeers, p => p.NodeId == bob.Core.MyNodeID);
        aliceVm.InviteChatTargetPeer = aliceVm.InvitablePeers.First(p => p.NodeId == bob.Core.MyNodeID);
        aliceVm.InviteChatMessageInput = "Come hang out!";
        aliceVm.SendChatInvitationCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return bobVm.IsChatInviteDialogOpen && bobVm.ActiveChatInvite?.RoomName == "#lounge";
        }, timeoutMs: 8000, timeoutMessage: "Bob did not receive the chatroom invitation dialog.");

        bobVm.AcceptChatInviteCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(bobVm.IsChatInviteDialogOpen);
        Assert.True(bob.Network.ChatRooms.First(r => r.Name == "#lounge").InRoom);

        // 3. Unread counter & window title updates when message arrives while away from Chats
        aliceVm.SelectSectionCommand.Execute(0); // switch Alice away from Chats
        Dispatcher.UIThread.RunJobs();

        bobVm.ChatMessageText = "Hello from Bob!";
        bobVm.SendChatOrDmCommand.Execute(null);
        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return aliceVm.TotalUnreadMessages >= 1;
        }, timeoutMs: 8000, timeoutMessage: "Alice unread counter did not increment.");

        Assert.StartsWith("(1) ", aliceVm.WindowTitle);
        aliceVm.SelectSectionCommand.Execute(1); // return to Chats -> marks read
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, aliceVm.TotalUnreadMessages);
        Assert.DoesNotContain("(1)", aliceVm.WindowTitle);

        // 4. Memo Editing (Ed25519 re-sign & broadcast)
        aliceVm.OpenPostMemoDialogCommand.Execute(null);
        aliceVm.NewMemoSubject = "Original Subject";
        aliceVm.NewMemoText = "Original body";
        aliceVm.PostMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        await TestNodeHarness.WaitUntilAsync(() =>
            bob.Network.Memos.Any(m => m.Subject == "Original Subject"),
            timeoutMs: 8000);

        aliceVm.SelectedMemo = aliceVm.Memos.First(m => m.Subject == "Original Subject");
        Assert.True(aliceVm.CanEditOrDeleteSelectedMemo);
        aliceVm.OpenEditMemoDialogCommand.Execute(null);
        Assert.Equal("Edit Memo", aliceVm.MemoDialogTitle);
        aliceVm.NewMemoSubject = "Edited Subject";
        aliceVm.NewMemoText = "Updated signed body";
        aliceVm.PostMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        await TestNodeHarness.WaitUntilAsync(() =>
            bob.Network.Memos.Any(m => m.Subject == "Edited Subject" && m.Text == "Updated signed body" && m.Verify()),
            timeoutMs: 8000,
            timeoutMessage: "Edited memo did not broadcast and verify on Bob.");

        // 5. User Info Dialog
        aliceVm.SelectedMapNode = alice.Network.GetNode(bob.Core.MyNodeID);
        aliceVm.OpenUserInfoDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(aliceVm.IsUserInfoDialogOpen);
        Assert.NotNull(aliceVm.InspectedUser);
        Assert.Equal("ParityBob", aliceVm.InspectedUser!.NickName);
        Assert.Equal(bob.Core.MyNodeID, aliceVm.InspectedUser.NodeId);
        Assert.Contains("1 hop", aliceVm.InspectedUser.RouteSummary);
        aliceVm.CloseAllDialogsCommand.Execute(null);

        // 6. Incoming Public Key Approval Dialog (AcceptKeyDialog parity)
        var strangerId = CryptoIdentity.Generate().NodeId;
        var strangerKeyInfo = new KeyInfo { Info = "StrangerDan", Key = strangerId };
        alice.Network.RaiseReceivedKey((Node)null!, strangerKeyInfo);
        Dispatcher.UIThread.RunJobs();

        Assert.True(aliceVm.IsAcceptKeyDialogOpen);
        Assert.Equal("StrangerDan", aliceVm.ActiveIncomingKey?.NickName);
        Assert.Equal(strangerId, aliceVm.ActiveIncomingKey?.NodeId);

        aliceVm.AcceptIncomingKeyCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(aliceVm.IsAcceptKeyDialogOpen);
        Assert.True(alice.Network.TrustedNodes.ContainsKey(strangerId));
    }

    [AvaloniaFact]
    public async Task SearchFiltersSavedSearchesFilePropertiesSpeedLimitsAndKeyManagement()
    {
        using var alice = new TestNodeHarness("FilterAlice", networkName: "FilterNet");
        using var bob = new TestNodeHarness("FilterBob", networkName: "FilterNet");

        // Share two differently typed files on Bob
        await File.WriteAllBytesAsync(Path.Combine(bob.SharedDir, "ambient-track.mp3"), new byte[24 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(bob.SharedDir, "ambient-notes.txt"), "Meshwork parity notes.");
        bob.Core.RescanSharedDirectories(force: true);
        await TestNodeHarness.WaitUntilAsync(
            () => bob.Core.FileSystem.YourTotalFiles >= 2 && !bob.Core.ShareBuilder.Going && !bob.Core.ShareHasher.Going,
            timeoutMs: 10000,
            timeoutMessage: "Bob failed to index & hash test files.");

        TestNodeHarness.MutualTrust(alice, bob);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(alice, bob);

        using var vm = new MainViewModel(alice.Core, alice.Settings, alice.Core.AvatarManager as AvaloniaAvatarManager, ownsCore: false);

        // Search across mesh for "ambient"
        vm.SearchQuery = "ambient";
        vm.SelectedSearchScope = "All Networks";
        vm.RunSearchCommand.Execute(null);

        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return vm.SearchResults.Count >= 2;
        }, timeoutMs: 10000, timeoutMessage: "Search did not return both ambient files.");

        // Filter by Audio -> only .mp3 remains
        vm.SelectedSearchFileType = "Audio";
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.SearchResults);
        Assert.Equal("ambient-track.mp3", vm.SearchResults[0].Name);

        // File Properties dialog on search result
        vm.SelectedSearchResult = vm.SearchResults[0];
        vm.OpenSelectedSearchResultPropertiesCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsFilePropertiesDialogOpen);
        Assert.Equal("ambient-track.mp3", vm.InspectedFile?.Name);
        Assert.Equal("Audio", vm.InspectedFile?.FileTypeText);
        Assert.NotEqual("-", vm.InspectedFile?.InfoHash);
        vm.CloseAllDialogsCommand.Execute(null);

        // Filter by Documents -> only .txt remains
        vm.SelectedSearchFileType = "Documents";
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.SearchResults);
        Assert.Equal("ambient-notes.txt", vm.SearchResults[0].Name);

        // Save Search & verify JSON persistence round-trip
        vm.SelectedSearchFileType = "All Types";
        vm.SaveCurrentSearchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.SavedSearches);

        var serialized = Json.Serialize(alice.Settings, indented: true);
        var deserialized = Json.Deserialize<AvaloniaSettings>(serialized);
        Assert.NotNull(deserialized);
        Assert.Single(deserialized!.SavedSearches.Searches);
        Assert.Equal("ambient", deserialized.SavedSearches.Searches[0].Query);

        // Download file & verify Transfer Details dialog + CompletedFilePath
        vm.SelectedSearchResult = vm.SearchResults.First(r => r.Name == "ambient-notes.txt");
        vm.DownloadSelectedSearchResultCommand.Execute(null);
        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return vm.Transfers.Any(t => t.TransferRef.Status == FileTransferStatus.Completed);
        }, timeoutMs: 10000, timeoutMessage: "Transfer did not complete.");

        vm.SelectedTransfer = vm.Transfers.First(t => t.TransferRef.Status == FileTransferStatus.Completed);
        vm.OpenTransferDetailsDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsTransferDetailsDialogOpen);
        Assert.NotEmpty(vm.SelectedTransfer!.PeerRows);
        Assert.True(File.Exists(vm.SelectedTransfer.CompletedFilePath));
        Assert.True(vm.CanOpenSelectedTransferFile);
        vm.CloseAllDialogsCommand.Execute(null);

        // Global Speed Limits & AutoConnect persistence
        vm.SettingsEnableDownloadLimit = true;
        vm.SettingsDownloadLimitKb = 250;
        vm.SettingsEnableUploadLimit = true;
        vm.SettingsUploadLimitKb = 100;
        vm.SettingsAutoConnectCount = 5;
        vm.SaveSettingsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(250 * 1024, alice.Core.FileTransferManager.Provider.GlobalDownloadSpeedLimit);
        Assert.Equal(100 * 1024, alice.Core.FileTransferManager.Provider.GlobalUploadSpeedLimit);
        Assert.Equal(5, alice.Network.AutoconnectManager.ConnectionCount);

        // Key Backup / Import / Regenerate validation
        vm.ImportPrivateKeyInput = "not-valid-base64!!!";
        vm.ImportPrivateKeyCommand.Execute(null);
        Assert.Contains("Invalid Ed25519 private key", vm.StatusBanner);

        var importedIdentity = CryptoIdentity.Generate();
        vm.ImportPrivateKeyInput = importedIdentity.ExportPrivateKeyBase64();
        vm.ImportPrivateKeyCommand.Execute(null);
        Assert.Equal(importedIdentity.ExportPrivateKeyBase64(), alice.Settings.PrivateKey);

        vm.ConfirmRegenerateKey = false;
        vm.RegenerateIdentityKeyCommand.Execute(null);
        Assert.Equal(importedIdentity.ExportPrivateKeyBase64(), alice.Settings.PrivateKey);

        vm.ConfirmRegenerateKey = true;
        vm.RegenerateIdentityKeyCommand.Execute(null);
        Assert.NotEqual(importedIdentity.ExportPrivateKeyBase64(), alice.Settings.PrivateKey);
        Assert.False(vm.ConfirmRegenerateKey);
    }

    [Fact]
    public async Task ChunkedTransferSupportsMultiPeerSwarmingAndSpeedLimitPacing()
    {
        using var leecher = new TestNodeHarness("SwarmLeecher", networkName: "SwarmNet");
        using var seeder1 = new TestNodeHarness("SwarmSeeder1", networkName: "SwarmNet");
        using var seeder2 = new TestNodeHarness("SwarmSeeder2", networkName: "SwarmNet");

        // Create identical 200 KB file (4 x 64 KB chunks) on both seeders
        var payload = new byte[200 * 1024];
        new Random(42).NextBytes(payload);
        await File.WriteAllBytesAsync(Path.Combine(seeder1.SharedDir, "swarm.bin"), payload);
        await File.WriteAllBytesAsync(Path.Combine(seeder2.SharedDir, "swarm.bin"), payload);
        seeder1.Core.RescanSharedDirectories(force: true);
        seeder2.Core.RescanSharedDirectories(force: true);

        await TestNodeHarness.WaitUntilAsync(
            () => seeder1.Core.FileSystem.YourTotalFiles >= 1 && !seeder1.Core.ShareHasher.Going &&
                  seeder2.Core.FileSystem.YourTotalFiles >= 1 && !seeder2.Core.ShareHasher.Going,
            timeoutMs: 10000,
            timeoutMessage: "Seeders did not finish hashing swarm.bin.");

        TestNodeHarness.MutualTrust(leecher, seeder1);
        TestNodeHarness.MutualTrust(leecher, seeder2);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(leecher, seeder1);
        await TestNodeHarness.ConnectTcpAndWaitReadyAsync(leecher, seeder2);

        // Apply a speed limit (128 KB/s) so pacing path executes measurably without making tests slow
        leecher.Core.FileTransferManager.Provider.GlobalDownloadSpeedLimit = 128 * 1024;

        var search = leecher.Core.FileSearchManager.NewFileSearch("swarm.bin", leecher.Network.NetworkID);
        await TestNodeHarness.WaitUntilAsync(
            () => search.Results.Count >= 2,
            timeoutMs: 10000,
            timeoutMessage: "Leecher did not receive search results from both seeders.");

        // Downloading a single SearchResult automatically swarms across all matching InfoHash sources!
        var r1 = search.Results.First(r => r.Node.NodeID == seeder1.Core.MyNodeID);
        r1.Download();

        await TestNodeHarness.WaitUntilAsync(
            () => leecher.Core.FileTransferManager.Transfers.Any(t => t.Status == FileTransferStatus.Completed),
            timeoutMs: 15000,
            timeoutMessage: "Multi-peer swarmed download did not complete.");

        var transfer = leecher.Core.FileTransferManager.Transfers.First(t => t.Status == FileTransferStatus.Completed);
        Assert.True(transfer.Peers.Length >= 2);
        Assert.False(string.IsNullOrWhiteSpace(transfer.CompletedFilePath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(transfer.CompletedFilePath));
    }

    [AvaloniaFact]
    public async Task OneWayFriendAddTriggersAcceptKeyDialogAndAutoConnectsOverWebRtc()
    {
        var hub = new Meshwork.Backend.Core.Transport.WebRtc.InMemorySignalingHub();
        using var alice = new TestNodeHarness("OneWayAlice", networkName: "OneWayNet",
            webRtcAdapter: new Meshwork.Backend.Core.Transport.WebRtc.SipSorceryWebRtcAdapter(System.Net.IPAddress.Loopback));
        using var bob = new TestNodeHarness("OneWayBob", networkName: "OneWayNet",
            webRtcAdapter: new Meshwork.Backend.Core.Transport.WebRtc.SipSorceryWebRtcAdapter(System.Net.IPAddress.Loopback));

        alice.Core.SignalingService.IceServers = Array.Empty<string>();
        bob.Core.SignalingService.IceServers = Array.Empty<string>();
        alice.Core.SignalingService.AddRelay(new Meshwork.Backend.Core.Transport.WebRtc.InMemorySignalingRelay(hub, "AliceOneWay"));
        bob.Core.SignalingService.AddRelay(new Meshwork.Backend.Core.Transport.WebRtc.InMemorySignalingRelay(hub, "BobOneWay"));

        await alice.Core.SignalingService.StartAsync();
        await bob.Core.SignalingService.StartAsync();

        using var aliceVm = new MainViewModel(alice.Core, alice.Settings, alice.Core.AvatarManager as AvaloniaAvatarManager, ownsCore: false);
        using var bobVm = new MainViewModel(bob.Core, bob.Settings, bob.Core.AvatarManager as AvaloniaAvatarManager, ownsCore: false);

        // Only Alice adds Bob via Bob's Invite URI (one-way!)
        aliceVm.InviteOrKeyInput = new PublicKey("OneWayBob", bob.Core.MyNodeID).ToInviteUri("OneWayNet");
        aliceVm.ImportInviteCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        // Bob automatically receives the Incoming Public Key prompt without pasting anything!
        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return bobVm.IsAcceptKeyDialogOpen &&
                   string.Equals(bobVm.ActiveIncomingKey?.NodeId, alice.Core.MyNodeID, StringComparison.OrdinalIgnoreCase);
        }, timeoutMs: 8000, timeoutMessage: "Bob did not receive the one-way friend request prompt.");

        Assert.Equal("OneWayAlice", bobVm.ActiveIncomingKey?.NickName);

        // Bob clicks Trust Public Key -> both automatically establish encrypted WebRTC + E2E Meshwork link!
        bobVm.AcceptIncomingKeyCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        await TestNodeHarness.WaitUntilAsync(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return TestNodeHarness.IsE2EReady(alice.Network, bob.Core.MyNodeID) &&
                   TestNodeHarness.IsE2EReady(bob.Network, alice.Core.MyNodeID);
        }, timeoutMs: 12000, timeoutMessage: "One-way accepted peers did not automatically connect over WebRTC.");

        // Also exercise classic Edit Friend dialog in Preferences -> Networks
        bobVm.SelectedTrustedPeer = bobVm.TrustedPeers.First(t => t.NodeId == alice.Core.MyNodeID);
        bobVm.OpenEditFriendDialogCommand.Execute(null);
        Assert.True(bobVm.IsEditFriendDialogOpen);
        bobVm.SelectedTrustedAllowProfile = false;
        bobVm.ApplyTrustedPeerPermissionsCommand.Execute(null);
        Assert.False(bobVm.IsEditFriendDialogOpen);
        Assert.False(bob.Network.TrustedNodes[alice.Core.MyNodeID].AllowProfile);
    }

    [AvaloniaFact]
    public void ClassicDialogFlowsAutoCloseClearStaleStateAndRespectMultiNetwork()
    {
        using var alice = new TestNodeHarness("FlowAlice", networkName: "NetOne");
        using var vm = new MainViewModel(alice.Core, alice.Settings, alice.Core.AvatarManager as AvaloniaAvatarManager, ownsCore: false);

        // 1. Pasting an invite link into ConnectDialog -> Connect closes the dialog immediately
        var bobId = CryptoIdentity.Generate().NodeId;
        var bobInvite = new PublicKey("FlowBob", bobId).ToInviteUri("NetOne");
        vm.OpenConnectDialogCommand.Execute(null);
        Assert.True(vm.IsConnectDialogOpen);
        vm.ConnectToInput = bobInvite;
        vm.ConnectFromClassicDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsConnectDialogOpen);
        Assert.True(alice.Network.TrustedNodes.ContainsKey(bobId));

        // 2. Selecting dropdown peer then editing ConnectToInput to another invite clears stale dropdown peer
        var carolId = CryptoIdentity.Generate().NodeId;
        var carolInvite = new PublicKey("FlowCarol", carolId).ToInviteUri("NetOne");
        vm.OpenConnectDialogCommand.Execute(null);
        vm.ConnectDialogDropdownPeer = vm.ConnectDialogPeers.First(p => p.NodeId == bobId);
        vm.ConnectToInput = carolInvite;
        Assert.Null(vm.ConnectDialogDropdownPeer);
        vm.ConnectFromClassicDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.IsConnectDialogOpen);
        Assert.True(alice.Network.TrustedNodes.ContainsKey(carolId));

        // 3. Canceling EditFriendDialog after AddTrustedNodeDialog does NOT leak stale pending friend
        var daveId = CryptoIdentity.Generate().NodeId;
        vm.OpenAddTrustedNodeFromConnectCommand.Execute(null);
        vm.AddTrustedPublicKeyInput = new PublicKey("FlowDave", daveId).ToArmoredString();
        vm.ConfirmAddTrustedNodeCommand.Execute(null);
        Assert.True(vm.IsEditFriendDialogOpen);
        vm.CloseEditFriendDialogCommand.Execute(null); // Cancel!
        Assert.False(vm.IsEditFriendDialogOpen);
        Assert.False(alice.Network.TrustedNodes.ContainsKey(daveId));

        // Editing Bob afterward must update Bob and NOT add canceled Dave
        vm.SelectedTrustedPeer = vm.TrustedPeers.First(t => t.NodeId == bobId);
        vm.OpenEditFriendDialogCommand.Execute(null);
        vm.SelectedTrustedAllowSharedFiles = false;
        vm.ApplyTrustedPeerPermissionsCommand.Execute(null);
        Assert.False(alice.Network.TrustedNodes.ContainsKey(daveId));
        Assert.False(alice.Network.TrustedNodes[bobId].AllowSharedFiles);

        // 4. Multi-network memo delete targets the memo's actual network even when another network is selected
        vm.AddNetworkDialogName = "NetTwo";
        vm.ConfirmAddNetworkDialogCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        var netTwo = alice.Core.Networks.First(n => n.NetworkName == "NetTwo");
        vm.OpenPostMemoDialogCommand.Execute(null);
        vm.MemoPostNetwork = netTwo;
        vm.NewMemoSubject = "NetTwo Memo";
        vm.NewMemoText = "Posted to NetTwo";
        vm.PostMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        vm.SelectedNetwork = alice.Network; // switch away to NetOne!
        vm.SelectedMemo = vm.Memos.First(m => m.Subject == "NetTwo Memo");
        vm.DeleteSelectedMemoCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain(netTwo.Memos, m => m.Subject == "NetTwo Memo");
    }
}
