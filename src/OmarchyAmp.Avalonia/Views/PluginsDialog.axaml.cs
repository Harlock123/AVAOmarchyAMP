using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using OmarchyAmp.Avalonia.ViewModels;

namespace OmarchyAmp.Avalonia.Views;

/// <summary>The Plugins button's dialog.</summary>
public sealed partial class PluginsDialog : Window
{
    public PluginsDialog() => InitializeComponent();

    public PluginsDialog(PluginsViewModel vm) : this() => DataContext = vm;

    private PluginsViewModel? Vm => DataContext as PluginsViewModel;

    private void OnFieldLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PluginFieldItem field }) Vm?.SaveField(field);
    }

    private void OnFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not Control { DataContext: PluginFieldItem field }) return;
        Vm?.SaveField(field);
        e.Handled = true;
    }

    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        Directory.CreateDirectory(vm.Folder);
        await Launcher.LaunchUriAsync(new Uri(Path.GetFullPath(vm.Folder)));
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        Vm?.Detach();
        base.OnClosed(e);
    }
}
