using System.Net.Http.Headers;

namespace OmarchyAmp.Audio;

/// <summary>
/// A seekable, read-only view of a file on a web server that supports range requests: it fetches
/// 256 KB blocks as they're read (and the next one ahead of time), keeps them, and serves seeks
/// (a decoder looking at the end for the length, or the user jumping ahead) with one request.
/// Reads block on the network, so use it behind a <see cref="BufferedDecoder"/>, never under the audio lock.
/// </summary>
public sealed class HttpRangeStream : Stream
{
    private const int BlockSize = 256 * 1024;
    private const int MaxBlocks = 64;

    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private readonly Dictionary<long, Task<byte[]>> _blocks = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cancel = new();
    private long _position;

    /// <param name="headers">Headers the server wants on every request (yt-dlp says which).</param>
    public HttpRangeStream(HttpClient http, Uri url, long length, IReadOnlyDictionary<string, string>? headers = null)
    {
        _http = http;
        _url = url;
        _headers = headers;
        Length = length;
    }

    public override long Length { get; }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, Length);
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= Length || buffer.IsEmpty) return 0;
        var index = _position / BlockSize;
        var block = Block(index);
        if (index + 1 < BlockCount) Block(index + 1); // read ahead
        var data = block.GetAwaiter().GetResult();
        var within = (int)(_position - index * BlockSize);
        var n = Math.Min(buffer.Length, data.Length - within);
        if (n <= 0) return 0;
        data.AsSpan(within, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    private long BlockCount => (Length + BlockSize - 1) / BlockSize;

    private Task<byte[]> Block(long index)
    {
        lock (_lock)
        {
            if (_blocks.TryGetValue(index, out var task) && !task.IsFaulted && !task.IsCanceled) return task;
            // Keep at most 16 MB: forget finished blocks furthest from here (a long mix needn't sit in memory).
            if (_blocks.Count >= MaxBlocks)
                foreach (var far in _blocks.Where(b => b.Value.IsCompleted).OrderByDescending(b => Math.Abs(b.Key - index)).Take(_blocks.Count - MaxBlocks + 1).Select(b => b.Key).ToList())
                    _blocks.Remove(far);
            return _blocks[index] = FetchAsync(index);
        }
    }

    private async Task<byte[]> FetchAsync(long index)
    {
        var from = index * BlockSize;
        var to = Math.Min(Length, from + BlockSize) - 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var request = new HttpRequestMessage(HttpMethod.Get, _url);
                HttpSource.AddHeaders(request, _headers);
                request.Headers.Range = new RangeHeaderValue(from, to);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
                    throw new IOException($"The server didn't send part of the file (HTTP {(int)response.StatusCode}).");
                var data = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (data.Length != to - from + 1) throw new IOException("The server sent a short block.");
                return data;
            }
            catch (Exception ex) when (attempt < 3 && !_cancel.IsCancellationRequested && ex is HttpRequestException or IOException or TaskCanceledException)
            {
                await Task.Delay(500 * attempt);
            }
            catch (TaskCanceledException) when (!_cancel.IsCancellationRequested)
            {
                throw new IOException("The server stopped answering.");
            }
            catch (HttpRequestException ex)
            {
                throw new IOException($"Download failed: {ex.Message}", ex);
            }
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cancel.Cancel();
        base.Dispose(disposing);
    }
}
