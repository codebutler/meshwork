using System;
using System.IO;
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
        NetworkMap.ContextMenuRequested += (node, _) =>
        {
            if (DataContext is not MainViewModel vm)
            {
                return;
            }
            if (node != null)
            {
                vm.SelectedMapNode = node;
                if (Resources.TryGetResource("ClassicUserContextMenu", ActualThemeVariant, out var res) && res is ContextMenu userMenu)
                {
                    userMenu.DataContext = vm;
                    userMenu.Open(NetworkMap);
                }
            }
            else
            {
                if (Resources.TryGetResource("ClassicMapContextMenu", ActualThemeVariant, out var res) && res is ContextMenu mapMenu)
                {
                    mapMenu.DataContext = vm;
                    mapMenu.Open(NetworkMap);
                }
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

    private async void OnCopyPublicKeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
            {
                await clipboard.SetTextAsync(vm.BuildClassicPublicKeyClipboardText());
                vm.StatusBanner = "The clipboard has been set.";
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

    private async void OnSavePublicKeyFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage == null || !storage.CanSave)
            {
                vm.StatusBanner = "File save dialog is not available on this platform.";
                return;
            }
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save Public Key...",
                SuggestedFileName = $"{vm.LocalNickName}.mpk",
                DefaultExtension = "mpk"
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(vm.BuildClassicArmoredPublicKey());
            vm.StatusBanner = $"Saved public key to {file.Name}.";
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Save public key failed: {ex.Message}";
        }
    }

    private async void OnImportPublicKeyFileClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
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
                Title = "Select Public Key",
                AllowMultiple = false
            });
            if (picked.Count == 0) return;
            await using var stream = await picked[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync();
            vm.ImportPublicKeyFileContent(text);
        }
        catch (Exception ex)
        {
            vm.StatusBanner = $"Failed to import public key: {ex.Message}";
        }
    }

    private void OnToolbarSearchScopeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control anchor) return;
        var menu = new ContextMenu();
        var allItem = new MenuItem { Header = "All Networks" };
        allItem.Click += (_, _) => vm.SetToolbarSearchScopeCommand.Execute(null);
        menu.Items.Add(allItem);
        menu.Items.Add(new Separator());
        foreach (var net in vm.Networks)
        {
            var captured = net;
            var item = new MenuItem { Header = captured.NetworkName };
            item.Click += (_, _) => vm.SetToolbarSearchScopeCommand.Execute(captured);
            menu.Items.Add(item);
        }
        menu.Open(anchor);
    }

    private void OnUserInfoActionsClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not Control anchor) return;
        if (Resources.TryGetResource("UserInfoActionsMenu", ActualThemeVariant, out var res) && res is ContextMenu menu)
        {
            menu.DataContext = vm;
            menu.Open(anchor);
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
            var path = await PickFolderPathAsync("Move completed downloads to");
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
            var path = await PickFolderPathAsync("Save downloaded files to");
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
            var path = await PickFolderPathAsync("Select Folder");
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

    private void OnToolbarSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.RunToolbarSearchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnNewSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.ExecuteNewSearchPageSubmitCommand.Execute(null);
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
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && DataContext is MainViewModel vm)
        {
            vm.SendChatOrDmCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnConnectToKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.ConnectFromClassicDialogCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnJoinChatKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && vm.CanJoinChatroom)
        {
            vm.JoinOrCreateChatCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnChatPasswordPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.ConfirmChatRoomPasswordCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnAddNetworkKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.ConfirmAddNetworkDialogCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDownloadKeyUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm && !vm.IsDownloadingPublicKey)
        {
            vm.ConfirmDownloadPublicKeyCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnCopyPrivateKeyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null && !string.IsNullOrEmpty(vm.CurrentPrivateKeyBase64))
            {
                await clipboard.SetTextAsync(vm.CurrentPrivateKeyBase64);
                vm.StatusBanner = "Copied Ed25519 private key backup to clipboard.";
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
        if (DataContext is not MainViewModel vm) return;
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
                Title = "Select Image",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Images")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"]
                    }
                ]
            });

            if (picked.Count == 0) return;

            await using var stream = await picked[0].OpenReadAsync();
            using var ms = new MemoryStream();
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

    private void OnMemosGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedMemo != null)
        {
            vm.OpenMemoWindowCommand.Execute(vm.SelectedMemo);
        }
    }

    private void OnTransfersGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedTransfer != null)
        {
            vm.OpenTransferDetailsDialogCommand.Execute(null);
        }
    }

    private void OnNetworksListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedNetworkItem != null)
        {
            vm.OpenEditNetworkDialogCommand.Execute(vm.SelectedNetworkItem);
        }
    }

    private void OnEditNetworkFriendsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainViewModel vm && vm.SelectedEditNetworkPeer != null)
        {
            vm.OpenEditFriendFromEditNetworkCommand.Execute(vm.SelectedEditNetworkPeer);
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
