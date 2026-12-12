using System.Diagnostics;
using System.Globalization;

namespace OmarchyAmp.Audio;

/// <summary>
/// Any other format (FLAC, M4A/AAC, Opus, WMA, AIFF...) decoded by an <c>ffmpeg</c> found on the
/// PATH, which streams 32-bit float stereo at 44.1 kHz through a pipe. Seeking restarts ffmpeg at
/// the new time. cliamp leans on ffmpeg the same way.
/// </summary>
public sealed class FfmpegDecoder : IAudioDecoder
{
    private const int Rate = 44100;
    private const int Stereo = 2;

    private readonly string _path;
    private readonly string _ffmpeg;
    private readonly bool _isUrl;
    private Process? _process;
    private Stream? _output;
    private byte[] _bytes = [];
    private int _carry; // bytes of a partial sample left over from the last read

    /// <param name="probe">For a URL: ask ffprobe for the length (a file on a server). Streams have none.</param>
    public FfmpegDecoder(string path, bool probe = false)
    {
        _path = path;
        _ffmpeg = Find("ffmpeg") ??
            throw new NotSupportedException($"'{Path.GetExtension(path)}' files need ffmpeg, which isn't installed (or isn't on the PATH).");
        _isUrl = OmarchyAmp.Core.PlaylistFiles.IsUrl(path);
        // Probing a URL would mean a second connection (and streams have no length anyway).
        TotalFrames = (!_isUrl || probe) && ProbeDuration(path) is { } seconds ? (long)(seconds * Rate) : null;
        Start(0);
    }

    public int Channels => Stereo;
    public int SampleRate => Rate;
    public long? TotalFrames { get; }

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
            if (n == 0) break;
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
            foreach (var arg in new[] { "-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_delay_max", "5", "-user_agent", "AVAOmarchyAMP/0.1" })
                info.ArgumentList.Add(arg);
        if (seconds > 0) { info.ArgumentList.Add("-ss"); info.ArgumentList.Add(seconds.ToString("0.###", CultureInfo.InvariantCulture)); }
        foreach (var arg in new[] { "-i", _path, "-vn", "-f", "f32le", "-acodec", "pcm_f32le", "-ac", "2", "-ar", "44100", "-" })
            info.ArgumentList.Add(arg);
        _process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        _process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 }) Trace.WriteLine($"ffmpeg: {e.Data}"); };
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

    /// <summary>The full path of a program on the PATH, or null.</summary>
    internal static string? Find(string program)
    {
        var names = OperatingSystem.IsWindows() ? new[] { program + ".exe" } : [program];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (OperatingSystem.IsMacOS()) dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin"]);
        foreach (var dir in dirs)
            foreach (var name in names)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        return null;
    }

    public void Dispose() => Stop();
}
