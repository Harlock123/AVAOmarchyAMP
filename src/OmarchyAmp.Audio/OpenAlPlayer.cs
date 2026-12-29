using System.Diagnostics;
using OmarchyAmp.Core;
using Silk.NET.OpenAL;

namespace OmarchyAmp.Audio;

/// <summary>
/// Streams one track through OpenAL Soft. A background pump decodes into a short queue of buffers
/// and keeps it topped up; every decoded chunk also goes into a <see cref="SampleTap"/>, and the
/// play position (frames played plus the source's offset into its current buffer) says which of
/// those samples the listener is hearing, which keeps the visualizer in sync with the sound.
/// All AL calls are serialised by one lock.
/// </summary>
public sealed unsafe class OpenAlPlayer : IPlayer
{
    private const int BufferCount = 5;
    private const int ChunkFrames = 2048; // ~46 ms at 44.1 kHz; the queue holds ~230 ms, so EQ changes are heard quickly

    private readonly object _lock = new();
    private readonly AL _al;
    private readonly ALContext _alc;
    private readonly Device* _device;
    private readonly Context* _context;
    private readonly uint _source;
    private readonly uint[] _buffers = new uint[BufferCount];
    /// <summary>
    /// What one queued buffer holds: which source frames went in, and which output frames (what's
    /// heard) came out. They differ when the speed isn't 1×.
    /// </summary>
    private readonly record struct BufferSpan(long SourceStart, int SourceFrames, long OutStart, int OutFrames);
    private readonly Queue<BufferSpan> _queued = new(); // in the source's play order
    private readonly Queue<uint> _freeBuffers = new();
    private readonly SampleTap _tap = new();
    private readonly Thread _pump;
    private float[] _floats = new float[ChunkFrames * 8];
    private short[] _pcm = [];
    private volatile bool _disposed;

    private IAudioDecoder? _decoder;
    private int _outChannels;
    private long _decodedFrame;  // source frame the decoder will produce next
    private long _outFrame;      // output frame the next buffer starts at (the tap counts these)
    private long _playedSource;  // source position once everything queued has played
    private TimeStretcher? _stretcher;
    private readonly List<float> _stretched = new(1 << 15);
    private volatile bool _mono;
    private double _speed = 1;
    private bool _endOfFile;
    private float _volume = 0.8f;

    // Picking the output. Silk.NET wraps neither the device list (ALC_ENUMERATE_ALL_EXT) nor
    // alcReopenDeviceSOFT (ALC_SOFT_reopen_device, OpenAL Soft 1.23+, which moves a playing
    // device to another output and keeps its sources and buffers), so they are called directly.
    private const int AlcAllDevicesSpecifier = 0x1013;
    private readonly delegate* unmanaged[Cdecl]<Device*, int, byte*> _getString;
    private readonly delegate* unmanaged[Cdecl]<Device*, byte*, int*, byte> _reopen;
    private string? _outputDevice;

    // Noticing that the output has gone (ALC_EXT_disconnect): unplugged, switched off, the computer slept, the driver
    // restarted. OpenAL then calls every queued buffer played at once, for good, so a pump that went on refilling
    // would race silently through the track.
    private const int AlcConnected = 0x313;
    private const long ReopenEveryMs = 1000;
    private readonly delegate* unmanaged[Cdecl]<Device*, int, int, int*, void> _getInteger;
    private volatile bool _outputLost;
    private long _nextReopen;

