using System;
using System.Collections.Concurrent;
using System.IO;
using Meshwork.Backend.Core;

namespace Meshwork.Client.Avalonia.Services;

public class AvaloniaAvatarManager : IAvatarManager
{
    private readonly ConcurrentDictionary<string, byte[]> avatars = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? dataDirectory;
    private readonly Func<string?>? customLoadBase64;
    private readonly Action<string?>? customSaveBase64;

    public event EventHandler? AvatarsChanged;

    public AvaloniaAvatarManager(string? dataDirectory = null, Func<string?>? customLoadBase64 = null, Action<string?>? customSaveBase64 = null)
    {
        this.dataDirectory = dataDirectory;
        this.customLoadBase64 = customLoadBase64;
        this.customSaveBase64 = customSaveBase64;
    }

    public void LoadLocalAvatar(Core core)
    {
        if (core == null)
        {
            return;
        }

        byte[]? bytes = null;
        try
        {
            if (customLoadBase64 != null)
            {
                var b64 = customLoadBase64();
                if (!string.IsNullOrWhiteSpace(b64))
                {
                    bytes = Convert.FromBase64String(b64);
                }
            }
            else if (!string.IsNullOrWhiteSpace(dataDirectory))
            {
                var path = Path.Combine(dataDirectory, "avatar.png");
                if (File.Exists(path))
                {
                    bytes = File.ReadAllBytes(path);
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Failed to load saved avatar: {0}", ex.Message);
        }

        if (bytes != null && bytes.Length > 0)
        {
            avatars[core.MyNodeID] = bytes;
            foreach (var net in core.Networks)
            {
                net.LocalNode.AvatarSize = bytes.Length;
            }
            AvatarsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetLocalAvatar(Core core, byte[]? data)
    {
        if (core == null)
        {
            return;
        }

        if (data == null || data.Length == 0)
        {
            avatars.TryRemove(core.MyNodeID, out _);
            PersistLocalAvatar(null);
            foreach (var net in core.Networks)
            {
                net.LocalNode.AvatarSize = 0;
                net.SendInfoToTrustedNodes();
            }
        }
        else
        {
            avatars[core.MyNodeID] = data;
            PersistLocalAvatar(data);
            foreach (var net in core.Networks)
            {
                net.LocalNode.AvatarSize = data.Length;
                net.SendInfoToTrustedNodes();
            }
        }

        AvatarsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PersistLocalAvatar(byte[]? data)
    {
        try
        {
            if (customSaveBase64 != null)
            {
                customSaveBase64(data != null && data.Length > 0 ? Convert.ToBase64String(data) : string.Empty);
                return;
            }

            if (!string.IsNullOrWhiteSpace(dataDirectory))
            {
                Directory.CreateDirectory(dataDirectory);
                var path = Path.Combine(dataDirectory, "avatar.png");
                if (data == null || data.Length == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                else
                {
                    File.WriteAllBytes(path, data);
                }
            }
        }
        catch (Exception ex)
        {
            LoggingService.LogWarning("Failed to persist avatar: {0}", ex.Message);
        }
    }

    public void SetAvatar(string nodeId, byte[] data)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return;
        }
        if (data == null || data.Length == 0)
        {
            avatars.TryRemove(nodeId, out _);
        }
        else
        {
            avatars[nodeId] = data;
        }
        AvatarsChanged?.Invoke(this, EventArgs.Empty);
    }

    public byte[] GetAvatarBytes(string nodeId)
    {
        return avatars.TryGetValue(nodeId, out var bytes) ? bytes : Array.Empty<byte>();
    }

    public byte[] GetSmallAvatarBytes(string nodeId)
    {
        return GetAvatarBytes(nodeId);
    }

    public void UpdateMyAvatar()
    {
        AvatarsChanged?.Invoke(this, EventArgs.Empty);
    }
}
