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

    private void OnAutoArrangeClick(object? sender, RoutedEventArgs e)
    {
        NetworkMap.AutoArrange();
    }

    private void OnResetMapViewClick(object? sender, RoutedEventArgs e)
    {
        NetworkMap.ResetView();
    }

    private void OnChatInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.SendChatOrDmCommand.Execute(null);
            e.Handled = true;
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
