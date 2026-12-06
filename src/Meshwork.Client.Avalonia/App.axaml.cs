using System;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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
            window.Closed += (_, _) => vm.Dispose();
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
}
