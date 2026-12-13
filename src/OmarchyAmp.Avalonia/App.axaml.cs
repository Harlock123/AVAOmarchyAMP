using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Avalonia.Views;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = AppSettings.Load();
            var theme = new ThemeService(this);
            theme.Start(settings.Theme);
            var player = OpenAlPlayer.CreateOrSilent();
            var vm = new MainViewModel(player, settings);
            vm.ThemeChosen += theme.Use;
            vm.AddPaths(desktop.Args ?? [], autoPlay: true);
            _ = vm.LoadStationsAsync();
            desktop.MainWindow = new MainWindow { DataContext = vm, ThemeSource = theme };
            // The control CLI (AVAOmarchyAMP next, status...) talks to this socket.
            var remote = RemoteServer.Start(new RemoteCommands(vm).HandleAsync);
            desktop.Exit += (_, _) => { remote?.Dispose(); theme.Dispose(); vm.Dispose(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
