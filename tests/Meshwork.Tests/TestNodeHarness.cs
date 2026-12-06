using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Protocol;
using Meshwork.Backend.Core.Transport;
using Meshwork.Backend.Core.Transport.WebRtc;
using Meshwork.Client.Avalonia.Services;
using Meshwork.Platform;

namespace Meshwork.Tests;

internal sealed class TestNodeHarness : IDisposable
{
    public string RootDir { get; }
    public string SharedDir { get; }
    public string CompletedDir { get; }
    public string IncompleteDir { get; }
    public AvaloniaSettings Settings { get; }
    public Core Core { get; }
    public Network Network { get; }

    public TestNodeHarness(string nickName, string networkName = "MeshworkTestNet", IWebRtcAdapter? webRtcAdapter = null)
    {
        RootDir = Path.Combine(Path.GetTempPath(), "meshwork-tests", $"{nickName}-{Guid.NewGuid():N}");
        SharedDir = Path.Combine(RootDir, "Shared");
        CompletedDir = Path.Combine(RootDir, "Completed");
        IncompleteDir = Path.Combine(RootDir, "Incomplete");
        Directory.CreateDirectory(SharedDir);
        Directory.CreateDirectory(CompletedDir);
        Directory.CreateDirectory(IncompleteDir);

        Settings = new AvaloniaSettings
        {
            FirstRun = false,
            DataPath = RootDir,
            SettingsFilePath = Path.Combine(RootDir, "settings.json"),
            NickName = nickName,
            RealName = nickName,
            Email = $"{nickName.ToLowerInvariant()}@test.local",
            PrivateKey = CryptoIdentity.Generate().ExportPrivateKeyBase64(),
            TcpListenPort = 0,
            DetectInternetIPOnStart = false,
            CompletedDownloadDir = CompletedDir,
            IncompleteDownloadDir = IncompleteDir,
            SharedDirectories = [SharedDir],
            LastShareScan = DateTime.UtcNow
        };
        Settings.Networks.Add(new NetworkInfo { NetworkName = networkName });

        Core = new Core(Settings, new CrossPlatformService())
        {
            AvatarManager = new AvaloniaAvatarManager(),
            WebRtcAdapter = webRtcAdapter
        };
        Core.Start();
        Network = Core.Networks[0];
    }

    public static void MutualTrust(TestNodeHarness a, TestNodeHarness b, bool allowAutoConnect = false)
    {
        a.Network.AddTrustedNode(new TrustedNodeInfo(b.Settings.NickName, b.Core.MyNodeID, b.Core.MyNodeID)
        {
            AllowAutoConnect = allowAutoConnect,
            AllowSharedFiles = true,
            AllowProfile = true,
            AllowNetworkInfo = true,
            AllowConnect = true
        });
        b.Network.AddTrustedNode(new TrustedNodeInfo(a.Settings.NickName, a.Core.MyNodeID, a.Core.MyNodeID)
        {
            AllowAutoConnect = allowAutoConnect,
            AllowSharedFiles = true,
            AllowProfile = true,
            AllowNetworkInfo = true,
            AllowConnect = true
        });
    }

    public static async Task ConnectTcpAndWaitReadyAsync(TestNodeHarness initiator, TestNodeHarness target, int timeoutMs = 10000)
    {
        var transport = new TcpTransport(IPAddress.Loopback, target.Core.TcpListener.LocalPort, ConnectionType.NodeConnection);
        initiator.Network.ConnectTo(transport);
        await WaitUntilAsync(
            () => IsE2EReady(initiator.Network, target.Core.MyNodeID) &&
                  IsE2EReady(target.Network, initiator.Core.MyNodeID),
            timeoutMs,
            $"Timed out waiting for mutual TCP + E2E readiness between {initiator.Settings.NickName} and {target.Settings.NickName}.");
    }

    public static bool IsE2EReady(Network network, string peerNodeId)
    {
        return network.Nodes.TryGetValue(peerNodeId, out var node) && node.FinishedKeyExchange;
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000, string? timeoutMessage = null)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (!condition())
        {
            if (cts.IsCancellationRequested)
            {
                throw new TimeoutException(timeoutMessage ?? $"Condition was not met within {timeoutMs} ms.");
            }
            await Task.Delay(25, CancellationToken.None);
        }
    }

    public void Dispose()
    {
        try
        {
            Core.Stop();
        }
        catch
        {
        }

        try
        {
            if (Directory.Exists(RootDir))
            {
                Directory.Delete(RootDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
