using NLayer;
using NVorbis;

namespace OmarchyAmp.Audio;

/// <summary>Opens a file with the right decoder for its extension.</summary>
public static class AudioDecoders
{
    /// <summary>Opens a file or an http(s) URL (a page on YouTube and the like goes through yt-dlp). URLs may block for a few seconds while connecting.</summary>
    public static IAudioDecoder Open(string path) =>
        OmarchyAmp.Core.YtDlp.Handles(path) ? WebSource.Open(path)
        : OmarchyAmp.Core.PlaylistFiles.IsUrl(path) ? HttpSource.Open(path)
        : Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".wav" => new WavDecoder(path),
        ".ogg" or ".oga" => new VorbisDecoder(path),
        ".mp3" => new Mp3Decoder(path),
        _ => OpenWithFfmpeg(path),
    };

    /// <summary>
    /// Any other file: the built-in FFmpeg, which has every format the player lists. A file it can't read
    /// (a codec left out of the build, inside a familiar extension) still plays through an installed ffmpeg,
    /// which is how everything but MP3, Ogg and WAV played before the built-in one.
    /// </summary>
    private static IAudioDecoder OpenWithFfmpeg(string path)
    {
        if (!LibAv.IsAvailable) return new FfmpegDecoder(path);
        try
        {
            return LibAvDecoder.OpenFile(path);
        }
        catch (InvalidDataException) when (FfmpegDecoder.Find("ffmpeg") is not null)
        {
            return new FfmpegDecoder(path);
        }
    }
}

/// <summary>MP3, decoded in managed code by NLayer.</summary>
public sealed class Mp3Decoder : IAudioDecoder
{
    private readonly MpegFile _file;
    private float[] _scratch = [];

    public Mp3Decoder(string path)
    {
        _file = new MpegFile(path);
        if (_file.SampleRate <= 0 || _file.Channels <= 0) throw new InvalidDataException($"{path} is not an MP3 file NLayer can read.");
    }

    /// <summary>From a seekable stream (a file on a server); NLayer closes it with the decoder.</summary>
    public Mp3Decoder(Stream stream)
    {
        _file = new MpegFile(stream);
        if (_file.SampleRate <= 0 || _file.Channels <= 0) throw new InvalidDataException("Not an MP3 file NLayer can read.");
    }

    public int Channels => _file.Channels;
    public int SampleRate => _file.SampleRate;
    public long? TotalFrames => _file.Duration > TimeSpan.Zero ? (long)(_file.Duration.TotalSeconds * SampleRate) : null;

    public int Read(Span<float> buffer)
    {
        if (_scratch.Length < buffer.Length) _scratch = new float[buffer.Length];
        var count = buffer.Length - buffer.Length % Channels;
        var read = _file.ReadSamples(_scratch, 0, count);
        _scratch.AsSpan(0, read).CopyTo(buffer);
        return read;
    }

    public void Seek(long frame) => _file.Time = TimeSpan.FromSeconds((double)frame / SampleRate);
    public void Dispose() => _file.Dispose();
}

/// <summary>
/// Ogg Vorbis, decoded in managed code by NVorbis. Its own seek trips over some encoders' granule
/// positions ("GranulePos mismatch"), so when it fails the file is reopened and decoded forward
/// to the target instead: slower, but always lands.
/// </summary>
public sealed class VorbisDecoder : IAudioDecoder
{
    private readonly Func<VorbisReader> _open;
    private VorbisReader _reader;

    public VorbisDecoder(string path) : this(() => new VorbisReader(path)) { }

    /// <summary>From a seekable stream (a file on a server); the stream is closed with the decoder.</summary>
    public VorbisDecoder(Stream stream) : this(() => { stream.Position = 0; return new VorbisReader(stream, closeOnDispose: false); }, stream) { }

    private readonly Stream? _stream;

    private VorbisDecoder(Func<VorbisReader> open, Stream? stream = null)
    {
        _open = open;
        _stream = stream;
        _reader = open();
    }
    private float[] _scratch = [];

    public int Channels => _reader.Channels;
    public int SampleRate => _reader.SampleRate;
    public long? TotalFrames => _reader.TotalSamples > 0 ? _reader.TotalSamples : null;

    public int Read(Span<float> buffer)
    {
        if (_scratch.Length < buffer.Length) _scratch = new float[buffer.Length];
        var count = buffer.Length - buffer.Length % Channels;
        var read = _reader.ReadSamples(_scratch, 0, count);
        _scratch.AsSpan(0, read).CopyTo(buffer);
        return read;
    }

    public void Seek(long frame)
    {
        frame = Math.Clamp(frame, 0, Math.Max(0, _reader.TotalSamples));
        try
        {
            _reader.SamplePosition = frame;
        }
        catch (InvalidDataException)
        {
            _reader.Dispose();
            _reader = _open();
            var skip = new float[4096 * Channels];
            var left = frame * Channels;
            while (left > 0)
            {
                var read = _reader.ReadSamples(skip, 0, (int)Math.Min(skip.Length, left));
                if (read == 0) break;
                left -= read;
            }
        }
    }

    public void Dispose()
    {
        _reader.Dispose();
        _stream?.Dispose();
    }
}