    private OpenAlPlayer(AL al, ALContext alc, Device* device, Context* context, string? outputDevice)
    {
        _al = al;
        _alc = alc;
        _device = device;
        _context = context;
        _outputDevice = outputDevice;
        _getString = (delegate* unmanaged[Cdecl]<Device*, int, byte*>)alc.GetProcAddress(device, "alcGetString");
        if (alc.IsExtensionPresent(device, "ALC_SOFT_reopen_device"))
            _reopen = (delegate* unmanaged[Cdecl]<Device*, byte*, int*, byte>)alc.GetProcAddress(device, "alcReopenDeviceSOFT");
        if (alc.IsExtensionPresent(device, "ALC_EXT_disconnect"))
            _getInteger = (delegate* unmanaged[Cdecl]<Device*, int, int, int*, void>)alc.GetProcAddress(device, "alcGetIntegerv");
        _source = _al.GenSource();
        for (var i = 0; i < BufferCount; i++) _freeBuffers.Enqueue(_buffers[i] = _al.GenBuffer());
        ApplyVolume();
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "OmarchyAmp audio pump" };
        _pump.Start();
    }

    /// <summary>
    /// True where the user may pick the output. Not on macOS: there the sound always goes where
    /// System Settings → Sound sends it.
    /// </summary>
    public static bool OutputChoosable => !OperatingSystem.IsMacOS();

    /// <summary>
    /// Opens <paramref name="outputDevice"/> (the system's default when it is null, missing, or on
    /// macOS), or returns a <see cref="NullPlayer"/> saying why it couldn't.
    /// </summary>
    public static IPlayer CreateOrSilent(string? outputDevice = null)
    {
        try
        {
            var alc = ALContext.GetApi(soft: true);
            var al = AL.GetApi(soft: true);
            if (!OutputChoosable) outputDevice = null;
            Device* device = null;
            if (outputDevice is not null)
            {
                device = alc.OpenDevice(outputDevice);
                if (device == null) Trace.WriteLine($"Output \"{outputDevice}\" is not there; using the default.");
            }
            if (device == null)
            {
                outputDevice = null;
                device = alc.OpenDevice(null);
            }
            if (device == null) return new NullPlayer("No audio output device could be opened.");
            var context = alc.CreateContext(device, null);
            if (context == null || !alc.MakeContextCurrent(context))
            {
                alc.CloseDevice(device);
                return new NullPlayer("The audio device would not start (no OpenAL context).");
            }
            return new OpenAlPlayer(al, alc, device, context, outputDevice);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Audio unavailable: {ex}");
            return new NullPlayer($"Audio is unavailable: {ex.GetBaseException().Message}");
        }
    }

    public bool IsAvailable => true;

    public bool CanChooseOutput => OutputChoosable && _getString != null;

    public string? OutputDevice => _outputDevice;

    public IReadOnlyList<string> OutputDevices
    {
        get
        {
            if (!CanChooseOutput) return [];
            lock (_lock)
                return ParseList(_getString(null, AlcAllDevicesSpecifier));
        }
    }

    public bool SetOutputDevice(string? name)
    {
        if (!CanChooseOutput || _reopen == null || _disposed) return false;
        if (name == _outputDevice && !_outputLost) return true;
        lock (_lock)
        {
            var ok = Reopen(name);
            if (ok == 0)
            {
                Trace.WriteLine($"Could not move the sound to \"{name ?? "the default output"}\".");
                return false;
            }
            _outputDevice = name;
            if (_outputLost) Recovered();
            return true;
        }
    }

    private byte Reopen(string? name)
    {
        if (name is null) return _reopen(_device, null, null);
        var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        fixed (byte* p = bytes) return _reopen(_device, p, null);
    }

    /// <summary>Reads an ALC list: UTF-8 names, each ending in a nul, and an empty one at the end.</summary>
    internal static List<string> ParseList(byte* list)
    {
        var names = new List<string>();
        if (list == null) return names;
        while (*list != 0)
        {
            var name = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((IntPtr)list)!;
            names.Add(name);
            list += System.Text.Encoding.UTF8.GetByteCount(name) + 1;
        }
        return names;
    }
    public string? Problem => null;
    public PlaybackState State { get; private set; }
    public string? CurrentPath { get; private set; }
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }

    public TimeSpan? Duration
    {
        get
        {
            lock (_lock)
                return _decoder?.TotalFrames is { } total && SampleRate > 0 ? TimeSpan.FromSeconds((double)total / SampleRate) : null;
        }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_lock) return SampleRate > 0 ? TimeSpan.FromSeconds((double)PlayingFrame() / SampleRate) : TimeSpan.Zero;
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            lock (_lock)
            {
                _volume = Math.Clamp(value, 0, 1);
                ApplyVolume();
            }
        }
    }

    public Equalizer Equalizer { get; } = new();

    public event Action? TrackEnded;

    public bool IsLive { get; private set; }

    public bool IsBuffering
    {
        get
        {
            lock (_lock)
            {
                if (State != PlaybackState.Playing || _decoder is null) return false;
                _al.GetSourceProperty(_source, GetSourceInteger.SourceState, out var state);
                return state != (int)SourceState.Playing;
            }
        }
    }

    public string? StreamTitle => (_decoder as ILiveDecoder)?.Title;
    public string? StationName => (_decoder as ILiveDecoder)?.StationName;
    public int? BitRateKbps => (_decoder as ILiveDecoder)?.BitRateKbps;
    public string? LastError { get; private set; }

    public event Action<string>? StreamTitleChanged;

    public void Play(string path) => Play(AudioDecoders.Open(path), path); // opening can be slow: outside the lock

    public void Play(IAudioDecoder decoder, string path)
    {
        lock (_lock)
        {
            StopStream();
            _decoder = decoder;
            IsLive = decoder is ILiveDecoder { IsLive: true };
            LastError = null;
            if (decoder is ILiveDecoder live) live.TitleChanged += OnTitleChanged;
            CurrentPath = path;
            SampleRate = decoder.SampleRate;
            Channels = decoder.Channels;
            _outChannels = Math.Min(2, decoder.Channels);
            Equalizer.Configure(SampleRate, _outChannels);
            _decodedFrame = _outFrame = _playedSource = 0;
            _endOfFile = false;
            _tap.Reset(0);
            _stretcher = new TimeStretcher(SampleRate, _outChannels);
            Prime();
            StartIfReady();
            State = PlaybackState.Playing;
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (State != PlaybackState.Playing) return;
            _al.SourcePause(_source);
            State = PlaybackState.Paused;
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (State != PlaybackState.Paused) return;
            _al.SourcePlay(_source);
            State = PlaybackState.Playing;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopStream();
            State = PlaybackState.Stopped;
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_lock)
        {
            if (_decoder is not { } decoder || State == PlaybackState.Stopped || IsLive) return;
            var frame = (long)(Math.Max(0, position.TotalSeconds) * SampleRate);
            if (decoder.TotalFrames is { } total) frame = Math.Min(frame, Math.Max(0, total - 1));
            UnqueueAll();
            try
            {
                decoder.Seek(frame);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                // Can't seek this file: carry on from wherever the decoder is.
                Trace.WriteLine($"Seek failed: {ex.Message}");
                frame = _decodedFrame;
            }
            _decodedFrame = _playedSource = frame;
            _outFrame = 0;
            _endOfFile = false;
            Equalizer.Reset();
            _stretcher?.Reset();
            _tap.Reset(0);
            Prime();
            if (State == PlaybackState.Playing) StartIfReady();
        }
    }

    public int ReadVisualizerSamples(Span<float> destination)
    {
        long frame;
        lock (_lock)
        {
            if (State != PlaybackState.Playing) { destination.Clear(); return 0; }
            frame = PlayingOutFrame();
        }
        return _tap.Read(frame, destination);
    }

    public int ReadVisualizerSamples(Span<float> left, Span<float> right)
    {
        long frame;
        lock (_lock)
        {
            if (State != PlaybackState.Playing) { left.Clear(); right.Clear(); return 0; }
            frame = PlayingOutFrame();
        }
        return _tap.Read(frame, left, right);
    }

    /// <summary>Under the lock: the source frame the listener hears now (for the clock).</summary>
    private long PlayingFrame()
    {
        if (_decoder is null) return 0;
        if (!_queued.TryPeek(out var head)) return _playedSource;
        var offset = Math.Clamp(SampleOffset(), 0, head.OutFrames);
        return head.SourceStart + (long)((double)offset * head.SourceFrames / Math.Max(1, head.OutFrames));
    }

    /// <summary>Under the lock: the output frame being heard now (for the visualizer).</summary>
    private long PlayingOutFrame() => _queued.TryPeek(out var head) ? head.OutStart + Math.Clamp(SampleOffset(), 0, head.OutFrames) : _outFrame;

    private int SampleOffset()
    {
        _al.GetSourceProperty(_source, GetSourceInteger.SampleOffset, out var offset);
        return offset;
    }

    public bool Mono
    {
        get => _mono;
        set => _mono = value;
    }

    /// <summary>0.25× to 2×, pitch kept. Live streams always play at 1× (they can't be read faster than they arrive).</summary>
    public double Speed
    {
        get => Volatile.Read(ref _speed);
        set => Volatile.Write(ref _speed, Math.Clamp(value, TimeStretcher.MinSpeed, TimeStretcher.MaxSpeed));
    }

    private void ApplyVolume() => _al.SetSourceProperty(_source, SourceFloat.Gain, _volume * _volume);

    /// <summary>Under the lock: fills and queues every free buffer.</summary>
    private void Prime()
    {
        while (_freeBuffers.TryPeek(out var buffer) && Fill(buffer))
        {
            _freeBuffers.Dequeue();
            _al.SourceQueueBuffers(_source, [buffer]);
        }
    }

    /// <summary>
    /// Under the lock: starts (or restarts, after running dry) the source once the queue is full,
    /// or once the end has been reached and what's left is queued. A full queue before starting
    /// is what keeps a slow network from stuttering.
    /// </summary>
    private void StartIfReady()
    {
        _al.GetSourceProperty(_source, GetSourceInteger.SourceState, out var state);
        if (state == (int)SourceState.Playing) return;
        _al.GetSourceProperty(_source, GetSourceInteger.BuffersQueued, out var queued);
        if (queued == BufferCount || (_endOfFile && queued > 0)) _al.SourcePlay(_source);
    }

    private void OnTitleChanged(string title) => StreamTitleChanged?.Invoke(title);

    /// <summary>Under the lock: decodes the next chunk into a buffer. False at the end of the file.</summary>
    private bool Fill(uint buffer)
    {
        if (_decoder is not { } decoder || _endOfFile) return false;
        var inChannels = decoder.Channels;
        var stretcher = _stretcher!;
        stretcher.Speed = IsLive ? 1 : Speed;

        // Read until the stretcher has something to give (at 1× that's the first read). Reading
        // speed × a chunk keeps each buffer about a chunk long, so latency stays the same at any speed.
        var sourceStart = _decodedFrame;
        var sourceFrames = 0;
        Span<float> output = default;
        for (var attempt = 0; attempt < 16 && output.IsEmpty; attempt++)
        {
            var frames = ReadSource(decoder, (int)Math.Clamp(ChunkFrames * stretcher.Speed, 256, ChunkFrames * 2));
            if (frames == 0) return false; // nothing yet (a stream), or the end
            sourceFrames += frames;
            var mixed = inChannels == _outChannels ? _floats.AsSpan(0, frames * inChannels) : DownmixInPlace(_floats, frames, inChannels);
            if (stretcher.IsBypassed)
            {
                output = mixed;
            }
            else
            {
                _stretched.Clear();
                stretcher.Process(mixed, _stretched);
                output = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_stretched);
            }
        }
        if (output.IsEmpty) return false;

        Equalizer.Process(output); // before the tap: the visualizer shows what the EQ made of it
        if (_mono && _outChannels == 2)
            for (var i = 0; i + 1 < output.Length; i += 2) output[i] = output[i + 1] = (output[i] + output[i + 1]) * 0.5f;

        var outFrames = output.Length / _outChannels;
        if (_pcm.Length != output.Length) _pcm = new short[output.Length];
        for (var i = 0; i < output.Length; i++) _pcm[i] = (short)Math.Clamp(output[i] * 32767f, -32768f, 32767f);

        _tap.Write(output, _outChannels);
        _al.BufferData(buffer, _outChannels == 1 ? BufferFormat.Mono16 : BufferFormat.Stereo16, _pcm, SampleRate);
        _queued.Enqueue(new BufferSpan(sourceStart, sourceFrames, _outFrame, outFrames));
        _outFrame += outFrames;
        return true;
    }

    /// <summary>Under the lock: decodes up to <paramref name="frames"/> source frames into <c>_floats</c>; 0 for none.</summary>
    private int ReadSource(IAudioDecoder decoder, int frames)
    {
        var inChannels = decoder.Channels;
        var want = frames * inChannels;
        if (_floats.Length < want) _floats = new float[want];
        int read;
        try
        {
            read = decoder.Read(_floats.AsSpan(0, want));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or IndexOutOfRangeException)
        {
            Trace.WriteLine($"Decoding stopped early: {ex.Message}");
            read = 0;
        }
        if (read <= 0)
        {
            // A live stream with nothing buffered yet isn't over: try again on the next tick.
            if (decoder is ILiveDecoder { EndOfStream: false }) return 0;
            if (decoder is ILiveDecoder { Error: { } error }) LastError = error;
            _endOfFile = true;
            return 0;
        }
        var got = read / inChannels;
        _decodedFrame += got;
        return got;
    }

    private static Span<float> DownmixInPlace(float[] samples, int frames, int channels)
    {
        for (var f = 0; f < frames; f++)
        {
            float left = 0, right = 0;
            for (var c = 0; c < channels; c++)
            {
                var s = samples[f * channels + c];
                if (c % 2 == 0) left += s; else right += s;
            }
            var perSide = (channels + 1) / 2;
            samples[f * 2] = left / perSide;
            samples[f * 2 + 1] = right / Math.Max(1, channels / 2);
        }
        return samples.AsSpan(0, frames * 2);
    }

    private void UnqueueAll()
    {
        _al.SourceStop(_source);
        _al.GetSourceProperty(_source, GetSourceInteger.BuffersQueued, out var queued);
        if (queued > 0) _al.SourceUnqueueBuffers(_source, new uint[queued]);
        _al.SetSourceProperty(_source, SourceInteger.Buffer, 0);
        _freeBuffers.Clear();
        foreach (var b in _buffers) _freeBuffers.Enqueue(b);
        _queued.Clear();
    }

    private void StopStream()
    {
        UnqueueAll();
        if (_decoder is ILiveDecoder live) live.TitleChanged -= OnTitleChanged;
        _decoder?.Dispose();
        _decoder = null;
        IsLive = false;
        CurrentPath = null;
        _decodedFrame = _outFrame = _playedSource = 0;
        _stretcher = null;
        _tap.Reset(0);
    }

    private void PumpLoop()
    {
        while (!_disposed)
        {
            var ended = false;
            lock (_lock)
            {
                if (!_disposed && State == PlaybackState.Playing && _decoder is not null) ended = PumpOnce();
            }
            if (ended) TrackEnded?.Invoke();
            Thread.Sleep(10);
        }
    }

    public bool OutputLost => _outputLost;

    private bool Connected()
    {
        if (_getInteger == null) return true; // can't tell
        var connected = 1;
        _getInteger(_device, AlcConnected, 1, &connected);
        return connected != 0;
    }

    /// <summary>
    /// Under the lock: true when the output has gone, having tried (at most once a second) to get one back: the one
    /// picked, else the system's default. The queue must then be left alone until the next tick, whether or not one
    /// was found; the track waits where it was.
    /// </summary>
    private bool LostOutput()
    {
        if (Connected()) return false;
        var now = Environment.TickCount64;
        if (!_outputLost)
        {
            Trace.WriteLine("The audio output has gone; looking for another.");
            _outputLost = true;
            _nextReopen = now;
        }
        if (now < _nextReopen || _reopen == null) return true;
        _nextReopen = now + ReopenEveryMs;
        if (Reopen(_outputDevice) == 0)
        {
            if (_outputDevice is null || Reopen(null) == 0) return true;
            _outputDevice = null;
        }
        if (Connected()) Recovered();
        return true;
    }

    /// <summary>Under the lock: plays the queue again from its first buffer, the one that was cut off.</summary>
    private void Recovered()
    {
        _outputLost = false;
        Trace.WriteLine("The audio output is back.");
        if (State == PlaybackState.Playing) StartIfReady();
    }

    /// <summary>Under the lock: recycles played buffers. True when the track has played out.</summary>
    private bool PumpOnce()
    {
        _al.GetSourceProperty(_source, GetSourceInteger.BuffersProcessed, out var processed);
        // Asked after counting, since a count from a lost output is wrong (and out of date once another is found).
        if (LostOutput()) return false;
        var one = new uint[1];
        for (var i = 0; i < processed; i++)
        {
            _al.SourceUnqueueBuffers(_source, one);
            if (_queued.TryDequeue(out var done)) _playedSource = done.SourceStart + done.SourceFrames;
            _freeBuffers.Enqueue(one[0]);
        }
        Prime();
        StartIfReady(); // after an underrun, waits for a full queue again

        _al.GetSourceProperty(_source, GetSourceInteger.BuffersQueued, out var queued);
        if (queued > 0 || !_endOfFile) return false;

        StopStream();
        State = PlaybackState.Stopped;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pump.Join(500);
        lock (_lock)
        {
            StopStream();
            _al.DeleteSource(_source);
            foreach (var b in _buffers) _al.DeleteBuffer(b);
            _alc.MakeContextCurrent(null);
            _alc.DestroyContext(_context);
            _alc.CloseDevice(_device);
        }
    }
}
