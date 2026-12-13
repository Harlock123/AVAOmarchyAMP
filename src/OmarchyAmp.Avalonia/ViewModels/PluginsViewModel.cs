using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Core.Plugins;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>One of a plugin's settings, as a text box.</summary>
public sealed partial class PluginFieldItem(string plugin, PluginField field, string value) : ObservableObject
{
    public string Plugin { get; } = plugin;
    public PluginField Field { get; } = field;
    public string Label => Field.Label;
    public bool Secret => Field.Secret;
    public char PasswordChar => Field.Secret ? '•' : '\0';
    [ObservableProperty] public partial string Value { get; set; } = value;
    /// <summary>The value last saved, to tell an edit from a refresh.</summary>
    public string Saved { get; set; } = value;
}

/// <summary>A plugin in the list.</summary>
public sealed partial class PluginItem : ObservableObject
{
    public PluginItem(PluginInfo info, IReadOnlyDictionary<string, string> config, IReadOnlyList<string> log)
    {
        Info = info;
        Enabled = info.Enabled;
        Fields = new(info.Manifest?.Fields.Select(f => new PluginFieldItem(info.Id, f, config.GetValueOrDefault(f.Key, ""))) ?? []);
        Log = log.Count == 0 ? "Nothing logged yet." : string.Join(Environment.NewLine, log.TakeLast(12));
    }

    public PluginInfo Info { get; }
    public string Id => Info.Id;
    public string Name => Info.Name;
    public string Version => Info.Manifest is { } m ? (m.Version.Length > 0 ? $"{m.Version} · {m.RuntimeName}" : m.RuntimeName) : "";
    public string Description => Info.Manifest?.Description ?? "";
    public bool HasDescription => Description.Length > 0;

    public string StateText => Info.State switch
    {
        PluginState.Running => "Running",
        PluginState.NeedsApproval => "Changed: turn it on again to approve",
        PluginState.Failed => Info.Enabled ? "Didn't start" : "Can't be loaded",
        _ => "Off",
    };

    public bool IsRunning => Info.State == PluginState.Running;
    public string? Problem => Info.Problem;
    public bool HasProblem => Info.Problem is not null;
    public bool CanEnable => Info.Manifest is not null;

    /// <summary>"It may: control playback, … · use the internet", or that it needs nothing.</summary>
    public string PermissionsText => Info.Manifest is not { } m ? ""
        : m.Permissions.Count == 0 ? "Needs no permissions: it can read what's playing and show messages."
        : OmarchyAmp.Avalonia.Services.RemoteCommands.PermissionsText(m);

    public string CommandsText => Info.Commands.Count == 0 ? "" : $"Commands: AVAOmarchyAMP plugins call {Id} {string.Join(" | ", Info.Commands)}";
    public bool HasCommands => Info.Commands.Count > 0;

    public ObservableCollection<PluginFieldItem> Fields { get; }
    public bool HasFields => Fields.Count > 0;
    public string Log { get; }

    [ObservableProperty] public partial bool Enabled { get; set; }
}

/// <summary>
/// The Plugins dialog: every plugin in the folder, an on/off switch (turning one on approves it
/// as it is, with the permissions it lists), its settings, and its recent log. Changes run off
/// the UI thread, since a plugin's script runs as it starts.
/// </summary>
public sealed partial class PluginsViewModel : ObservableObject
{
    private readonly PluginHost _host;
    private bool _refreshing;

    public PluginsViewModel(PluginHost host)
    {
        _host = host;
        host.Changed += OnChanged;
        Refresh();
    }

    public ObservableCollection<PluginItem> Plugins { get; } = [];
    public string Folder => _host.Folder;

    [ObservableProperty] public partial PluginItem? Selected { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial string Message { get; set; } = "";

    public bool IsEmpty => Plugins.Count == 0;

    private void OnChanged() => Dispatcher.UIThread.Post(Refresh);

    public void Detach() => _host.Changed -= OnChanged;

    public void Refresh()
    {
        var keep = Selected?.Id;
        _refreshing = true;
        foreach (var item in Plugins) item.PropertyChanged -= OnItemChanged;
        Plugins.Clear();
        foreach (var info in _host.Plugins)
        {
            var item = new PluginItem(info, _host.ConfigOf(info.Id), _host.RecentLog(info.Id));
            item.PropertyChanged += OnItemChanged;
            Plugins.Add(item);
        }
        Selected = Plugins.FirstOrDefault(p => p.Id == keep) ?? Plugins.FirstOrDefault();
        _refreshing = false;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private async void OnItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_refreshing || e.PropertyName != nameof(PluginItem.Enabled) || sender is not PluginItem item) return;
        var on = item.Enabled;
        await RunAsync(() =>
        {
            var info = on ? _host.Enable(item.Id) : _host.Disable(item.Id);
            return !on ? $"Turned off {info.Name}."
                : info.State == PluginState.Running ? $"Turned on {info.Name}."
                : $"{info.Name} didn't start: {info.Problem}";
        });
    }

    /// <summary>Saves a changed setting (on leaving its box, or Enter); a running plugin restarts to read it.</summary>
    public async void SaveField(PluginFieldItem field)
    {
        if (field.Value == field.Saved) return;
        field.Saved = field.Value;
        await RunAsync(() =>
        {
            _host.SetConfig(field.Plugin, field.Field.Key, field.Value);
            return $"Saved {field.Label}.";
        });
    }

    [RelayCommand]
    private Task Reload() => RunAsync(() =>
    {
        _host.LoadAll();
        var running = _host.Plugins.Count(p => p.State == PluginState.Running);
        return running == 1 ? "1 plugin running." : $"{running} plugins running.";
    });

    private async Task RunAsync(Func<string> work)
    {
        Busy = true;
        try { Message = await Task.Run(work); }
        catch (PluginException ex) { Message = ex.Message; }
        finally
        {
            Busy = false;
            Refresh();
        }
    }
}
