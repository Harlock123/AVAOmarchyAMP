using System.Text;

namespace OmarchyAmp.Audio;

/// <summary>
/// Reads a SHOUTcast/Icecast stream that was asked for metadata (<c>Icy-MetaData: 1</c>): every
/// <c>icy-metaint</c> bytes of audio the server slips in a length byte and that many 16-byte
/// blocks of text like <c>StreamTitle='Artist - Title';</c>. This strips them out, so what's read
/// is pure audio, and reports each new title.
/// </summary>
public sealed class IcyStream(Stream inner, int metaInterval) : Stream
{
    private readonly int _metaInterval = metaInterval;
    private int _untilMeta = metaInterval;

    /// <summary>The newest "now playing" title (raised on the reading thread).</summary>
    public event Action<string>? TitleChanged;

    public string? Title { get; private set; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_metaInterval <= 0) return inner.Read(buffer);
        if (_untilMeta == 0)
        {
            if (!ReadMetadata()) return 0;
            _untilMeta = _metaInterval;
        }
        var read = inner.Read(buffer[..Math.Min(buffer.Length, _untilMeta)]);
        _untilMeta -= read;
        return read;
    }

    private bool ReadMetadata()
    {
        var lengthByte = inner.ReadByte();
        if (lengthByte < 0) return false;
        var length = lengthByte * 16;
        if (length == 0) return true;
        var block = new byte[length];
        if (inner.ReadAtLeast(block, length, throwOnEndOfStream: false) < length) return false;
        if (ParseTitle(block) is { } title && title != Title)
        {
            Title = title;
            TitleChanged?.Invoke(title);
        }
        return true;
    }

    /// <summary>The StreamTitle out of a metadata block, or null if it has none (or an empty one).</summary>
    internal static string? ParseTitle(ReadOnlySpan<byte> block)
    {
        var text = DecodeText(block.TrimEnd((byte)0));
        const string key = "StreamTitle='";
        var start = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += key.Length;
        var end = text.IndexOf("';", start, StringComparison.Ordinal);
        if (end < 0) end = text.LastIndexOf('\'');
        if (end < start) return null;
        var title = text[start..end].Trim();
        return title.Length == 0 ? null : title;
    }

    /// <summary>Most servers send UTF-8; old ones send Latin-1. Bad UTF-8 means Latin-1.</summary>
    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
