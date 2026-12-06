using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Meshwork.Backend.Core;
using Meshwork.Client.Avalonia;
using Meshwork.Client.Avalonia.Controls;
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
}
