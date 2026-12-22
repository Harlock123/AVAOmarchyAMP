using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OmarchyAmp.Audio;

/// <summary>
/// The FFmpeg packed into the program (native/ffmpeg: a minimal, audio-only, LGPL build with a small shim,
/// one library per platform). It decodes what the managed decoders don't (AAC and HE-AAC, Opus, FLAC, HLS's
/// MPEG-TS and fragmented MP4, M4A, WMA...) inside the app's own process: nothing to install, and no helper
/// program started, which locked-down machines often forbid. The app does the networking and hands it bytes.
/// </summary>
public static partial class LibAv
{
    internal const string Library = "avaffmpeg";
    private const int Abi = 1;

    private static readonly Lazy<string?> LoadedVersion = new(() =>
    {
        try
        {
            if (Native.ava_abi() != Abi) return null;
            return Marshal.PtrToStringUTF8(Native.ava_ffmpeg_version()) ?? "?";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Trace.WriteLine($"The built-in FFmpeg isn't there ({ex.GetType().Name}); falling back to an installed ffmpeg.");
            return null;
        }
    });

    /// <summary>The packed-in FFmpeg loaded (it's missing only in a development build that hasn't run native/ffmpeg/build.sh).</summary>
    public static bool IsAvailable => LoadedVersion.Value is not null;

    /// <summary>Its FFmpeg version ("9.1"), or null.</summary>
    public static string? Version => LoadedVersion.Value;

    internal static unsafe partial class Native
    {
        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ava_abi();

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint ava_ffmpeg_version();

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint ava_open(delegate* unmanaged[Cdecl]<nint, byte*, int, int> read,
            delegate* unmanaged[Cdecl]<nint, long, int, long> seek, nint opaque, byte* formatHint, byte* error, int errorSize);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ava_read(nint handle, float* output, int frames);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ava_seek(nint handle, double seconds);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial double ava_duration(nint handle);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint ava_codec(nint handle);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ava_bit_rate(nint handle);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint ava_error(nint handle);

        [LibraryImport(Library), UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void ava_close(nint handle);
    }

    /// <summary>The demuxer to skip probing with, from a stream's content type; null to let FFmpeg look.</summary>
    public static string? FormatFor(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "audio/aac" or "audio/aacp" or "audio/x-aac" or "audio/aac-adts" or "audio/x-hx-aac-adts" => "aac",
        "audio/ogg" or "application/ogg" or "audio/opus" or "audio/vorbis" or "audio/x-ogg" => "ogg",
        "video/mp2t" => "mpegts",
        _ => null,
    };
}

/// <summary>
/// Decodes any stream the built-in FFmpeg can read into 44.1 kHz float stereo. A seekable stream (a file, or
/// one on a server) has a length and seeks; any other is a station. Reads block on <paramref name="stream"/>,
/// so use it behind a <see cref="BufferedDecoder"/> for network sources.
/// </summary>
public sealed unsafe class LibAvDecoder : IAudioDecoder
{
    private const int Rate = 44100;
    private const int Stereo = 2;

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly object _gate = new();
    private GCHandle _self;
    private nint _handle;
    private volatile bool _closed;
    private Exception? _failure; // what the stream threw, which says more than FFmpeg's "I/O error"

    /// <param name="formatHint">An FFmpeg demuxer name (<see cref="LibAv.FormatFor"/>) to skip probing, or null.</param>
    /// <param name="duration">The length when it's known already (and the stream doesn't say).</param>
    public LibAvDecoder(Stream stream, string? formatHint = null, bool ownsStream = true, TimeSpan? duration = null)
    {
        _stream = stream;
        _ownsStream = ownsStream;
        _self = GCHandle.Alloc(this);
        var error = stackalloc byte[256];
        error[0] = 0;
        var hint = formatHint is null ? null : System.Text.Encoding.ASCII.GetBytes(formatHint + "\0");
        fixed (byte* hintPtr = hint)
        {
            _handle = LibAv.Native.ava_open(&OnRead, stream.CanSeek ? &OnSeek : null, GCHandle.ToIntPtr(_self), hintPtr, error, 256);
        }
        if (_handle == 0)
        {
            var why = _failure?.Message ?? Marshal.PtrToStringUTF8((nint)error);
            var failure = _failure;
            Release();
            if (_ownsStream) stream.Dispose();
            throw failure is IOException or HttpRequestException ? new IOException(why, failure) : new InvalidDataException(why + ".");
        }
        Codec = Marshal.PtrToStringUTF8(LibAv.Native.ava_codec(_handle));
        BitRateKbps = LibAv.Native.ava_bit_rate(_handle) is var kbps and > 0 ? kbps : null;
        var seconds = LibAv.Native.ava_duration(_handle);
        TotalFrames = stream.CanSeek && seconds > 0 ? (long)(seconds * Rate)
            : duration is { } known ? (long)(known.TotalSeconds * Rate) : null;
    }

