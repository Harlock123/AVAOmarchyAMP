using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Avalonia.Views;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Plugins;
using Avalonia.Threading;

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
            var player = OpenAlPlayer.CreateOrSilent(settings.OutputDevice);
            var vm = new MainViewModel(player, settings);
            vm.ThemeChosen += theme.Use;
            vm.AddPaths(desktop.Args ?? [], autoPlay: true);
            _ = vm.LoadStationsAsync();
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose; // visualizer windows don't keep it running
            desktop.MainWindow = new MainWindow { DataContext = vm, ThemeSource = theme };
            // The control CLI (AVAOmarchyAMP next, status...) talks to this socket.
            var commands = new RemoteCommands(vm);
            var remote = RemoteServer.Start(commands.HandleAsync);

            // Lua plugins: started off the UI thread, since each one's script runs as it starts.
            var bridge = new PluginBridge(vm, commands);
            var plugins = new PluginHost(PluginHost.DefaultFolder, Path.GetDirectoryName(AppSettings.DefaultPath)!, settings.Plugins, bridge);
            vm.PluginHost = commands.Plugins = plugins;
            plugins.Changed += () => Dispatcher.UIThread.Post(vm.RequestSave);
            bridge.Attach(plugins);
            _ = Task.Run(plugins.LoadAll);

            desktop.Exit += (_, _) => { remote?.Dispose(); bridge.Dispose(); plugins.Dispose(); theme.Dispose(); vm.Dispose(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
