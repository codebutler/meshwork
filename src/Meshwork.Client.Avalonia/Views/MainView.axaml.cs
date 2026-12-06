using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null && !string.IsNullOrEmpty(vm.MyInviteUri))
        {
            await clipboard.SetTextAsync(vm.MyInviteUri);
            vm.StatusBanner = "Copied invite URI to clipboard.";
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
