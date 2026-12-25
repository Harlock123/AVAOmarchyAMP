using OmarchyAmp.Audio;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

/// <summary>Says it is playing, without a sound: tests set where it is, and see where it was told to seek.</summary>
internal sealed class StandInPlayer : IPlayer
{
    public bool OutputLost { get; set; }
    public bool CanChooseOutput => true;
    public string? OutputDevice { get; private set; }
    public bool SetOutputDevice(string? name) { OutputDevice = name; return true; }
    public bool IsAvailable => true;
    public string? Problem => null;
    public PlaybackState State => PlaybackState.Playing;
    public string? CurrentPath => null;
    public TimeSpan Position { get; set; }
    public TimeSpan? Duration { get; private set; }
    public List<TimeSpan> Seeks { get; } = [];
    public int SampleRate => 44100;
    public int Channels => 2;
    public float Volume { get; set; } = 1;
    public bool Mono { get; set; }
    public double Speed { get; set; } = 1;
    public Equalizer Equalizer { get; } = new();
    public bool IsLive => false;
    public bool IsBuffering => OutputLost; // as the real one's source is stopped then
    public string? StreamTitle => null;
    public string? StationName => null;
    public int? BitRateKbps => null;
    public string? LastError => null;
    public void Play(string path) { }
    public void Play(IAudioDecoder decoder, string path)
    {
        Position = TimeSpan.Zero;
        Duration = TimeSpan.FromSeconds((double)decoder.TotalFrames!.Value / decoder.SampleRate);
        decoder.Dispose();
    }
    public void Pause() { }
    public void Resume() { }
    public void Stop() { }
    public void Seek(TimeSpan position) => Seeks.Add(position);
    public int ReadVisualizerSamples(Span<float> destination) { destination.Clear(); return 0; }
    public event Action? TrackEnded { add { } remove { } }
    public event Action<string>? StreamTitleChanged { add { } remove { } }
    public void Dispose() { }
}
