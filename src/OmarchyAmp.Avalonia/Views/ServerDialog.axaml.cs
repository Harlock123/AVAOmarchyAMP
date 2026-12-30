using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.ComponentModel;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Views;

/// <summary>The sign-in form's fields; the labels and hints follow the kind of server.</summary>
public sealed partial class ServerSignIn : ObservableObject
{
    public IReadOnlyList<MediaServerKind> Kinds { get; } = Enum.GetValues<MediaServerKind>().Where(k => k != MediaServerKind.Downloads).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsUser), nameof(SecretLabel), nameof(Hint), nameof(AddressHint))]
    public partial MediaServerKind Kind { get; set; }

    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty] public partial string Secret { get; set; } = "";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial bool Busy { get; set; }

    public bool NeedsUser => Kind != MediaServerKind.Plex;
    public string SecretLabel => Kind == MediaServerKind.Plex ? "Token" : "Password";

    public string AddressHint => Kind switch
    {
        MediaServerKind.Navidrome => "http://music.local:4533",
        MediaServerKind.Jellyfin => "http://media.local:8096",
        _ => "http://plex.local:32400",
    };

    public string Hint => Kind switch
    {
        MediaServerKind.Navidrome => "Navidrome, or any Subsonic server (Gonic, Airsonic, Ampache). The password isn't saved, only a token made from it.",
        MediaServerKind.Jellyfin => "Jellyfin 10.9 or later. The password isn't saved: Jellyfin gives the player its own token.",
        _ => "Plex Media Server. Paste your X-Plex-Token: in Plex Web, pick a track, then ⋯ › Get Info › View XML; it's the X-Plex-Token at the end of the address.",
    };
}

/// <summary>Signs in to a Navidrome, Jellyfin or Plex server; the result is the server to save, or null.</summary>
public partial class ServerDialog : Window
{
    private readonly HttpClient? _http;
    private readonly ServerSignIn _form = new();
    private CancellationTokenSource? _signIn;

    public ServerDialog() => InitializeComponent(); // for the designer

    public ServerDialog(HttpClient http)
    {
        _http = http;
        DataContext = _form;
        InitializeComponent();
        Opened += (_, _) => AddressBox.Focus();
    }

    private async void OnSignIn(object? sender, RoutedEventArgs e)
    {
        if (_http is null || _form.Busy) return;
        _signIn = new CancellationTokenSource();
        _form.Busy = true;
        _form.Message = "Signing in…";
        try
        {
            var server = await MusicLibrary.SignInAsync(_form.Kind, _form.Name, _form.Address, _form.User, _form.Secret, _http, _signIn.Token);
            Close(server);
        }
        catch (HttpRequestException ex) { _form.Message = Problem.ReasonFor(ex); }
        catch (OperationCanceledException) { }
        finally { _form.Busy = false; }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    protected override void OnClosed(EventArgs e)
    {
        _signIn?.Cancel();
        base.OnClosed(e);
    }
}
