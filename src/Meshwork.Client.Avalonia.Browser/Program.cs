using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Client.Avalonia.ViewModels;
using Meshwork.Platform;

[assembly: SupportedOSPlatform("browser")]

namespace Meshwork.Client.Avalonia.Browser;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        App.ViewModelFactory = () =>
        {
            var dataDir = Path.Combine(Path.GetTempPath(), "MeshworkBrowser");
            var settings = AvaloniaSettings.LoadOrDefault(dataDir);
            if (string.IsNullOrWhiteSpace(settings.PrivateKey))
            {
                settings.PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64();
            }
            if (string.IsNullOrWhiteSpace(settings.NickName))
            {
                settings.NickName = "BrowserNode";
            }
            if (settings.Networks.Count == 0)
            {
                settings.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
            }

            var avatars = new AvaloniaAvatarManager();
            var core = new Core(settings, new CrossPlatformService())
            {
                AvatarManager = avatars,
                WebRtcAdapter = new BrowserWebRtcAdapter()
            };
            core.Start();
            return new MainViewModel(core, settings, avatars, ownsCore: true);
        };

        await BuildAvaloniaApp().StartBrowserAppAsync("out");
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>();
}
