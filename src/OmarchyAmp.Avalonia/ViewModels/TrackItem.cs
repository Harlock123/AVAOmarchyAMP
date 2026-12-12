using CommunityToolkit.Mvvm.ComponentModel;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>A playlist row.</summary>
public sealed partial class TrackItem(Track track, int number) : ObservableObject
{
    public Track Track { get; } = track;

    [ObservableProperty] public partial int Number { get; set; } = number;
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty] public partial string DurationText { get; set; } = track.Duration is { } d ? TimeText.Format(d) : "";

    public string Title => Track.Title;
}
