using System.Diagnostics;

namespace OmarchyAmp.Audio;

/// <summary>A decoder fed by the network: it can run dry for a moment without having ended.</summary>
public interface ILiveDecoder : IAudioDecoder
{
    /// <summary>True for a station (no end, no seeking); false for a file on a server, which has a length and can seek.</summary>
    bool IsLive { get; }

    /// <summary>True once the stream has really finished (or failed); a 0 from Read before that just means "nothing yet".</summary>
    bool EndOfStream { get; }

    /// <summary>Why the stream stopped, when it was an error.</summary>
    string? Error { get; }

    /// <summary>True while (re)filling the buffer before playing.</summary>
    bool IsBuffering { get; }

    /// <summary>The station's "now playing" text, if it sends one.</summary>
    string? Title { get; }
    event Action<string>? TitleChanged;

    /// <summary>The station's own name and bit rate (from its icy- headers), when it gives them.</summary>
    string? StationName { get; }
    int? BitRateKbps { get; }
}

/// <summary>
/// Decodes a network source on its own thread into a few seconds of buffered audio, so the player's
/// pump (which holds the audio lock) never waits on the network. Playback starts, and restarts
/// after running dry, only once <see cref="PrebufferSeconds"/> are in hand, which rides out jitter.
/// </summary>
public sealed class BufferedDecoder : ILiveDecoder
{
    public const double PrebufferSeconds = 1.5;
    /// <summary>A file on a server comes in fast; it needs only a moment's head start, also after a seek.</summary>
    public const double FilePrebufferSeconds = 0.4;
    private const double CapacitySeconds = 8;
    /// <summary>A station that sends nothing for this long (before its first sound, or after running dry) has stopped: an error, so it gets reconnected.</summary>
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(20);

    private readonly IAudioDecoder _inner;
    private readonly IDisposable? _owned;
    private readonly float[] _ring;
    private readonly int _prebufferSamples;
    private readonly object _lock = new();
    private readonly Thread _thread;
    private long _readPos, _writePos; // in samples, ever-increasing
    private volatile bool _stop;
    private bool _buffering = true;

    private readonly bool _endless;
    private readonly long _stallTicks;
    private long _lastData = Stopwatch.GetTimestamp(); // when audio last arrived (or the stream opened)
    private bool _stalled;
    private long? _seekTo;      // a seek waiting for the worker
    private int _seekGeneration; // bumped by every seek: a chunk decoded before it is thrown away

    /// <param name="owned">Disposed along with the decoder (the HTTP response, say).</param>
    /// <param name="endless">A live station (no length): if it ends, the connection dropped, which counts as an error so it gets reconnected.</param>
    /// <param name="stallTimeout">How long a live station may send nothing while buffering (<see cref="DefaultStallTimeout"/>).</param>
    public BufferedDecoder(IAudioDecoder inner, IcyStream? icy = null, string? stationName = null, int? bitRateKbps = null, IDisposable? owned = null, bool endless = true,
        TimeSpan? stallTimeout = null)
    {
        _endless = endless;
        _stallTicks = (long)((stallTimeout ?? DefaultStallTimeout).TotalSeconds * Stopwatch.Frequency);
        IsLive = endless;
        // Asked once, here (off the UI thread): a decoder may have to read the end of the file to know.
        TotalFrames = endless ? null : inner.TotalFrames;
        _inner = inner;
        _owned = owned;
        StationName = stationName;
        BitRateKbps = bitRateKbps;
        _ring = new float[(int)(CapacitySeconds * inner.SampleRate) * inner.Channels];
        _prebufferSamples = (int)((endless ? PrebufferSeconds : FilePrebufferSeconds) * inner.SampleRate) * inner.Channels;
        if (icy is not null)
        {
            Title = icy.Title;
            icy.TitleChanged += t => { Title = t; TitleChanged?.Invoke(t); };
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "OmarchyAmp stream" };
        _thread.Start();
    }

    public int Channels => _inner.Channels;
    public int SampleRate => _inner.SampleRate;
    public long? TotalFrames { get; }
    public bool IsLive { get; }
    public bool EndOfStream { get; private set; }
    public string? Error { get; private set; }
    public string? Title { get; private set; }
    public string? StationName { get; }
    public int? BitRateKbps { get; }
    public event Action<string>? TitleChanged;

