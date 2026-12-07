using System;
using System.IO;
using Meshwork.Backend.Core;
using Meshwork.Common.Serialization;

namespace Meshwork.Client.Avalonia.Services;

public class AvaloniaSettings : SettingsBase
{
    public static readonly string[] DefaultSignalingRelays = {
        "wss://relay.damus.io",
        "wss://relay.primal.net",
        "wss://relay.snort.social"
    };

    private readonly object saveLock = new();
    private bool firstRun = true;
    private string dataPath = string.Empty;

    public string SettingsFilePath { get; set; } = string.Empty;

    [DontSerialize]
    public Action<string>? CustomSaveHandler { get; set; }

    public override bool FirstRun {
        get => firstRun;
        set => firstRun = value;
    }

    public override string ClientName => "Meshwork Avalonia";
    public override string ClientVersion => "3.0.0";
    public override string OperatingSystem => System.Runtime.InteropServices.RuntimeInformation.OSDescription;

    public override string DataPath {
        get => dataPath;
        set => dataPath = value ?? string.Empty;
    }

    public override void SaveSettings()
    {
        if (CustomSaveHandler != null) {
            lock (saveLock) {
                CustomSaveHandler(Json.Serialize(this, indented: false));
            }
            return;
        }

        if (System.OperatingSystem.IsBrowser() || string.IsNullOrWhiteSpace(SettingsFilePath)) {
            return;
        }

        lock (saveLock) {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(SettingsFilePath, Json.Serialize(this, indented: true));
        }
    }

    public static AvaloniaSettings LoadBrowserOrDefault(string? persistedJson, Action<string>? saveHandler)
    {
        if (!string.IsNullOrWhiteSpace(persistedJson)) {
            try {
                var loaded = Json.Deserialize<AvaloniaSettings>(persistedJson);
                if (loaded != null) {
                    loaded.DataPath = string.Empty;
                    loaded.TcpListenPort = -1;
                    loaded.FirstRun = false;
                    loaded.CustomSaveHandler = saveHandler;
                    if (string.IsNullOrWhiteSpace(loaded.PrivateKey)) {
                        loaded.PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64();
                    }
                    if (string.IsNullOrWhiteSpace(loaded.NickName)) {
                        loaded.NickName = "BrowserPeer";
                    }
                    if (loaded.Networks.Count == 0) {
                        loaded.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
                    }
                    if (!loaded.AutoDiscoveryEnabled && loaded.SignalingRelays.Count == 0) {
                        loaded.AutoDiscoveryEnabled = true;
                        loaded.SignalingRelays.AddRange(DefaultSignalingRelays);
                    }
                    return loaded;
                }
            } catch (Exception ex) {
                LoggingService.LogWarning("Failed to load browser settings ({0}); creating fresh settings.", ex.Message);
            }
        }

        var browserSettings = new AvaloniaSettings {
            DataPath = string.Empty,
            NickName = "BrowserPeer",
            RealName = "Browser Peer",
            TcpListenPort = -1,
            FirstRun = true,
            AutoDiscoveryEnabled = true,
            CustomSaveHandler = saveHandler
        };
        browserSettings.PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64();
        browserSettings.SignalingRelays.AddRange(DefaultSignalingRelays);
        browserSettings.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
        browserSettings.SaveSettings();
        return browserSettings;
    }

    public static AvaloniaSettings LoadOrDefault(string? dataDirectory = null)
    {
        if (System.OperatingSystem.IsBrowser()) {
            return LoadBrowserOrDefault(null, null);
        }

        var dir = string.IsNullOrWhiteSpace(dataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Meshwork")
            : dataDirectory;
        Directory.CreateDirectory(dir);

        var settingsFile = Path.Combine(dir, "settings.json");
        if (File.Exists(settingsFile)) {
            try {
                var loaded = Json.Deserialize<AvaloniaSettings>(File.ReadAllText(settingsFile));
                if (loaded != null) {
                    loaded.SettingsFilePath = settingsFile;
                    loaded.DataPath = dir;
                    loaded.FirstRun = false;
                    if (string.IsNullOrWhiteSpace(loaded.CompletedDownloadDir)) {
                        loaded.CompletedDownloadDir = Path.Combine(dir, "Downloads");
                    }
                    if (string.IsNullOrWhiteSpace(loaded.IncompleteDownloadDir)) {
                        loaded.IncompleteDownloadDir = Path.Combine(dir, "Incomplete");
                    }
                    if (!loaded.AutoDiscoveryEnabled && loaded.SignalingRelays.Count == 0) {
                        loaded.AutoDiscoveryEnabled = true;
                        loaded.SignalingRelays.AddRange(DefaultSignalingRelays);
                    }
                    return loaded;
                }
            } catch (Exception ex) {
                LoggingService.LogWarning("Failed to load settings.json ({0}); creating fresh settings.", ex.Message);
            }
        }

        var defaultUser = string.IsNullOrWhiteSpace(Environment.UserName) ? "MeshworkUser" : Environment.UserName;
        var created = new AvaloniaSettings {
            SettingsFilePath = settingsFile,
            DataPath = dir,
            NickName = defaultUser,
            RealName = defaultUser,
            CompletedDownloadDir = Path.Combine(dir, "Downloads"),
            IncompleteDownloadDir = Path.Combine(dir, "Incomplete"),
            PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64(),
            AutoDiscoveryEnabled = true,
            FirstRun = true
        };
        created.SignalingRelays.AddRange(DefaultSignalingRelays);
        created.Networks.Add(new NetworkInfo { NetworkName = "Meshwork" });
        created.SaveSettings();
        return created;
    }
}
