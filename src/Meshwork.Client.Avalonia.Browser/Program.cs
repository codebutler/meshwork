using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Client.Avalonia.ViewModels;
using Meshwork.Platform;

[assembly: SupportedOSPlatform("browser")]

namespace Meshwork.Client.Avalonia.Browser;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var query = ParseQueryString(args.Length > 0 ? args[0] : null);

        App.ViewModelFactory = () =>
        {
            var dataDir = Path.Combine(Path.GetTempPath(), "MeshworkBrowser");
            var settings = AvaloniaSettings.LoadOrDefault(dataDir);
            if (string.IsNullOrWhiteSpace(settings.PrivateKey))
            {
                settings.PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64();
            }
            if (query.TryGetValue("nick", out var nickParam) && !string.IsNullOrWhiteSpace(nickParam))
            {
                settings.NickName = nickParam;
            }
            else if (string.IsNullOrWhiteSpace(settings.NickName))
            {
                settings.NickName = "BrowserNode";
            }
            if (settings.Networks.Count == 0)
            {
                settings.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
            }

            var avatars = new AvaloniaAvatarManager();
            var core = new Core(settings, new CrossPlatformService(), new BrowserWebRtcAdapter())
            {
                AvatarManager = avatars
            };
            core.Start();

            var vm = new MainViewModel(core, settings, avatars, ownsCore: true);
            var net = core.Networks.Length > 0 ? core.Networks[0] : null;
            _ = BootstrapFromQueryAsync(core, net, query);
            return vm;
        };

        await BuildAvaloniaApp()
            .WithInterFont()
            .StartBrowserAppAsync("out", new BrowserPlatformOptions
            {
                FrameworkAssetPathResolver = name => $"../_content/Avalonia.Browser/{name}"
            });
    }

    private static async Task BootstrapFromQueryAsync(
        Core core,
        Network? net,
        Dictionary<string, string> query)
    {
        try
        {
            if (query.TryGetValue("relay", out var relayUrl) && !string.IsNullOrWhiteSpace(relayUrl))
            {
                var relay = new NostrSignalingRelay(relayUrl);
                core.SignalingService.AddRelay(relay);
                await core.SignalingService.StartAsync();
            }

            if (net != null && query.TryGetValue("invite", out var invite) && !string.IsNullOrWhiteSpace(invite))
            {
                var pub = PublicKey.ParseInviteOrArmored(invite);
                var trusted = new TrustedNodeInfo(pub);
                net.AddTrustedNode(trusted);

                if (query.TryGetValue("connect", out var autoConnect) && autoConnect == "1")
                {
                    await core.SignalingService.InitiatePeerConnectionAsync(net, trusted.NodeId);
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Browser URL bootstrap failed: {0}", ex.Message);
        }
    }

    private static Dictionary<string, string> ParseQueryString(string? url)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return result;
        }
        var q = uri.Query.TrimStart('?');
        if (string.IsNullOrEmpty(q))
        {
            return result;
        }
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                var k = Uri.UnescapeDataString(pair[..idx]);
                var v = Uri.UnescapeDataString(pair[(idx + 1)..]);
                result[k] = v;
            }
        }
        return result;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>();
}
