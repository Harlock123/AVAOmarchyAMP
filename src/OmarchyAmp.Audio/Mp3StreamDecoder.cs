using NLayer;

namespace OmarchyAmp.Audio;

/// <summary>
/// MP3 from a forward-only stream (internet radio), decoded in managed code. NLayer's
/// <see cref="MpegFile"/> needs to seek, so this finds and parses the frames itself and hands
/// each one to NLayer's <see cref="MpegFrameDecoder"/>. Bad bytes are skipped by searching for
/// the next frame header, which also gets past ID3 tags and the odd network glitch.
/// </summary>
public sealed class Mp3StreamDecoder : IAudioDecoder
{
    private readonly Stream _stream;
    private readonly MpegFrameDecoder _decoder = new();
    private readonly byte[] _buffer = new byte[16384];
    private int _start, _end;          // the unread bytes are _buffer[_start.._end)
    private bool _streamEnded;
    private readonly float[] _frameSamples = new float[1152 * 2];
    private int _pendingStart, _pendingCount; // decoded samples not yet handed out

    public Mp3StreamDecoder(Stream stream)
    {
        _stream = stream;
        // The first frame tells the format; its samples are kept for the first Read.
        if (!NextFrame(out var first)) throw new InvalidDataException("No MP3 audio found in the stream.");
        // Files (not stations) open with a Xing/Info frame of metadata, which would play as a click of silence.
        if (first.IsInfoFrame && NextFrame(out var second)) first = second;
        SampleRate = first.SampleRate;
        Channels = first.ChannelMode == MpegChannelMode.Mono ? 1 : 2;
        Decode(first);
    }

    public int Channels { get; }
    public int SampleRate { get; }
    public long? TotalFrames => null;

    public int Read(Span<float> buffer)
    {
        var written = 0;
        var want = buffer.Length - buffer.Length % Channels;
        while (written < want)
        {
            if (_pendingCount == 0)
            {
                if (!NextFrame(out var frame)) break;
                // A frame in another format (a stream glitch) would garble the output: skip it.
                if (frame.SampleRate != SampleRate || (frame.ChannelMode == MpegChannelMode.Mono) != (Channels == 1)) continue;
                Decode(frame);
                continue;
            }
            var n = Math.Min(_pendingCount, want - written);
            _frameSamples.AsSpan(_pendingStart, n).CopyTo(buffer[written..]);
            _pendingStart += n;
            _pendingCount -= n;
            written += n;
        }
        return written;
    }

    public void Seek(long frame) => throw new NotSupportedException("Live streams can't seek.");

    private void Decode(Mp3Frame frame)
    {
        try
        {
            _pendingCount = _decoder.DecodeFrame(frame, _frameSamples, 0);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidOperationException or ArgumentException)
        {
            _pendingCount = 0; // a corrupt frame: drop it, carry on
            _decoder.Reset();
        }
        _pendingStart = 0;
    }

    /// <summary>The next whole, valid frame, or false at the end of the stream.</summary>
    private bool NextFrame(out Mp3Frame frame)
    {
        while (true)
        {
            if (!Fill(4)) { frame = null!; return false; }
            var span = _buffer.AsSpan(_start, _end - _start);

            // ID3v2 tags (files served over HTTP have them): skip the whole tag.
            if (span[0] == 'I' && span[1] == 'D' && span[2] == '3')
            {
                if (!Fill(10)) { frame = null!; return false; }
                span = _buffer.AsSpan(_start, _end - _start);
                var size = (span[6] & 0x7F) << 21 | (span[7] & 0x7F) << 14 | (span[8] & 0x7F) << 7 | (span[9] & 0x7F);
                Skip(10 + size);
                continue;
            }

            if (Mp3Header.TryParse(span, out var header))
            {
                // Need the frame plus the next header, to check that this wasn't a false sync.
                if (!Fill(header.FrameLength + 4))
                {
                    if (_end - _start < header.FrameLength) { frame = null!; return false; }
                }
                span = _buffer.AsSpan(_start, _end - _start);
                var next = span.Length >= header.FrameLength + 4 ? span[header.FrameLength..] : default;
                if (next.IsEmpty || (Mp3Header.TryParse(next, out var h2) && h2.SampleRate == header.SampleRate && h2.Layer == header.Layer))
                {
                    frame = new Mp3Frame(header, span[..header.FrameLength].ToArray());
                    Skip(header.FrameLength);
                    return true;
                }
            }
            Skip(1); // not a frame here: slide on and look again
        }
    }