    /// <summary>A file on disk.</summary>
    public static LibAvDecoder OpenFile(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16));

    public int Channels => Stereo;
    public int SampleRate => Rate;
    public long? TotalFrames { get; }

    /// <summary>FFmpeg's name for the decoder ("aac", "opus", "flac").</summary>
    public string? Codec { get; }

    /// <summary>The stream's bit rate, when it says.</summary>
    public int? BitRateKbps { get; }

    public int Read(Span<float> buffer)
    {
        var frames = buffer.Length / Stereo;
        if (frames == 0) return 0;
        lock (_gate)
        {
            if (_closed || _handle == 0) return 0;
            int got;
            fixed (float* p = buffer) got = LibAv.Native.ava_read(_handle, p, frames);
            if (got >= 0) return got * Stereo;
            if (_closed) return 0;
            var why = _failure?.Message ?? Marshal.PtrToStringUTF8(LibAv.Native.ava_error(_handle)) ?? "The stream broke off.";
            throw _failure is not null || why.StartsWith("The stream broke off", StringComparison.Ordinal)
                ? new IOException(why, _failure)
                : new InvalidDataException(why);
        }
    }

    public void Seek(long frame)
    {
        if (!_stream.CanSeek) throw new NotSupportedException("Live streams can't seek.");
        lock (_gate)
        {
            if (_closed || _handle == 0) return;
            _failure = null;
            var r = LibAv.Native.ava_seek(_handle, Math.Max(0, frame) / (double)Rate);
            if (r < 0) Trace.WriteLine($"Seek failed: {Marshal.PtrToStringUTF8(LibAv.Native.ava_error(_handle))}");
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        // Closing the stream first makes a read that's waiting on the network fail at once, so the decoder is free.
        if (_ownsStream) _stream.Dispose();
        if (Monitor.TryEnter(_gate, TimeSpan.FromSeconds(5)))
        {
            try { Release(); }
            finally { Monitor.Exit(_gate); }
        }
        else
        {
            // Still stuck in a read: leaking the decoder is better than freeing it under FFmpeg's feet.
            Trace.WriteLine("The decoder didn't come back from a read; leaving it.");
        }
    }

    private void Release()
    {
        if (_handle != 0) LibAv.Native.ava_close(_handle);
        _handle = 0;
        if (_self.IsAllocated) _self.Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnRead(nint opaque, byte* buffer, int size)
    {
        if (GCHandle.FromIntPtr(opaque).Target is not LibAvDecoder self || self._closed) return -1;
        try
        {
            return self._stream.Read(new Span<byte>(buffer, size));
        }
        catch (Exception ex)
        {
            if (!self._closed) self._failure = ex;
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long OnSeek(nint opaque, long offset, int whence)
    {
        if (GCHandle.FromIntPtr(opaque).Target is not LibAvDecoder self || self._closed) return -1;
        try
        {
            var stream = self._stream;
            return whence switch
            {
                0x10000 => stream.Length, // AVSEEK_SIZE
                0 => stream.Seek(offset, SeekOrigin.Begin),
                1 => stream.Seek(offset, SeekOrigin.Current),
                2 => stream.Seek(offset, SeekOrigin.End),
                _ => -1,
            };
        }
        catch (Exception ex)
        {
            if (!self._closed) self._failure = ex;
            return -1;
        }
    }
}
