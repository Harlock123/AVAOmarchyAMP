using OmarchyAmp.Core;

namespace OmarchyAmp.Audio;

/// <summary>
/// Plays a page on YouTube, SoundCloud, Bandcamp and the like: yt-dlp finds the audio's address,
/// then the built-in FFmpeg decodes it, fetched in ranges so it seeks (or followed live); without it,
/// an installed ffmpeg does both. The page's title becomes the
/// "station" name, so a link added without a name still shows what it is.
/// </summary>
public static class WebSource
{
    public static IAudioDecoder Open(string url, CancellationToken ct = default) => OpenAsync(url, YtDlp.Default, ct).GetAwaiter().GetResult();

    public static async Task<IAudioDecoder> OpenAsync(string url, YtDlp ytDlp, CancellationToken ct = default)
    {
        if (!ytDlp.IsAvailable) throw new YtDlpException(YtDlp.NotInstalled);
        var media = await ytDlp.ResolveAsync(url, ct);
        var name = media.Artist is { } a && !media.Title.Contains(a, StringComparison.OrdinalIgnoreCase) ? $"{a} - {media.Title}" : media.Title;
        if (LibAv.IsAvailable)
            return await HttpSource.OpenMediaAsync(media.StreamUrl, media.Headers, name, media.Duration, media.IsLive, ct);
        var decoder = new FfmpegDecoder(media.StreamUrl, duration: media.Duration, headers: media.Headers);
        return new BufferedDecoder(decoder, stationName: name, endless: media.IsLive);
    }
}
