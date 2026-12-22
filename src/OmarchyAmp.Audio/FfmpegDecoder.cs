using System.Diagnostics;
using System.Globalization;

namespace OmarchyAmp.Audio;

/// <summary>
/// The fallback for a build without the built-in FFmpeg (<see cref="LibAv"/>): any other format (FLAC,
/// M4A/AAC, Opus, WMA, AIFF...) decoded by an <c>ffmpeg</c> found on the PATH, which streams 32-bit float
/// stereo at 44.1 kHz through a pipe. Seeking restarts ffmpeg at the new time.
/// </summary>
public sealed class FfmpegDecoder : IAudioDecoder
{
    private const int Rate = 44100;
    private const int Stereo = 2;

    private readonly string _path;
    private readonly string _ffmpeg;
    private readonly bool _isUrl;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private Process? _process;
    private Stream? _output;
    private volatile string? _lastMessage;
    private byte[] _bytes = [];
    private int _carry; // bytes of a partial sample left over from the last read

    /// <param name="probe">For a URL: ask ffprobe for the length (a file on a server). Streams have none.</param>
    /// <param name="duration">The length when it's already known (yt-dlp says), instead of probing.</param>
    /// <param name="headers">HTTP headers the server wants (yt-dlp says); the address is then read in 1 MB requests,
    /// since YouTube slows one long request down to playing speed.</param>
    public FfmpegDecoder(string path, bool probe = false, TimeSpan? duration = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        _path = path;
        _headers = headers;
        _ffmpeg = Find("ffmpeg") ??
            throw new NotSupportedException($"'{Path.GetExtension(path)}' files need ffmpeg, which isn't installed (or isn't on the PATH).");
        _isUrl = OmarchyAmp.Core.PlaylistFiles.IsUrl(path);
        // Probing a URL would mean a second connection (and streams have no length anyway).
        TotalFrames = duration is { } known ? (long)(known.TotalSeconds * Rate)
            : (!_isUrl || probe) && ProbeDuration(path) is { } seconds ? (long)(seconds * Rate) : null;
        Start(0);
    }

    public int Channels => Stereo;
    public int SampleRate => Rate;
    public long? TotalFrames { get; }

    /// <summary>The last line ffmpeg wrote to its error output ("Server returned 403 Forbidden"), tidied: why it stopped, when it failed.</summary>
    public string? LastMessage => _lastMessage;

    /// <summary>
    /// An ffmpeg error line without what only gets in the way: the "[https @ 0x55d…]" source tag and
    /// a leading "address: ". Bounded, since an address in it comes from a station.
    /// </summary>
    public static string? Tidy(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var text = line.Trim();
        if (text.StartsWith('[') && text.IndexOf("] ", StringComparison.Ordinal) is var close and > 0) text = text[(close + 2)..];
        if ((text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            && text.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0)
            text = text[(colon + 2)..];
        text = text.Trim();
        if (text.Length == 0) return null;
        return text.Length > 160 ? text[..160] + "…" : text;
    }

    public int Read(Span<float> buffer)
    {
        if (_output is null) return 0;
        var want = (buffer.Length - buffer.Length % Stereo) * sizeof(float);
        if (_bytes.Length < want) _bytes = new byte[want];
        var got = _carry;
        // Read until we have at least one whole frame, or the pipe ends.
        while (got < want)
        {
            var n = _output.Read(_bytes, got, want - got);
            if (n == 0)
            {
                // The pipe ended: let ffmpeg finish, so its last words (why it stopped) are in.
                if (got == 0 && _process is { } ended && ended.WaitForExit(2000)) ended.WaitForExit();
                break;
            }
            got += n;
            if (got >= Stereo * sizeof(float) && got >= want / 4) break; // enough to keep the queue fed
        }
        var whole = got - got % (Stereo * sizeof(float));
        var samples = whole / sizeof(float);
        for (var i = 0; i < samples; i++) buffer[i] = BitConverter.ToSingle(_bytes, i * sizeof(float));
        _carry = got - whole;
        if (_carry > 0) Buffer.BlockCopy(_bytes, whole, _bytes, 0, _carry);
        return samples;
    }

    public void Seek(long frame)
    {
        Stop();
        Start(Math.Max(0, frame) / (double)Rate);
    }

    private void Start(double seconds)
    {
        var info = new ProcessStartInfo(_ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-nostdin", "-hide_banner", "-loglevel", "error" }) info.ArgumentList.Add(arg);
        if (_isUrl)
        {
            var agent = _headers is not null && _headers.TryGetValue("User-Agent", out var ua) ? ua
                : $"{OmarchyAmp.Core.MusicLibrary.ClientName}/{OmarchyAmp.Core.MusicLibrary.ClientVersion}";
            // -rw_timeout (microseconds): a server that stops sending is an error, not a wait forever.
            foreach (var arg in new[] { "-rw_timeout", "15000000", "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5", "-user_agent", agent })
                info.ArgumentList.Add(arg);
            if (_headers is not null)
            {
                var extra = string.Concat(_headers.Where(h => !h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    .Select(h => $"{h.Key}: {h.Value}\r\n"));
                if (extra.Length > 0) { info.ArgumentList.Add("-headers"); info.ArgumentList.Add(extra); }
                if (ChunkedRequests.Value) { info.ArgumentList.Add("-request_size"); info.ArgumentList.Add("1048576"); }
            }
        }
        if (seconds > 0) { info.ArgumentList.Add("-ss"); info.ArgumentList.Add(seconds.ToString("0.###", CultureInfo.InvariantCulture)); }
        foreach (var arg in new[] { "-i", _path, "-vn", "-f", "f32le", "-acodec", "pcm_f32le", "-ac", "2", "-ar", "44100", "-" })
            info.ArgumentList.Add(arg);
        _lastMessage = null;
        _process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { Length: > 0 } line) return;
            Trace.WriteLine($"ffmpeg: {line}");
            if (Tidy(line) is { } tidy) _lastMessage = tidy;
        };
        _process.BeginErrorReadLine();
        _output = _process.StandardOutput.BaseStream;
        _carry = 0;
    }

    private void Stop()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill();
        }
        catch (InvalidOperationException) { }
        _process?.Dispose();
        _process = null;
        _output = null;
    }

    /// <summary>Whether this ffmpeg can read HTTP in pieces (-request_size, new in ffmpeg 8).</summary>
    private static readonly Lazy<bool> ChunkedRequests = new(() =>
    {
        try
        {
            var info = new ProcessStartInfo(Find("ffmpeg")!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-hide_banner", "-h", "protocol=http" }) info.ArgumentList.Add(arg);
            using var p = Process.Start(info);
            if (p is null) return false;
            _ = p.StandardError.ReadToEndAsync(); // keep the pipe drained
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return text.Contains("-request_size", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    });

    private static double? ProbeDuration(string path)
    {
        if (Find("ffprobe") is not { } ffprobe) return null;
        try
        {
            var info = new ProcessStartInfo(ffprobe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path })
                info.ArgumentList.Add(arg);
            using var p = Process.Start(info);
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : null;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string? Find(string program) => OmarchyAmp.Core.Programs.Find(program);

    public void Dispose() => Stop();
}
