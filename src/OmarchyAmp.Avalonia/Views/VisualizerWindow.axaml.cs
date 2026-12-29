using Avalonia.Controls;
using Avalonia.Input;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.Services;

namespace OmarchyAmp.Avalonia.Views;

/// <summary>
/// A visualizer in a window of its own, with its own mode. <see cref="MainWindow"/> opens it, feeds it
/// frames, and closes it with the player. It has no owner window, so a tiling desktop tiles it.
/// </summary>
public sealed partial class VisualizerWindow : Window
{
    private readonly MainWindow? _player;
    private readonly ThemeService? _theme;

    public VisualizerWindow() => InitializeComponent(); // for the XAML loader

    public VisualizerWindow(MainWindow player, ThemeService? theme, VisualizerMode mode) : this()
    {
        _player = player;
        _theme = theme;
        Mode = mode;
        if (theme is null) return;
        Spectrum.SetPalette(theme.Palette);
        theme.Changed += Spectrum.SetPalette;
    }

    public VisualizerMode Mode
    {
        get => Spectrum.Mode;
        set
        {
            Spectrum.Mode = value;
            Title = $"{value} \u00b7 AVAOmarchyAMP visualizer";
        }
    }

    public void SetFrame(float[] levels, float[] peaks, float[] wave, (double Left, double Right) loudness) =>
        Spectrum.SetFrame(levels, peaks, wave, loudness);

    protected override void OnClosed(EventArgs e)
    {
        if (_theme is { } theme) theme.Changed -= Spectrum.SetPalette;
        base.OnClosed(e);
    }

    /// <summary>The next one, passing over Off: an empty window is no use.</summary>
    private void NextMode()
    {
        var next = VisualizerModes.Next(Mode);
        Mode = next == VisualizerMode.Off ? VisualizerModes.Next(next) : next;
    }

    private void ToggleFullScreen() =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.V when e.KeyModifiers == KeyModifiers.None: NextMode(); break;
            case Key.F or Key.F11: ToggleFullScreen(); break;
            case Key.Escape when WindowState == WindowState.FullScreen: ToggleFullScreen(); break;
            case Key.Escape: Close(); break;
            case Key.W when MainWindow.IsCtrl(e): Close(); break;
            // These act on the playlist or open something in the player, which may be out of sight.
            case Key.Delete or Key.Enter: break;
            case Key.O or Key.L when MainWindow.IsCtrl(e): break;
            default:
                e.Handled = false;
                _player?.HandleShortcut(e); // play, pause, volume, quit...
                break;
        }
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e) => ToggleFullScreen();

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control anchor || !e.GetCurrentPoint(anchor).Properties.IsRightButtonPressed) return;
        e.Handled = true;
        var menu = new ContextMenu();
        foreach (var item in MainWindow.ModeItems(Mode, mode => Mode = mode, withOff: false)) menu.Items.Add(item);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = WindowState == WindowState.FullScreen ? "Leave full screen  (F)" : "Full screen  (F)", Command = new RelayCommand(ToggleFullScreen) });
        menu.Items.Add(new MenuItem { Header = "Close this window  (Esc)", Command = new RelayCommand(Close) });
        menu.Items.Add(new MenuItem { Header = "Close every visualizer window  (Shift+P)", Command = new RelayCommand(() => _player?.CloseVisualizers()) });
        menu.Items.Add(new MenuItem { Header = "Quit AVAOmarchyAMP  (Ctrl+Q)", Command = new RelayCommand(() => _player?.Close()) });
        menu.Open(anchor);
    }
}
