namespace OmarchyAmp.Audio;

/// <summary>A seekable source of interleaved float samples (-1..1).</summary>
public interface IAudioDecoder : IDisposable
{
    int Channels { get; }
    int SampleRate { get; }

    /// <summary>Length in sample frames, when known.</summary>
    long? TotalFrames { get; }

    /// <summary>Reads up to <c>buffer.Length</c> samples (a whole number of frames); 0 at the end.</summary>
    int Read(Span<float> buffer);

    /// <summary>Moves to a frame; the next <see cref="Read"/> starts there.</summary>
    void Seek(long frame);
}
