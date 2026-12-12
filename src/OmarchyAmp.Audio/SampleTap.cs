namespace OmarchyAmp.Audio;

/// <summary>
/// A ring of the most recently decoded audio, mixed to mono and stamped with absolute frame
/// numbers, so the visualizer can ask for "the frames ending where the speaker is now" rather than
/// "what was decoded last" (which runs a few hundred milliseconds ahead). Thread-safe.
/// </summary>
public sealed class SampleTap(int capacityFrames = 1 << 16)
{
    private readonly float[] _ring = new float[capacityFrames];
    private readonly object _lock = new();
    private long _endFrame; // absolute frame number one past the newest sample in the ring
    private long _startFrame;

    /// <summary>Forgets everything and starts counting at <paramref name="frame"/> (after a seek or a new track).</summary>
    public void Reset(long frame)
    {
        lock (_lock) { _startFrame = _endFrame = frame; }
    }

    /// <summary>Appends interleaved samples, mixing their channels down to mono.</summary>
    public void Write(ReadOnlySpan<float> interleaved, int channels)
    {
        var frames = interleaved.Length / channels;
        lock (_lock)
        {
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++) sum += interleaved[f * channels + c];
                _ring[(int)(_endFrame % _ring.Length)] = sum / channels;
                _endFrame++;
            }
            _startFrame = Math.Max(_startFrame, _endFrame - _ring.Length);
        }
    }

    /// <summary>
    /// Copies the frames ending at <paramref name="endFrame"/> into <paramref name="destination"/>
    /// (zeros where nothing was recorded) and returns how many real frames there were.
    /// </summary>
    public int Read(long endFrame, Span<float> destination)
    {
        destination.Clear();
        lock (_lock)
        {
            endFrame = Math.Min(endFrame, _endFrame);
            var from = Math.Max(endFrame - destination.Length, _startFrame);
            var count = (int)Math.Max(0, endFrame - from);
            var offset = destination.Length - count;
            for (var i = 0; i < count; i++) destination[offset + i] = _ring[(int)((from + i) % _ring.Length)];
            return count;
        }
    }
}
