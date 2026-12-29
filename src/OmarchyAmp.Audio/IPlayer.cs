using OmarchyAmp.Core;

namespace OmarchyAmp.Audio;

public enum PlaybackState { Stopped, Playing, Paused }

/// <summary>Plays one track at a time. Safe to call from the UI thread; events arrive on a background thread.</summary>
public interface IPlayer : IDisposable
{
    /// <summary>False when there is no sound output; <see cref="Problem"/> says why.</summary>
    bool IsAvailable { get; }
    string? Problem { get; }

    PlaybackState State { get; }
    string? CurrentPath { get; }
    TimeSpan Position { get; }
    TimeSpan? Duration { get; }
    int SampleRate { get; }
    int Channels { get; }

    /// <summary>0..1, on a perceptual (squared) curve.</summary>
    float Volume { get; set; }

    /// <summary>Left and right mixed together (takes effect within about a quarter of a second).</summary>
    bool Mono { get; set; }

    /// <summary>Playback speed, 0.25× to 2×, pitch kept. Ignored (1×) for live streams.</summary>
    double Speed { get; set; }

    /// <summary>The equalizer every track plays through; change it with <see cref="Equalizer.Set"/> from any thread.</summary>
    Equalizer Equalizer { get; }

    /// <summary>Opens a file or URL and starts playing it. Throws if it can't be decoded. URLs can block while connecting.</summary>
    void Play(string path);

    /// <summary>Plays an already opened decoder (see <see cref="AudioDecoders.Open"/>); the player owns it from here.</summary>
    void Play(IAudioDecoder decoder, string path);

    /// <summary>True when playing a network stream (no length, no seeking).</summary>
    bool IsLive { get; }

    /// <summary>True while waiting for enough audio to (re)start: a stream connecting or catching up.</summary>
    bool IsBuffering { get; }

    /// <summary>True while the output has gone and none has taken its place: playing waits where it was.</summary>
    bool OutputLost => false;

    /// <summary>The station's "now playing" text, its name and bit rate, when it sends them.</summary>
    string? StreamTitle { get; }
    string? StationName { get; }
    int? BitRateKbps { get; }

    /// <summary>Why the last stream stopped, if it was an error.</summary>
    string? LastError { get; }

    /// <summary>A new "now playing" title (raised on a background thread).</summary>
    event Action<string>? StreamTitleChanged;
    void Pause();
    void Resume();
    void Stop();
    void Seek(TimeSpan position);

    /// <summary>The mono samples that are reaching the speakers right now (newest last); returns how many are real.</summary>
    int ReadVisualizerSamples(Span<float> destination);

    /// <summary>The same moment's left and right channels, for the VU meters; alike in a player that only has mono.</summary>
    int ReadVisualizerSamples(Span<float> left, Span<float> right)
    {
        var real = ReadVisualizerSamples(left);
        left.CopyTo(right);
        return real;
    }

    /// <summary>The track played to its end.</summary>
    event Action? TrackEnded;

    /// <summary>
    /// True when the user can pick which output the sound goes to. False on macOS, where the app
    /// always plays through the output chosen in System Settings, and when there is no sound at all.
    /// </summary>
    bool CanChooseOutput => false;

    /// <summary>The outputs that can be picked now (speakers, headphones, HDMI...), by their full names.</summary>
    IReadOnlyList<string> OutputDevices => [];

    /// <summary>The output picked, or null for the system's default (which the sound follows when it changes).</summary>
    string? OutputDevice => null;

    /// <summary>Moves the sound to another output (null: the system's default) without stopping it; false if it couldn't.</summary>
    bool SetOutputDevice(string? name) => false;
}
