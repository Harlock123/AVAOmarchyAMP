namespace OmarchyAmp.Audio;

/// <summary>
/// A ring of the most recently decoded audio, mixed to mono (and the left and right channels), stamped with absolute frame
/// numbers, so the visualizer can ask for "the frames ending where the speaker is now" rather than
/// "what was decoded last" (which runs a few hundred milliseconds ahead). Thread-safe.
/// </summary>
public sealed class SampleTap(int capacityFrames = 1 << 16)
{
    private readonly float[] _ring = new float[capacityFrames];
    private readonly float[] _left = new float[capacityFrames];
    private readonly float[] _right = new float[capacityFrames];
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
                var at = (int)(_endFrame % _ring.Length);
                _ring[at] = sum / channels;
                _left[at] = interleaved[f * channels];
                _right[at] = interleaved[f * channels + (channels > 1 ? 1 : 0)];
                _endFrame++;
            }
            _startFrame = Math.Max(_startFrame, _endFrame - _ring.Length);
        }
    }

    /// <summary>
    /// Copies the frames ending at <paramref name="endFrame"/> into <paramref name="destination"/>
    /// (zeros where nothing was recorded) and returns how many real frames there were.
    /// </summary>
    public int Read(long endFrame, Span<float> destination) => Read(_ring, endFrame, destination);

    /// <summary>The same for the left and right channels (alike, when the sound is mono).</summary>
    public int Read(long endFrame, Span<float> left, Span<float> right)
    {
        lock (_lock) return Math.Min(Read(_left, endFrame, left), Read(_right, endFrame, right));
    }

    private int Read(float[] ring, long endFrame, Span<float> destination)
    {
        destination.Clear();
        lock (_lock)
        {
            endFrame = Math.Min(endFrame, _endFrame);
            var from = Math.Max(endFrame - destination.Length, _startFrame);
            var count = (int)Math.Max(0, endFrame - from);
            var offset = destination.Length - count;
            for (var i = 0; i < count; i++) destination[offset + i] = ring[(int)((from + i) % ring.Length)];
            return count;
        }
    }
}
