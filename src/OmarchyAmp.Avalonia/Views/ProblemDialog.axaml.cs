using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Views;

/// <summary>Says what went wrong and why, in full, with a picture; the result is true to search again without SSL.</summary>
public partial class ProblemDialog : Window
{
    public ProblemDialog() => InitializeComponent(); // for the designer

    public ProblemDialog(Problem problem)
    {
        DataContext = problem;
        InitializeComponent();
        Opened += (_, _) => CloseButton.Focus();
    }

    private void OnDetails(object? sender, RoutedEventArgs e) => DetailsPanel.IsVisible = DetailsButton.IsChecked == true;

    private async void OnCopy(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not Problem p || Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync($"AVAOmarchyAMP {MusicLibrary.ClientVersion}\n{p.Title}\n{p.Reason}\n\n{p.Details}");
        CopyButton.Content = "Copied";
    }

    private void OnWithoutSsl(object? sender, RoutedEventArgs e) => Close(true);
    private void OnClose(object? sender, RoutedEventArgs e) => Close(false);
}
