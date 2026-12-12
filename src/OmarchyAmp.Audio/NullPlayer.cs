using OmarchyAmp.Core;

namespace OmarchyAmp.Audio;

/// <summary>Stands in when no audio device can be opened, so the rest of the app still works.</summary>
public sealed class NullPlayer(string problem) : IPlayer
{
    public bool IsAvailable => false;
    public string? Problem { get; } = problem;
    public PlaybackState State => PlaybackState.Stopped;
    public string? CurrentPath => null;
    public TimeSpan Position => TimeSpan.Zero;
    public TimeSpan? Duration => null;
    public int SampleRate => 0;
    public int Channels => 0;
    public float Volume { get; set; } = 1;
    public bool Mono { get; set; }
    public double Speed { get; set; } = 1;
    public Equalizer Equalizer { get; } = new();
    public void Play(string path) => throw new InvalidOperationException(Problem);
    public void Play(IAudioDecoder decoder, string path) { decoder.Dispose(); throw new InvalidOperationException(Problem); }
    public bool IsLive => false;
    public bool IsBuffering => false;
    public string? StreamTitle => null;
    public string? StationName => null;
    public int? BitRateKbps => null;
    public string? LastError => null;
    public void Pause() { }
    public void Resume() { }
    public void Stop() { }
    public void Seek(TimeSpan position) { }
    public int ReadVisualizerSamples(Span<float> destination) { destination.Clear(); return 0; }
#pragma warning disable CS0067 // never raised: nothing ever plays
    public event Action? TrackEnded;
    public event Action<string>? StreamTitleChanged;
#pragma warning restore CS0067
    public void Dispose() { }
}
