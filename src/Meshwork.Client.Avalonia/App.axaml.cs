using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Meshwork.Client.Avalonia.ViewModels;
using Meshwork.Client.Avalonia.Views;

namespace Meshwork.Client.Avalonia;

public partial class App : Application
{
    public static Func<MainViewModel>? ViewModelFactory { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = (ViewModelFactory ?? (() => new MainViewModel()))();
            var window = new MainWindow
            {
                DataContext = vm
            };
            var trayIcon = TryCreateTrayIcon(desktop, window, vm);
            PropertyChangedEventHandler vmChanged = (_, args) =>
            {
                if (trayIcon != null && args.PropertyName is nameof(MainViewModel.TotalUnreadMessages) or nameof(MainViewModel.StatusSummary))
                {
                    trayIcon.ToolTipText = vm.TotalUnreadMessages > 0
                        ? $"Meshwork ({vm.TotalUnreadMessages} unread)"
                        : "Meshwork 3.0";
                }
            };
            vm.PropertyChanged += vmChanged;
            window.Closed += (_, _) =>
            {
                vm.PropertyChanged -= vmChanged;
                if (trayIcon != null)
                {
                    trayIcon.IsVisible = false;
                    trayIcon.Dispose();
                }
                vm.Dispose();
            };
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            var vm = (ViewModelFactory ?? (() => new MainViewModel()))();
            var view = new MainView
            {
                DataContext = vm
            };
            view.DetachedFromVisualTree += (_, _) => vm.Dispose();
            singleView.MainView = view;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static TrayIcon? TryCreateTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, Window window, MainViewModel vm)
    {
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://Meshwork.Client.Avalonia/Assets/tray_icon.png"));
            var menu = new NativeMenu();

            var showItem = new NativeMenuItem("Show / Hide Meshwork");
            showItem.Click += (_, _) =>
            {
                if (window.IsVisible)
                {
                    window.Hide();
                }
                else
                {
                    window.Show();
                    window.Activate();
                }
            };
            menu.Items.Add(showItem);

            var prefsItem = new NativeMenuItem("Preferences…");
            prefsItem.Click += (_, _) =>
            {
                if (!window.IsVisible) window.Show();
                window.Activate();
                vm.OpenPreferencesDialogCommand.Execute(null);
            };
            menu.Items.Add(prefsItem);

            menu.Items.Add(new NativeMenuItemSeparator());

            var quitItem = new NativeMenuItem("Quit Meshwork");
            quitItem.Click += (_, _) => desktop.Shutdown();
            menu.Items.Add(quitItem);

            var trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "Meshwork 3.0",
                Menu = menu,
                IsVisible = true
            };
            trayIcon.Clicked += (_, _) =>
            {
                if (!window.IsVisible)
                {
                    window.Show();
                }
                window.Activate();
            };

            TrayIcon.SetIcons(Current!, new TrayIcons { trayIcon });
            return trayIcon;
        }
        catch
        {
            // Headless or platform without tray support
            return null;
        }
    }
}
