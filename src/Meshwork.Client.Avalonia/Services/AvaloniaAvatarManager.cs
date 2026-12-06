using System;
using System.Collections.Concurrent;
using Meshwork.Backend.Core;

namespace Meshwork.Client.Avalonia.Services;

public class AvaloniaAvatarManager : IAvatarManager
{
    private readonly ConcurrentDictionary<string, byte[]> avatars = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? AvatarsChanged;

    public void SetAvatar(string nodeId, byte[] data)
    {
        avatars[nodeId] = data;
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
