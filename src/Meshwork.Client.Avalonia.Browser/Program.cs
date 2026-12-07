using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.JavaScript;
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

internal static partial class Program
{
    private const string SettingsStorageKey = "meshwork.settings.v1";
    private const string AvatarStorageKey = "meshwork.avatar.v1";

    [JSImport("meshworkStorage.getItem", "main.js")]
    private static partial string? JsGetStorageItem(string key);

    [JSImport("meshworkStorage.setItem", "main.js")]
    private static partial void JsSetStorageItem(string key, string value);

    private static async Task Main(string[] args)
    {
        var query = ParseQueryString(args.Length > 0 ? args[0] : null);

        App.ViewModelFactory = () =>
        {
            var persistedJson = JsGetStorageItem(SettingsStorageKey);
            var settings = AvaloniaSettings.LoadBrowserOrDefault(
                persistedJson,
                json => JsSetStorageItem(SettingsStorageKey, json));

            if (query.TryGetValue("nick", out var nickParam) && !string.IsNullOrWhiteSpace(nickParam))
            {
                settings.NickName = nickParam;
                settings.SaveSettings();
            }

            var avatars = new AvaloniaAvatarManager(
                customLoadBase64: () => JsGetStorageItem(AvatarStorageKey),
                customSaveBase64: b64 => JsSetStorageItem(AvatarStorageKey, b64 ?? string.Empty));
            var core = new Core(settings, new CrossPlatformService(), new BrowserWebRtcAdapter())
            {
                AvatarManager = avatars
            };
            core.Start();
            avatars.LoadLocalAvatar(core);

            var vm = new MainViewModel(core, settings, avatars, ownsCore: true);
            var net = core.Networks.Length > 0 ? core.Networks[0] : null;
            _ = BootstrapFromQueryAsync(core, settings, net, query);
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
        AvaloniaSettings settings,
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
                settings.SyncNetworkInfoAndSave(core);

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
