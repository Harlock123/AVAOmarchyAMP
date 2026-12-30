using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Views;

public sealed partial class MainWindow : Window
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _frameTimer;
    private TimeSpan _lastFrame;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.TryGetFiles() is { Length: > 0 } ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            Vm?.AddPaths(paths, autoPlay: true);
        });
        Scroller.SizeChanged += (_, _) => FitLayout();
        PlayerPanel.SizeChanged += (_, _) => FitLayout();
        EqualizerPanel.SizeChanged += (_, _) => FitLayout();
        EqualizerPanel.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) FitLayout(); };
        DataContextChanged += (_, _) =>
        {
            if (Vm is not { } vm) return;
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedTab)) FitLayout(); };
            vm.PopOutRequested += PopOut;
            vm.CloseVisualizersRequested += CloseVisualizers;
            vm.QuitRequested += Close;
            vm.ProblemRaised += ShowProblem;
            vm.Library.AddServerRequested += OnAddServer;
            vm.Library.ChooseDownloadsFolderRequested += ChooseDownloadsFolder;
        };
        // ~60 fps for the visualizer and clock.
        _frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => OnFrame());
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>The least room the playlist (or the radio tab, with its search and URL rows) gets before the window scrolls.</summary>
    private const double MinPlaylistHeight = 160;
    private const double MinRadioHeight = 300;

    /// <summary>
    /// Fills the window exactly when everything fits; otherwise grows past it (so the scroll bar
    /// appears) far enough to keep the playlist usable and the bottom bar clear of it.
    /// </summary>
    private void FitLayout()
    {
        var margin = LayoutRoot.Margin;
        var needed = margin.Top + margin.Bottom
                     + PlayerPanel.Bounds.Height
                     + (EqualizerPanel.IsVisible ? EqualizerPanel.Bounds.Height + EqualizerPanel.Margin.Top : 0)
                     + (Vm?.SelectedTab is 1 or 2 or 3 ? MinRadioHeight : MinPlaylistHeight) + 8
                     + BottomBar.Bounds.Height + BottomBar.Margin.Top;
        var target = Math.Max(Scroller.Bounds.Height, needed) - margin.Top - margin.Bottom;
        if (double.IsNaN(LayoutRoot.Height) || Math.Abs(LayoutRoot.Height - target) > 0.5) LayoutRoot.Height = target;
    }

    /// <summary>Set by the app: the visualizer follows its palette.</summary>
    public ThemeService? ThemeSource
    {
        get;
        set
        {
            if (field is not null) field.Changed -= Spectrum.SetPalette;
            field = value;
            if (value is null) return;
            Spectrum.SetPalette(value.Palette);
            value.Changed += Spectrum.SetPalette;
        }
    }

    /// <summary>The Theme button: a picker showing every theme in its own colours.</summary>
    private async void OnChooseTheme(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || ThemeSource is not { } theme) return;
        var chosen = await new ThemeDialog(theme, vm.ThemeChoice).ShowDialog<string?>(this);
        if (chosen is not null) vm.ThemeChoice = chosen;
    }

    /// <summary>The Output button: a menu of the outputs plugged in now, the one in use ticked.</summary>
    private void OnChooseOutput(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control button) return;
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        MenuItem Item(string header, string? device) => new()
        {
            Header = header,
            ToggleType = MenuItemToggleType.Radio,
            IsChecked = vm.OutputDevice == device,
            Command = new RelayCommand(() => vm.ChooseOutput(device)),
        };
        menu.Items.Add(Item("Default (the computer's choice)", null));
        var devices = vm.OutputDevices;
        if (devices.Count > 0) menu.Items.Add(new Separator());
        foreach (var d in devices) menu.Items.Add(Item(MainViewModel.ShortOutputName(d), d));
        menu.ShowAt(button);
    }

    /// <summary>The Plugins button: the plugins, on or off, and their settings.</summary>
    private async void OnPlugins(object? sender, RoutedEventArgs e)
    {
        if (Vm?.PluginHost is not { } host) { if (Vm is { } vm) vm.Status = "Plugins are still starting."; return; }
        await new PluginsDialog(new PluginsViewModel(host)).ShowDialog(this);
    }

    /// <summary>T: the next theme in the menu's order (back to System after the last).</summary>
    private void NextTheme()
    {
        if (Vm is not { } vm) return;
        var choices = BuiltInThemes.Choices.ToList();
        vm.ThemeChoice = choices[(choices.IndexOf(vm.ThemeChoice) + 1) % choices.Count];
        vm.Status = $"Theme: {vm.ThemeChoice}";
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _frameTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _frameTimer.Stop();
        CloseVisualizers(); // they go with the player
        if (ThemeSource is { } theme) theme.Changed -= Spectrum.SetPalette;
        base.OnClosed(e);
    }

    // ---- Visualizers in windows of their own ----

    /// <summary>Plenty, and a stop for a held-down P.</summary>
    public const int MaxVisualizers = 8;

    private readonly List<VisualizerWindow> _visualizers = [];

    public IReadOnlyList<VisualizerWindow> Visualizers => _visualizers;

    /// <summary>Opens a visualizer in its own window (bars, if the mode is Off).</summary>
    public bool PopOut(VisualizerMode mode)
    {
        if (_visualizers.Count >= MaxVisualizers)
        {
            if (Vm is { } vm) vm.Status = $"{MaxVisualizers} visualizer windows are open, which is the most there can be.";
            return false;
        }
        var window = new VisualizerWindow(this, ThemeSource, mode == VisualizerMode.Off ? VisualizerMode.Bars : mode);
        _visualizers.Add(window);
        window.Closed += (_, _) => _visualizers.Remove(window);
        window.Show(); // not Show(this): an owned window floats over the player instead of tiling
        return true;
    }

    public void CloseVisualizers()
    {
        foreach (var window in _visualizers.ToList()) window.Close();
    }

    private void OnFrame()
    {
        if (Vm is not { } vm) return;
        var now = _clock.Elapsed;
        var elapsed = (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        vm.Tick(elapsed);
        Spectrum.SetFrame(vm.Analyzer.Levels, vm.Analyzer.Peaks, vm.Wave, vm.Loudness);
        foreach (var window in _visualizers) window.SetFrame(vm.Analyzer.Levels, vm.Analyzer.Peaks, vm.Wave, vm.Loudness);
    }

    // Keys follow Winamp (Z X C V B) and cliamp (space, arrows, s, r).
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        HandleShortcut(e);
    }

    internal static bool IsCtrl(KeyEventArgs e) => e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

    /// <summary>The player's keys, pressed here or in a visualizer's window.</summary>
    internal void HandleShortcut(KeyEventArgs e)
    {
        if (e.Handled || Vm is not { } vm) return;
        var ctrl = IsCtrl(e);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl && e.Key == Key.L) { OpenUrlBox(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.Q) { e.Handled = true; Close(); return; }
        // Typing in a text box (the station filter, a URL) mustn't trigger the single-key shortcuts.
        if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) is not null && !ctrl) return;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.O when ctrl: OnOpenFiles(this, new RoutedEventArgs()); break;
            case Key.Space: vm.PlayPauseCommand.Execute(null); break;
            case Key.Z: vm.PreviousCommand.Execute(null); break;
            case Key.X: vm.PlayCommand.Execute(null); break;
            case Key.C: vm.PauseCommand.Execute(null); break;
            case Key.V when shift: vm.StopCommand.Execute(null); break;
            case Key.V: vm.CycleVisualizerCommand.Execute(null); break;
            case Key.P when shift: CloseVisualizers(); break;
            case Key.P when !ctrl: PopOut(vm.VisualizerMode); break;
            case Key.T: NextTheme(); break;
            case Key.B: vm.NextCommand.Execute(null); break;
            case Key.S: vm.ToggleShuffleCommand.Execute(null); break;
            case Key.M: vm.ToggleMonoCommand.Execute(null); break;
            case Key.OemOpenBrackets: vm.SlowerCommand.Execute(null); break;
            case Key.OemCloseBrackets: vm.FasterCommand.Execute(null); break;
            case Key.OemPipe or Key.OemBackslash: vm.ResetSpeedCommand.Execute(null); break;
            case Key.E when shift: vm.Equalizer.CyclePreset(+1); vm.EqualizerVisible = true; break;
            case Key.E: vm.ToggleEqualizerCommand.Execute(null); break;
            case Key.R: vm.CycleRepeatCommand.Execute(null); break;
            case Key.Left: vm.SeekBy(shift ? -30 : -5); break;
            case Key.Right: vm.SeekBy(shift ? 30 : 5); break;
            case Key.Up when ctrl: vm.NudgeVolume(0.05); break;
            case Key.Down when ctrl: vm.NudgeVolume(-0.05); break;
            case Key.Add or Key.OemPlus: vm.NudgeVolume(0.05); break;
            case Key.Subtract or Key.OemMinus: vm.NudgeVolume(-0.05); break;
            case Key.Delete when vm.SelectedTab == 0: vm.RemoveSelected(); break;
            case Key.Enter when vm.SelectedIndex >= 0: vm.PlayIndex(vm.SelectedIndex); break;
            default: e.Handled = false; break;
        }
    }

    private void OpenUrlBox()
    {
        if (Vm is not { } vm) return;
        vm.SelectedTab = 1;
        Dispatcher.UIThread.Post(() => UrlBox.Focus(), DispatcherPriority.Input);
    }

    private void OnPlaylistTab(object? sender, RoutedEventArgs e) => SelectTab(sender, 0);

    private void OnRadioTab(object? sender, RoutedEventArgs e) => SelectTab(sender, 1);

    private void OnLibraryTab(object? sender, RoutedEventArgs e) => SelectTab(sender, 2);

    private void OnWebTab(object? sender, RoutedEventArgs e)
    {
        SelectTab(sender, 3);
        if (Vm?.Web.HasList == false) Dispatcher.UIThread.Post(() => WebQuery.Focus(), DispatcherPriority.Input);
    }

    private void OnWebQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter) { vm.Web.SearchCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Down && vm.Web.HasList) { WebList.Focus(); e.Handled = true; }
    }

    private void OnWebDoubleTapped(object? sender, TappedEventArgs e) => Vm?.Web.OpenSelectedCommand.Execute(null);

    private void OnWebKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var web = vm.Web;
        if (e.Key == Key.Enter || (e.Key == Key.Right && web.Selected is { IsFolder: true })) web.OpenSelectedCommand.Execute(null);
        else if (e.Key is Key.Back or Key.Left) web.BackCommand.Execute(null);
        else if (e.Key == Key.F5) web.RefreshCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    /// <summary>The Library tab's "+ Server": sign in, then show the new server.</summary>
    private bool _showingProblem;

    /// <summary>One at a time: anything that fails while a dialog is up is still in the status line.</summary>
    private async void ShowProblem(Problem problem)
    {
        if (_showingProblem || !IsVisible) return;
        _showingProblem = true;
        bool withoutSsl;
        try { withoutSsl = await new ProblemDialog(problem).ShowDialog<bool>(this); }
        finally { _showingProblem = false; }
        if (withoutSsl) Vm?.Radio.SearchWithoutSsl();
    }

    private async void OnAddServer()
    {
        if (Vm is not { } vm) return;
        var server = await new ServerDialog(LibraryHttp ?? global::OmarchyAmp.Audio.HttpSource.Client).ShowDialog<MediaServer?>(this);
        if (server is null) return;
        vm.Library.AddSignedIn(server);
        vm.Status = $"Signed in to {server.Name}.";
    }

    /// <summary>How the sign-in dialog reaches servers; null for the app's own client (tests set it).</summary>
    public HttpClient? LibraryHttp { get; set; }

    private void OnLibraryDoubleTapped(object? sender, TappedEventArgs e) => Vm?.Library.OpenSelectedCommand.Execute(null);

    private void OnLibraryKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var library = vm.Library;
        if (e.Key == Key.Enter || (e.Key == Key.Right && library.Selected is { IsFolder: true })) library.OpenSelectedCommand.Execute(null);
        else if (e.Key is Key.Back or Key.Left) library.BackCommand.Execute(null);
        else if (e.Key == Key.F5) library.RefreshCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    private void SelectTab(object? sender, int tab)
    {
        if (Vm is { } vm) vm.SelectedTab = tab;
        // Clicking the tab that's already open would un-check it; keep it checked (the binding stays).
        if (sender is ToggleButton button) button.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
    }

    private void OnStationDoubleTapped(object? sender, TappedEventArgs e) => Vm?.Radio.PlaySelectedCommand.Execute(null);

    private void OnStationListKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter) { vm.Radio.PlaySelectedCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Right && vm.Radio.Selected is { HasTracks: true }) { vm.Radio.OpenTracksCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.Delete) { vm.Radio.RemoveSelectedCommand.Execute(null); e.Handled = true; }
    }

    private void OnStationTrackDoubleTapped(object? sender, TappedEventArgs e) => Vm?.Radio.PlaySelectedTrackCommand.Execute(null);

    private void OnStationTrackKeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        if (e.Key == Key.Enter) { vm.Radio.PlaySelectedTrackCommand.Execute(null); e.Handled = true; }
        else if (e.Key is Key.Back or Key.Left) { vm.Radio.BackToStationsCommand.Execute(null); e.Handled = true; }
    }

    private void OnStationFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Vm is not { } vm || vm.Radio.ShowingTracks) return;
        vm.Radio.SearchOnlineCommand.Execute(null);
        e.Handled = true;
    }

    private void OnUrlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Vm is not { } vm) return;
        vm.Radio.PlayUrlCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPlaylistDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Vm is { SelectedIndex: >= 0 } vm) vm.PlayIndex(vm.SelectedIndex);
    }

    private void OnBandReset(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: EqBandViewModel band }) band.GainDb = 0;
    }

    private void OnPreampReset(object? sender, TappedEventArgs e)
    {
        if (Vm is { } vm) vm.Equalizer.PreampDb = 0;
    }

    private void OnSpeedWheel(object? sender, PointerWheelEventArgs e)
    {
        Vm?.NudgeSpeed(e.Delta.Y > 0 ? 0.05 : -0.05);
        e.Handled = true;
    }

    private void OnTimePressed(object? sender, PointerPressedEventArgs e) => Vm?.ToggleTimeModeCommand.Execute(null);

    private void OnVisualizerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control anchor) return;
        if (!e.GetCurrentPoint(anchor).Properties.IsRightButtonPressed)
        {
            vm.CycleVisualizerCommand.Execute(null);
            return;
        }
        // Right-click: every visualizer, the current one ticked, and windows of their own.
        e.Handled = true;
        var menu = new ContextMenu();
        foreach (var item in ModeItems(vm.VisualizerMode, vm.ChooseVisualizer, withOff: true)) menu.Items.Add(item);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "Pop out in its own window  (P)", Command = new RelayCommand(() => PopOut(vm.VisualizerMode)) });
        menu.Items.Add(new MenuItem { Header = "Pop out another", ItemsSource = ModeItems(null, mode => PopOut(mode), withOff: false) });
        if (_visualizers.Count > 0)
            menu.Items.Add(new MenuItem { Header = "Close every visualizer window  (Shift+P)", Command = new RelayCommand(CloseVisualizers) });
        menu.Open(anchor);
    }

    /// <summary>A menu item for each visualizer; with a <paramref name="current"/> one, that is ticked.</summary>
    internal static List<MenuItem> ModeItems(VisualizerMode? current, Action<VisualizerMode> choose, bool withOff) =>
        Enum.GetValues<VisualizerMode>().Where(mode => withOff || mode != VisualizerMode.Off).Select(mode => new MenuItem
        {
            Header = $"{mode}  \u00b7  {VisualizerModes.Describe(mode)}",
            ToggleType = current is null ? MenuItemToggleType.None : MenuItemToggleType.Radio,
            IsChecked = mode == current,
            Command = new RelayCommand(() => choose(mode)),
        }).ToList();

    private async void OnOpenFiles(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add music",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Audio and playlists") { Patterns = Playlist.SupportedExtensions.Concat(PlaylistFiles.Extensions).Select(x => "*" + x).ToList() },
                FilePickerFileTypes.All,
            ],
        });
        Vm?.AddPaths(files.Select(f => f.TryGetLocalPath()).OfType<string>(), autoPlay: true);
    }

    // ---- Downloads ----

    private void OnDownloadSelected(object? sender, RoutedEventArgs e)
    {
        Vm?.DownloadTracks(SelectedPlaylistRows());
    }

    private List<int> SelectedPlaylistRows()
    {
        var selected = PlaylistBox.Selection.SelectedIndexes.ToList();
        if (selected.Count == 0 && Vm is { SelectedIndex: >= 0 and var index }) selected.Add(index);
        return selected;
    }

    private async void OnDownloadSelectedTo(object? sender, RoutedEventArgs e)
    {
        // Picked before the folder dialog, so what's selected when it closes doesn't matter.
        var selected = SelectedPlaylistRows();
        if (Vm is { } vm && await PickFolder("Download to") is { } folder) vm.DownloadTracks(selected, folder);
    }

    private void OnDownloadStationTracks(object? sender, RoutedEventArgs e) => Vm?.DownloadListTracks(Vm.Radio.PickedTracks);

    private async void OnDownloadStationTracksTo(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        var picked = vm.Radio.PickedTracks;
        if (picked.Count == 0) vm.DownloadListTracks(picked); // says to select some
        else if (await PickFolder("Download to") is { } folder) vm.DownloadListTracks(picked, folder);
    }

    private void OnDownloadAllStationTracks(object? sender, RoutedEventArgs e) =>
        Vm?.DownloadListTracks(Vm.Radio.Tracks.Select(t => t.Track).ToList());

    private void OnDownloadAll(object? sender, RoutedEventArgs e) => Vm?.DownloadTracks(Enumerable.Range(0, Vm.Tracks.Count));

    private void OnShowDownloads(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        vm.SelectedTab = 2;
        if (vm.Library.Servers.FirstOrDefault(s => s.IsDownloads) is { } downloads)
        {
            if (vm.Library.Server == downloads) vm.Library.RefreshCommand.Execute(null);
            else vm.Library.Server = downloads;
        }
    }

    private void OnChooseDownloadsFolder(object? sender, RoutedEventArgs e) => ChooseDownloadsFolder();

    private async void ChooseDownloadsFolder()
    {
        if (await PickFolder("Where downloads go") is { } path && Vm is { } vm) vm.DownloadFolder = path;
    }

    private async Task<string?> PickFolder(string title)
    {
        if (Vm is not { } vm) return null;
        var start = Directory.Exists(vm.DownloadFolder) ? await StorageProvider.TryGetFolderFromPathAsync(vm.DownloadFolder) : null;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title, AllowMultiple = false, SuggestedStartLocation = start,
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Add a music folder", AllowMultiple = false });
        Vm?.AddPaths(folders.Select(f => f.TryGetLocalPath()).OfType<string>(), autoPlay: true);
    }
}