    public bool IsBuffering
    {
        get { lock (_lock) return _buffering && !EndOfStream; }
    }

    /// <summary>Seconds of audio waiting to be played.</summary>
    public double BufferedSeconds
    {
        get { lock (_lock) return (double)(_writePos - _readPos) / Channels / SampleRate; }
    }

    public int Read(Span<float> buffer)
    {
        lock (_lock)
        {
            if (_stalled) return 0;
            var available = _writePos - _readPos;
            if (_buffering)
            {
                if (available < _prebufferSamples && !EndOfStream)
                {
                    // A station that has gone quiet: the worker may be stuck in a read that never returns,
                    // so the reader calls it. The player then sees the end and the error, and reconnects.
                    if (_endless && Stopwatch.GetTimestamp() - _lastData > _stallTicks)
                    {
                        var seconds = (int)Math.Round((double)_stallTicks / Stopwatch.Frequency);
                        Error = _writePos == 0
                            ? $"The station answered but sent no audio for {seconds} seconds."
                            : $"The station went quiet: no audio for {seconds} seconds.";
                        _stalled = true;
                        EndOfStream = true;
                    }
                    return 0;
                }
                _buffering = false;
            }
            var n = (int)Math.Min(buffer.Length - buffer.Length % Channels, available);
            for (var i = 0; i < n; i++) buffer[i] = _ring[(_readPos + i) % _ring.Length];
            _readPos += n;
            if (_writePos == _readPos && !EndOfStream) _buffering = true; // ran dry: wait to refill
            Monitor.PulseAll(_lock);
            return n;
        }
    }

    /// <summary>Files only: drops what's buffered and has the worker carry on from <paramref name="frame"/>.</summary>
    public void Seek(long frame)
    {
        if (IsLive) throw new NotSupportedException("Live streams can't seek.");
        lock (_lock)
        {
            _seekTo = Math.Max(0, frame);
            _seekGeneration++;
            _readPos = _writePos;
            _buffering = true;
            EndOfStream = false;
            Monitor.PulseAll(_lock);
        }
    }

    private void Run()
    {
        var chunk = new float[4096 * Channels];
        try
        {
            while (!_stop)
            {
                long? seekTo;
                int generation;
                lock (_lock)
                {
                    seekTo = _seekTo;
                    _seekTo = null;
                    generation = _seekGeneration;
                }
                if (seekTo is { } target) _inner.Seek(target);

                var read = _inner.Read(chunk);
                if (read == 0)
                {
                    if (_endless && !_stop && Error is null)
                        Error = _inner is FfmpegDecoder { LastMessage: { } why } ? $"The station stopped sending ({why})." : "The station stopped sending.";
                    // A file that's finished may still be sought back into: wait for that (or the end).
                    lock (_lock)
                    {
                        if (generation != _seekGeneration) continue;
                        EndOfStream = true;
                        while (!_stop && !_endless && _seekTo is null) Monitor.Wait(_lock, 200);
                        if (_stop || _endless) break;
                    }
                    continue;
                }
                lock (_lock)
                {
                    while (!_stop && _seekTo is null && _ring.Length - (_writePos - _readPos) < read) Monitor.Wait(_lock, 200);
                    if (_stop) break;
                    if (generation != _seekGeneration) continue; // decoded before a seek: stale
                    for (var i = 0; i < read; i++) _ring[(_writePos + i) % _ring.Length] = chunk[i];
                    _writePos += read;
                    _lastData = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (Exception ex) when (!_stop)
        {
            Trace.WriteLine($"Stream stopped: {ex}");
            Error ??= ex is IOException or HttpRequestException ? "The connection was lost." : ex.Message;
        }
        catch (Exception) { /* stopping: the stream was closed under us */ }
        finally
        {
            lock (_lock) EndOfStream = true;
        }
    }

    public void Dispose()
    {
        _stop = true;
        lock (_lock) Monitor.PulseAll(_lock);
        // Closing the connection unblocks a read that's waiting on the network.
        _owned?.Dispose();
        _inner.Dispose();
        _thread.Join(1000);
    }
}
