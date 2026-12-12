using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>One EQ slider.</summary>
public sealed partial class EqBandViewModel(string label, Action changed) : ObservableObject
{
    public string Label { get; } = label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GainText))]
    public partial double GainDb { get; set; }

    public string GainText => GainDb == 0 ? "0" : GainDb.ToString("+0.#;-0.#");

    partial void OnGainDbChanged(double value) => changed();
}

/// <summary>
/// The equalizer panel: on/off, preset, preamp and ten bands. Every change goes straight to the
/// player's <see cref="Equalizer"/> (heard within about a quarter of a second) and to
/// <see cref="Settings"/>, which the curve draws and the app saves.
/// </summary>
public sealed partial class EqualizerViewModel : ObservableObject
{
    private readonly Equalizer _equalizer;
    private bool _quiet; // while the code sets several values at once

    public EqualizerViewModel(Equalizer equalizer, EqualizerSettings initial)
    {
        _equalizer = equalizer;
        Bands = new ObservableCollection<EqBandViewModel>(Equalizer.BandLabels.Select(l => new EqBandViewModel(l, OnBandChanged)));
        Apply(initial);
    }

    public ObservableCollection<EqBandViewModel> Bands { get; }

    public IReadOnlyList<string> PresetNames { get; } = [.. EqualizerPreset.All.Select(p => p.Name), EqualizerPreset.Custom];

    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial double PreampDb { get; set; }
    [ObservableProperty] public partial string SelectedPreset { get; set; } = "Flat";
    [ObservableProperty] public partial EqualizerSettings Settings { get; set; } = EqualizerSettings.Flat;

    public string PreampText => PreampDb == 0 ? "0" : PreampDb.ToString("+0.#;-0.#");

    /// <summary>Raised after any change, for saving.</summary>
    public event Action? Changed;

    partial void OnEnabledChanged(bool value) => Push();

    partial void OnPreampDbChanged(double value)
    {
        OnPropertyChanged(nameof(PreampText));
        Push();
    }

    partial void OnSelectedPresetChanged(string value)
    {
        if (_quiet || EqualizerPreset.Find(value) is not { } preset) return;
        _quiet = true;
        for (var i = 0; i < Bands.Count; i++) Bands[i].GainDb = preset.GainsDb[i];
        _quiet = false;
        Push();
    }

    private void OnBandChanged()
    {
        if (_quiet) return;
        _quiet = true;
        SelectedPreset = EqualizerPreset.NameFor(Bands.Select(b => b.GainDb).ToArray());
        _quiet = false;
        Push();
    }

    [RelayCommand]
    private void Reset()
    {
        _quiet = true;
        PreampDb = 0;
        _quiet = false;
        SelectedPreset = "Flat";
        Push();
    }

    /// <summary>Steps through the presets (skipping "Custom"), wrapping at either end.</summary>
    public void CyclePreset(int step)
    {
        var all = EqualizerPreset.All;
        var index = all.ToList().FindIndex(p => p.Name == SelectedPreset);
        SelectedPreset = all[((index < 0 ? 0 : index + step) % all.Count + all.Count) % all.Count].Name;
    }

    private void Apply(EqualizerSettings s)
    {
        _quiet = true;
        Enabled = s.Enabled;
        PreampDb = s.PreampDb;
        for (var i = 0; i < Bands.Count; i++) Bands[i].GainDb = i < s.GainsDb.Count ? s.GainsDb[i] : 0;
        SelectedPreset = EqualizerPreset.NameFor(s.GainsDb);
        _quiet = false;
        Push();
    }

    private void Push()
    {
        if (_quiet) return;
        Settings = new EqualizerSettings(Enabled, PreampDb, Bands.Select(b => b.GainDb).ToArray(), SelectedPreset);
        _equalizer.Set(Settings);
        Changed?.Invoke();
    }
}
