namespace OmarchyAmp.Audio;

/// <summary>Uncompressed RIFF WAVE: 8/16/24/32-bit integer PCM or 32-bit float.</summary>
public sealed class WavDecoder : IAudioDecoder
{
    private readonly Stream _stream;
    private readonly long _dataStart;
    private readonly long _dataLength;
    private readonly int _bytesPerSample;
    private readonly bool _float;
    private long _position; // bytes into the data chunk
    private byte[] _bytes = [];

    public WavDecoder(string path) : this(File.OpenRead(path), path) { }

    public WavDecoder(Stream stream, string name = "stream")
    {
        _stream = stream;
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException($"{name} is not a RIFF file.");
        reader.ReadInt32();
        if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException($"{name} is not a WAVE file.");

        var gotFormat = false;
        while (stream.Position + 8 <= stream.Length)
        {
            var id = new string(reader.ReadChars(4));
            var size = reader.ReadInt32();
            if (id == "fmt ")
            {
                var format = (ushort)reader.ReadInt16();
                Channels = reader.ReadInt16();
                SampleRate = reader.ReadInt32();
                reader.ReadInt32();
                reader.ReadInt16();
                var bits = reader.ReadInt16();
                if (format == 0xFFFE && size >= 40)
                {
                    reader.ReadInt16(); reader.ReadInt16(); reader.ReadInt32();
                    format = (ushort)reader.ReadInt16(); // the sub-format GUID starts with the real format tag
                    stream.Seek(size - 26, SeekOrigin.Current);
                }
                else
                {
                    stream.Seek(size - 16, SeekOrigin.Current);
                }
                if (format is not (1 or 3)) throw new NotSupportedException($"{name}: WAV format {format} is not supported.");
                _float = format == 3;
                _bytesPerSample = bits / 8;
                if (_float ? bits != 32 : bits is not (8 or 16 or 24 or 32))
                    throw new NotSupportedException($"{name}: {bits}-bit WAV is not supported.");
                gotFormat = true;
            }
            else if (id == "data")
            {
                if (!gotFormat) throw new InvalidDataException($"{name}: data before format.");
                _dataStart = stream.Position;
                _dataLength = Math.Min(size < 0 ? long.MaxValue : size, stream.Length - _dataStart);
                return;
            }
            else
            {
                stream.Seek(size + (size & 1), SeekOrigin.Current);
            }
        }
        throw new InvalidDataException($"{name} has no audio data.");
    }

    public int Channels { get; }
    public int SampleRate { get; }
    public long? TotalFrames => _dataLength / (_bytesPerSample * Channels);

    public int Read(Span<float> buffer)
    {
        var frameBytes = _bytesPerSample * Channels;
        var frames = Math.Min(buffer.Length / Channels, (_dataLength - _position) / frameBytes);
        if (frames <= 0) return 0;
        var want = (int)frames * frameBytes;
        if (_bytes.Length < want) _bytes = new byte[want];
        _stream.Position = _dataStart + _position;
        var got = _stream.ReadAtLeast(_bytes.AsSpan(0, want), want, throwOnEndOfStream: false);
        got -= got % frameBytes;
        _position += got;
        var samples = got / _bytesPerSample;
        for (var i = 0; i < samples; i++)
        {
            var o = i * _bytesPerSample;
            buffer[i] = _bytesPerSample switch
            {
                1 => (_bytes[o] - 128) / 128f,
                2 => BitConverter.ToInt16(_bytes, o) / 32768f,
                3 => ((_bytes[o] | _bytes[o + 1] << 8 | (sbyte)_bytes[o + 2] << 16)) / 8388608f,
                _ when _float => BitConverter.ToSingle(_bytes, o),
                _ => BitConverter.ToInt32(_bytes, o) / 2147483648f,
            };
        }
        return samples;
    }

    public void Seek(long frame)
    {
        var frameBytes = (long)_bytesPerSample * Channels;
        _position = Math.Clamp(frame * frameBytes, 0, _dataLength - _dataLength % frameBytes);
    }

    public void Dispose() => _stream.Dispose();
}
