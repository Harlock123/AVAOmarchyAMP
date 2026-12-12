using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Views;

/// <summary>One card in the theme picker, drawn in the theme's own colours.</summary>
public sealed class ThemeOption(string choice, ThemePalette p, string note)
{
    public string Choice { get; } = choice;
    public string Name { get; } = choice;
    public string Note { get; } = note;
    public IBrush Window { get; } = Brush(p.Background);
    public IBrush Text { get; } = Brush(p.BrightForeground);
    public IBrush Dim { get; } = Brush(p.DimForeground);
    public IBrush Edge { get; } = Brush(p.Muted);

    /// <summary>Panel, accent, then the visualizer's green, amber and red.</summary>
    public IReadOnlyList<IBrush> Swatches { get; } =
        [Brush(p.LighterBackground), Brush(p.Accent), Brush(p.Foreground), Brush(p.BarLow), Brush(p.BarMid), Brush(p.BarHigh)];

    private static SolidColorBrush Brush(string hex) => new(Color.Parse(hex));
}

/// <summary>
/// Pick a theme directly: every choice as a card showing its colours. Choosing one tries it on the
/// whole app at once; OK keeps it (the result is its name), Cancel or Escape puts back the old one (null).
/// </summary>
public partial class ThemeDialog : Window, System.ComponentModel.INotifyPropertyChanged
{
    public new event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private readonly ThemeService? _theme;
    private readonly string _original = BuiltInThemes.System;
    private bool _kept;

    public IReadOnlyList<ThemeOption> Options { get; } = [];

    public ThemeOption? Selected
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            if (value is not null) _theme?.Use(value.Choice);
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }

    public ThemeDialog() => InitializeComponent(); // for the designer

    public ThemeDialog(ThemeService theme, string current)
    {
        _theme = theme;
        _original = BuiltInThemes.Normalise(current);
        Options =
        [
            new ThemeOption(BuiltInThemes.System, theme.Resolve(BuiltInThemes.System), theme.SystemDescription),
            .. BuiltInThemes.All.Select(t => new ThemeOption(t.Name, t, t.Dark ? "Dark" : "Light")),
        ];
        Selected = Options.First(o => o.Choice == _original); // already in use: re-applying it changes nothing
        DataContext = this;
        InitializeComponent();
        Opened += (_, _) =>
        {
            Choices.ScrollIntoView(Selected!);
            Choices.Focus();
        };
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e) => Keep();

    private void OnOk(object? sender, RoutedEventArgs e) => Keep();

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void Keep()
    {
        _kept = true;
        Close(Selected?.Choice ?? _original);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_kept) _theme?.Use(_original); // closed any other way: back as it was
        base.OnClosed(e);
    }
}