    /// <summary>Makes at least <paramref name="count"/> unread bytes available; false if the stream ends first.</summary>
    private bool Fill(int count)
    {
        if (_end - _start >= count) return true;
        if (count > _buffer.Length) return false;
        if (_start > 0)
        {
            Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        while (_end < count && !_streamEnded)
        {
            var n = _stream.Read(_buffer, _end, _buffer.Length - _end);
            if (n == 0) _streamEnded = true;
            _end += n;
        }
        return _end - _start >= count;
    }

    private void Skip(int count)
    {
        while (count > 0)
        {
            var available = _end - _start;
            if (available == 0 && !Fill(1)) return;
            var n = Math.Min(count, _end - _start);
            _start += n;
            count -= n;
        }
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>An MPEG audio frame header (MPEG 1, 2 and 2.5; layers I, II and III).</summary>
internal readonly record struct Mp3Header(
    MpegVersion Version, MpegLayer Layer, bool HasCrc, int BitRateIndex, int BitRate, int SampleRateIndex, int SampleRate,
    bool Padding, MpegChannelMode ChannelMode, int ChannelModeExtension, bool IsCopyrighted, int FrameLength, int SampleCount)
{
    private static readonly int[][] BitRates =
    [
        [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448], // V1 L1
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],    // V1 L2
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],     // V1 L3
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],    // V2 L1
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],         // V2 L2, L3
    ];

    private static readonly int[] SampleRatesV1 = [44100, 48000, 32000];

    public static bool TryParse(ReadOnlySpan<byte> b, out Mp3Header header)
    {
        header = default;
        if (b.Length < 4 || b[0] != 0xFF || (b[1] & 0xE0) != 0xE0) return false;
        var version = ((b[1] >> 3) & 3) switch { 0 => MpegVersion.Version25, 2 => MpegVersion.Version2, 3 => MpegVersion.Version1, _ => MpegVersion.Unknown };
        var layer = ((b[1] >> 1) & 3) switch { 1 => MpegLayer.LayerIII, 2 => MpegLayer.LayerII, 3 => MpegLayer.LayerI, _ => MpegLayer.Unknown };
        if (version == MpegVersion.Unknown || layer == MpegLayer.Unknown) return false;
        var hasCrc = (b[1] & 1) == 0;
        var bitRateIndex = b[2] >> 4;
        var sampleRateIndex = (b[2] >> 2) & 3;
        if (bitRateIndex is 0 or 15 || sampleRateIndex == 3) return false; // free format isn't supported; 15 and 3 are invalid
        var padding = ((b[2] >> 1) & 1) == 1;
        var channelMode = (MpegChannelMode)(b[3] >> 6);
        var modeExtension = (b[3] >> 4) & 3;
        var copyrighted = ((b[3] >> 3) & 1) == 1;
        if ((b[3] & 3) == 2) return false; // reserved emphasis

        var v1 = version == MpegVersion.Version1;
        var table = v1 ? layer switch { MpegLayer.LayerI => 0, MpegLayer.LayerII => 1, _ => 2 } : layer == MpegLayer.LayerI ? 3 : 4;
        var bitRate = BitRates[table][bitRateIndex] * 1000;
        var sampleRate = SampleRatesV1[sampleRateIndex] / (v1 ? 1 : version == MpegVersion.Version2 ? 2 : 4);

        int frameLength, sampleCount;
        if (layer == MpegLayer.LayerI)
        {
            frameLength = (12 * bitRate / sampleRate + (padding ? 1 : 0)) * 4;
            sampleCount = 384;
        }
        else
        {
            var lowRateLayer3 = layer == MpegLayer.LayerIII && !v1;
            frameLength = (lowRateLayer3 ? 72 : 144) * bitRate / sampleRate + (padding ? 1 : 0);
            sampleCount = lowRateLayer3 ? 576 : 1152;
        }
        if (frameLength < 21) return false;

        header = new Mp3Header(version, layer, hasCrc, bitRateIndex, bitRate, sampleRateIndex, sampleRate, padding,
            channelMode, modeExtension, copyrighted, frameLength, sampleCount);
        return true;
    }
}

/// <summary>One frame's bytes, read bit by bit by NLayer's decoder (from just after the header and CRC).</summary>
internal sealed class Mp3Frame(Mp3Header header, byte[] data) : IMpegFrame
{
    private int _bit = (4 + (header.HasCrc ? 2 : 0)) * 8;

    public int SampleRate => header.SampleRate;
    public int SampleRateIndex => header.SampleRateIndex;
    public int FrameLength => header.FrameLength;
    public int BitRate => header.BitRate;
    public MpegVersion Version => header.Version;
    public MpegLayer Layer => header.Layer;
    public MpegChannelMode ChannelMode => header.ChannelMode;
    public int ChannelModeExtension => header.ChannelModeExtension;
    public int SampleCount => header.SampleCount;
    public int BitRateIndex => header.BitRateIndex;
    public bool IsCopyrighted => header.IsCopyrighted;
    public bool HasCrc => header.HasCrc;
    public bool IsCorrupted => false;

    public void Reset() => _bit = (4 + (header.HasCrc ? 2 : 0)) * 8;

    /// <summary>A LAME/Xing "Info" or "Xing" (or Fraunhofer "VBRI") header frame: metadata, not audio.</summary>
    public bool IsInfoFrame
    {
        get
        {
            var head = data.AsSpan(4, Math.Min(data.Length - 4, 40));
            return head.IndexOf("Xing"u8) >= 0 || head.IndexOf("Info"u8) >= 0 || head.IndexOf("VBRI"u8) >= 0;
        }
    }

    public int ReadBits(int bitCount)
    {
        if (bitCount is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(bitCount));
        var value = 0;
        for (var i = 0; i < bitCount; i++)
        {
            // Past the end reads as zeros (a truncated frame), as NLayer's own reader does.
            var bit = _bit >> 3 < data.Length ? (data[_bit >> 3] >> (7 - (_bit & 7))) & 1 : 0;
            value = value << 1 | bit;
            _bit++;
        }
        return value;
    }
}
