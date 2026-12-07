using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Meshwork.Client.Avalonia.ViewModels;

namespace Meshwork.Client.Avalonia.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
        NetworkMap.NodeDoubleClicked += _ =>
        {
            if (DataContext is MainViewModel vm)
            {
                vm.OpenDirectMessageCommand.Execute(null);
            }
        };
    }

    private void OnQuitMenuClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window win)
        {
            win.Close();
        }
    }

    private async void OnCopyInviteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null && !string.IsNullOrEmpty(vm.MyInviteUri))
            {
                await clipboard.SetTextAsync(vm.MyInviteUri);
                vm.StatusBanner = "Copied invite URI to clipboard.";
            }
            else
            {
                vm.StatusBanner = "Clipboard is not available on this platform.";
            }
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Clipboard copy failed: {ex.Message}";
        }
    }

    private async Task<string?> PickFolderPathAsync(string title)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null || !storage.CanPickFolder)
        {
            return null;
        }

        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    private async void OnBrowseDownloadDirClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var path = await PickFolderPathAsync("Select Completed Downloads Folder");
            if (!string.IsNullOrEmpty(path)) vm.SettingsDownloadDir = path;
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Folder picker failed: {ex.Message}";
        }
    }

    private async void OnBrowseIncompleteDirClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var path = await PickFolderPathAsync("Select Incomplete Downloads Folder");
            if (!string.IsNullOrEmpty(path)) vm.SettingsIncompleteDir = path;
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Folder picker failed: {ex.Message}";
        }
    }

    private async void OnBrowseSharedFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var path = await PickFolderPathAsync("Select Folder to Share");
            if (!string.IsNullOrEmpty(path))
            {
                vm.NewSharedFolderPath = path;
                vm.AddSharedFolderCommand.Execute(null);
            }
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Folder picker failed: {ex.Message}";
        }
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => NetworkMap.ZoomIn();
    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => NetworkMap.ZoomOut();
    private void OnAutoArrangeClick(object? sender, RoutedEventArgs e) => NetworkMap.AutoArrange();
    private void OnResetMapViewClick(object? sender, RoutedEventArgs e) => NetworkMap.ResetView();

    private void OnToolbarSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.RunToolbarSearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnSearchInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.RunSearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.SendChatOrDmCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnCopyPrivateKeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null && !string.IsNullOrEmpty(vm.CurrentPrivateKeyBase64))
            {
                await clipboard.SetTextAsync(vm.CurrentPrivateKeyBase64);
                vm.StatusBanner = "Copied Ed25519 private key backup to clipboard — keep it secret!";
            }
            else
            {
                vm.StatusBanner = "Clipboard is not available on this platform.";
            }
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Clipboard copy failed: {ex.Message}";
        }
    }

    private async void OnChooseAvatarClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage == null || !storage.CanOpen)
            {
                vm.StatusBanner = "File picker is not available on this platform.";
                return;
            }

            var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose Avatar Image",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"]
                    }
                ]
            });

            if (picked.Count == 0)
            {
                return;
            }

            await using var stream = await picked[0].OpenReadAsync();
            using var ms = new System.IO.MemoryStream();
            await stream.CopyToAsync(ms);
            vm.SetLocalAvatarBytes(ms.ToArray());
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Avatar selection failed: {ex.Message}";
        }
    }

    private void OnGroupedUserPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: PeerSummaryItem peer })
        {
            vm.SelectGroupedPeerCommand.Execute(peer);
        }
    }

    private void OnGroupedUserDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is Control { DataContext: PeerSummaryItem peer })
        {
            vm.SelectGroupedPeerCommand.Execute(peer);
            vm.OpenDirectMessageCommand.Execute(null);
        }
    }

    private void OnTransfersGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedTransfer != null)
        {
            vm.OpenTransferDetailsDialogCommand.Execute(null);
        }
    }

    private void OnTrustedFriendsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedTrustedPeer != null)
        {
            vm.OpenEditFriendDialogCommand.Execute(null);
        }
    }

    private void OnUsersListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.OpenDirectMessageCommand.Execute(null);
        }
    }

    private void OnChatRoomListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.JoinSelectedListedRoomCommand.Execute(null);
        }
    }

    private void OnSearchGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.DownloadSelectedSearchResultCommand.Execute(null);
        }
    }

    private void OnBrowseGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || vm.SelectedBrowseItem == null)
        {
            return;
        }

        if (vm.SelectedBrowseItem.IsDirectory)
        {
            vm.OpenSelectedDirectoryCommand.Execute(null);
        }
        else
        {
            vm.DownloadSelectedFileCommand.Execute(null);
        }
    }
}
