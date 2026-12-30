using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmarchyAmp.Core;

/// <summary>
/// Station lists from the network: cliamp's own (radio.cliamp.stream) and the community-run
/// Radio Browser directory (radio-browser.info), which cliamp's radio provider searches too.
/// </summary>
public sealed class RadioDirectory(HttpClient http)
{
    public const string CliampStationsUrl = "https://radio.cliamp.stream/stations";

    /// <summary>Radio Browser asks clients to spread across its servers and fall back when one is down.</summary>
    private static readonly string[] RadioBrowserServers = ["de1.api.radio-browser.info", "de2.api.radio-browser.info", "fi1.api.radio-browser.info"];

    /// <summary>cliamp's current station list, or the built-in copy if it can't be fetched.</summary>
    public async Task<IReadOnlyList<RadioStation>> GetCliampStationsAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var json = await http.GetStringAsync(CliampStationsUrl, timeout.Token);
            var stations = ParseCliampStations(json);
            return stations.Count > 0 ? stations : RadioStation.CliampStations;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            Trace.WriteLine($"cliamp station list unavailable, using the built-in one: {ex.Message}");
            return RadioStation.CliampStations;
        }
    }

    /// <summary>
    /// Searches Radio Browser by name, most popular first; with <paramref name="withoutSsl"/> over plain
    /// HTTP, for only the stations whose streams are plain HTTP too. Throws <see cref="HttpRequestException"/>
    /// if no server answers.
    /// </summary>
    public async Task<IReadOnlyList<RadioStation>> SearchAsync(string query, int limit = 60, bool withoutSsl = false, CancellationToken ct = default)
    {
        HttpRequestException? last = null;
        foreach (var server in RadioBrowserServers)
        {
            var url = $"{(withoutSsl ? "http" : "https")}://{server}/json/stations/search?name={Uri.EscapeDataString(query)}&limit={limit}&hidebroken=true&order=clickcount&reverse=true{(withoutSsl ? "&is_https=false" : "")}";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var found = ParseRadioBrowser(await http.GetStringAsync(url, timeout.Token));
                return withoutSsl ? found.Where(s => !s.NeedsSsl).ToList() : found;
            }
            // Not the directory: a sign-in or "blocked" page from the network in between.
            catch (JsonException ex) { last = new HttpRequestException("Something other than the station directory answered: perhaps a page from this network saying it's blocked, or asking for a sign-in.", ex); }
            catch (HttpRequestException ex) { last = ex; }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { last = new HttpRequestException($"{server} timed out."); }
        }
        throw last ?? new HttpRequestException("Radio Browser is unavailable.");
    }

    /// <summary>The songs a station plays (cliamp's <c>/tracks</c> list). Throws <see cref="HttpRequestException"/> if it can't be fetched.</summary>
    public async Task<IReadOnlyList<StationTrack>> GetTracksAsync(RadioStation station, CancellationToken ct = default)
    {
        if (station.TracksUrl is not { } url) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return ParseTracks(await http.GetStringAsync(url, timeout.Token));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The station didn't answer.");
        }
        catch (JsonException)
        {
            throw new HttpRequestException("The station's track list couldn't be read.");
        }
    }

    internal static IReadOnlyList<StationTrack> ParseTracks(string json)
    {
        var list = JsonSerializer.Deserialize<TrackList>(json);
        return (list?.Tracks ?? [])
            .Where(t => PlaylistFiles.IsUrl(t.Url ?? ""))
            .Select(t => new StationTrack(
                Clean(t.Title) ?? Clean(Path.GetFileNameWithoutExtension(t.FileName ?? "")) ?? "Untitled",
                Clean(t.Artist), Clean(t.Album), t.Url!, t.Plays))
            .ToList();

        // Some songs have "-" for an album they don't have.
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim() == "-" ? null : s.Trim();
    }

    internal static IReadOnlyList<RadioStation> ParseCliampStations(string json)
    {
        var doc = JsonSerializer.Deserialize<CliampList>(json);
        return (doc?.Stations ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s.Name) && PlaylistFiles.IsUrl(s.Stream ?? ""))
            .Select(s => new RadioStation(s.Name!.Trim(), s.Stream!, s.Genre ?? "", s.Description ?? "", StationSource.Cliamp,
                PlaylistFiles.IsUrl(s.TracksUrl ?? "") ? s.TracksUrl : RadioStation.CliampTracksUrl(s.Stream!)))
            .ToList();
    }

    internal static IReadOnlyList<RadioStation> ParseRadioBrowser(string json)
    {
        var list = JsonSerializer.Deserialize<List<BrowserStation>>(json) ?? [];
        return list
            .Select(s => (s, url: string.IsNullOrWhiteSpace(s.UrlResolved) ? s.Url : s.UrlResolved))
            .Where(x => !string.IsNullOrWhiteSpace(x.s.Name) && PlaylistFiles.IsUrl(x.url ?? ""))
            .DistinctBy(x => x.url)
            .Select(x => new RadioStation(
                x.s.Name!.Trim(),
                x.url!,
                FirstTags(x.s.Tags),
                string.Join(" · ", new[] { x.s.Country, x.s.Codec, x.s.Bitrate > 0 ? $"{x.s.Bitrate} kbps" : null }.Where(v => !string.IsNullOrWhiteSpace(v))),
                StationSource.RadioBrowser))
            .ToList();
    }

    private static string FirstTags(string? tags) =>
        string.Join(", ", (tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3));

    private sealed class CliampList
    {
        [JsonPropertyName("stations")] public List<CliampStation>? Stations { get; set; }
    }

    private sealed class CliampStation
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("stream")] public string? Stream { get; set; }
        [JsonPropertyName("genre")] public string? Genre { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("tracks_url")] public string? TracksUrl { get; set; }
    }

    private sealed class TrackList
    {
        [JsonPropertyName("tracks")] public List<TrackJson>? Tracks { get; set; }
    }

    private sealed class TrackJson
    {
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("artist")] public string? Artist { get; set; }
        [JsonPropertyName("album")] public string? Album { get; set; }
        [JsonPropertyName("filename")] public string? FileName { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("plays")] public long Plays { get; set; }
    }

    private sealed class BrowserStation
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("url_resolved")] public string? UrlResolved { get; set; }
        [JsonPropertyName("tags")] public string? Tags { get; set; }
        [JsonPropertyName("country")] public string? Country { get; set; }
        [JsonPropertyName("codec")] public string? Codec { get; set; }
        [JsonPropertyName("bitrate")] public int Bitrate { get; set; }
    }
}

/// <summary>One song in a station's list or a music server's library: playable on its own, as a file.</summary>
public sealed record StationTrack(string Title, string? Artist, string? Album, string Url, long Plays)
{
    /// <summary>The length, when the list says (music servers do).</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>"flac", "mp3"... when the list says and the address doesn't.</summary>
    public string? Format { get; init; }

    /// <summary>Its number on its album, when the server says.</summary>
    public int? Number { get; init; }

    /// <summary>"Artist - Title", unless the title already says who it's by.</summary>
    public string DisplayName => Artist is { } a && !Title.Contains(a, StringComparison.OrdinalIgnoreCase) ? $"{a} - {Title}" : Title;
}
