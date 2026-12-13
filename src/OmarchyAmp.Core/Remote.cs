using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmarchyAmp.Core;

internal static class RemoteJson
{
    /// <summary>Plain text in the JSON ("+5", not "\u002B5"): people read and type this protocol too.</summary>
    public static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}

/// <summary>One command for the running player: its name and the words after it.</summary>
public sealed record RemoteRequest(string Command, IReadOnlyList<string> Args)
{
    public const int Version = 1;

    public string ToJson() => new JsonObject
    {
        ["version"] = Version,
        ["command"] = Command,
        ["args"] = new JsonArray(Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
    }.ToJsonString(RemoteJson.Options);

    public static RemoteRequest Parse(string json)
    {
        JsonObject root;
        try { root = JsonNode.Parse(json) as JsonObject ?? throw new RemoteException("A request must be a JSON object."); }
        catch (JsonException) { throw new RemoteException("A request must be one line of JSON."); }
        if (root["version"]?.GetValueKind() != JsonValueKind.Number || root["version"]!.GetValue<int>() != Version)
            throw new RemoteException($"Only version {Version} requests are understood.");
        var command = root["command"]?.GetValueKind() == JsonValueKind.String ? root["command"]!.GetValue<string>() : null;
        if (string.IsNullOrWhiteSpace(command)) throw new RemoteException("A request needs a command.");
        var args = (root["args"] as JsonArray ?? []).Select(a => a?.GetValueKind() == JsonValueKind.String ? a.GetValue<string>() : a?.ToJsonString() ?? "").ToList();
        return new RemoteRequest(command.Trim().ToLowerInvariant(), args);
    }
}

/// <summary>The player's answer: what it did (or why not), and the state after it.</summary>
public sealed record RemoteResponse(bool Ok, string? Message = null, JsonObject? State = null, JsonArray? Items = null)
{
    public string ToJson()
    {
        var json = new JsonObject { ["version"] = RemoteRequest.Version, ["ok"] = Ok };
        if (Message is not null) json[Ok ? "message" : "error"] = Message;
        if (State is not null) json["state"] = State.DeepClone();
        if (Items is not null) json["items"] = Items.DeepClone();
        return json.ToJsonString(RemoteJson.Options);
    }

    public static RemoteResponse Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new RemoteException("The player's answer wasn't JSON.");
        var ok = root["ok"]?.GetValueKind() == JsonValueKind.True;
        var message = (ok ? root["message"] : root["error"])?.GetValue<string>();
        return new RemoteResponse(ok, message, root["state"] as JsonObject, root["items"] as JsonArray);
    }

    public static RemoteResponse Error(string message) => new(false, message);
}

/// <summary>A command the player turned down, or a connection that failed. The message is for the user.</summary>
public sealed class RemoteException(string message) : Exception(message);

/// <summary>
/// How the control CLI reaches the running player: newline-delimited JSON over a Unix socket
/// (which Windows 10 and later have too) next to settings.json, readable only by its owner.
/// </summary>
public static class RemoteControl
{
    /// <summary>The socket: AVAOMARCHYAMP_SOCKET if set, else player.sock beside settings.json.</summary>
    public static string SocketPath =>
        Environment.GetEnvironmentVariable("AVAOMARCHYAMP_SOCKET") is { Length: > 0 } path
            ? path
            : Path.Combine(Path.GetDirectoryName(AppSettings.DefaultPath)!, "player.sock");

    private const int MaxLine = 1 << 20;

    /// <summary>Sends one request and waits for the answer.</summary>
    /// <exception cref="RemoteException">Nothing is listening, or the answer didn't come.</exception>
    public static async Task<RemoteResponse> SendAsync(RemoteRequest request, string? socketPath = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        socketPath ??= SocketPath;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), limit.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new RemoteException(NotRunning);
        }
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        try
        {
            await WriteLineAsync(stream, request.ToJson(), limit.Token);
            var line = await ReadLineAsync(stream, limit.Token) ?? throw new RemoteException("The player closed the connection without answering.");
            return RemoteResponse.Parse(line);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RemoteException("The player didn't answer in time.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or JsonException)
        {
            throw new RemoteException($"Lost the player: {ex.Message}");
        }
    }

    public const string NotRunning = "AVAOmarchyAMP isn't running. Start it first (with no command, or with files to play).";

    /// <summary>True when a player answers on the socket.</summary>
    public static bool IsRunning(string? socketPath = null)
    {
        socketPath ??= SocketPath;
        if (!File.Exists(socketPath)) return false;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    internal static async Task WriteLineAsync(Stream stream, string json, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"), ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>One line (without its newline), null if the stream ended first; at most 1 MB.</summary>
    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) return bytes.Length > 0 ? Encoding.UTF8.GetString(bytes.ToArray()) : null;
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, n);
            bytes.Write(buffer, 0, newline >= 0 ? newline : n);
            if (newline >= 0) return Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Length > MaxLine) throw new IOException("A request was too long.");
        }
    }
}

/// <summary>
/// The player's end of the socket: answers each connection's requests, one JSON line each,
/// through a handler (which the app runs on its UI thread).
/// </summary>
public sealed class RemoteServer : IDisposable
{
    private readonly Socket _listener;
    private readonly Func<RemoteRequest, Task<RemoteResponse>> _handle;
    private readonly CancellationTokenSource _stop = new();
    public string SocketPath { get; }

    private RemoteServer(Socket listener, string path, Func<RemoteRequest, Task<RemoteResponse>> handle)
    {
        _listener = listener;
        SocketPath = path;
        _handle = handle;
        _ = Task.Run(AcceptLoop);
    }

    /// <summary>Starts listening, or returns null when another player already is (or the socket can't be made).</summary>
    public static RemoteServer? Start(Func<RemoteRequest, Task<RemoteResponse>> handle, string? socketPath = null)
    {
        socketPath ??= RemoteControl.SocketPath;
        if (RemoteControl.IsRunning(socketPath)) return null;
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(socketPath)!);
            if (File.Exists(socketPath)) File.Delete(socketPath); // left by a player that didn't close cleanly
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(8);
            return new RemoteServer(listener, socketPath, handle);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            System.Diagnostics.Trace.WriteLine($"No remote control: {ex.Message}");
            listener.Dispose();
            return null;
        }
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(Socket client)
    {
        using (client)
        await using (var stream = new NetworkStream(client, ownsSocket: false))
        {
            try
            {
                while (await RemoteControl.ReadLineAsync(stream, _stop.Token) is { } line)
                {
                    if (line.Trim().Length == 0) continue;
                    RemoteResponse response;
                    try { response = await _handle(RemoteRequest.Parse(line)); }
                    catch (RemoteException ex) { response = RemoteResponse.Error(ex.Message); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { response = RemoteResponse.Error($"Failed: {ex.Message}"); }
                    await RemoteControl.WriteLineAsync(stream, response.ToJson(), _stop.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        try { File.Delete(SocketPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Reading the commands' words: on/off/toggle, volumes, times, speeds. Each throws <see cref="RemoteException"/> with what it wanted.</summary>
public static class RemoteArgs
{
    /// <summary>"on", "off" or "toggle" (also yes/no, true/false, 1/0); nothing means toggle.</summary>
    public static bool Switch(IReadOnlyList<string> args, bool current, string what) => args.Count == 0 ? !current : args[0].ToLowerInvariant() switch
    {
        "on" or "yes" or "true" or "1" => true,
        "off" or "no" or "false" or "0" => false,
        "toggle" => !current,
        _ => throw new RemoteException($"{what} takes on, off or toggle, not “{args[0]}”."),
    };

    /// <summary>"off", "all", "one" or "cycle" (nothing means cycle).</summary>
    public static RepeatMode Repeat(IReadOnlyList<string> args, RepeatMode current) => args.Count == 0 ? Cycle(current) : args[0].ToLowerInvariant() switch
    {
        "off" or "none" => RepeatMode.Off,
        "all" or "on" => RepeatMode.All,
        "one" or "track" => RepeatMode.One,
        "cycle" => Cycle(current),
        _ => throw new RemoteException($"repeat takes off, all, one or cycle, not “{args[0]}”."),
    };

    private static RepeatMode Cycle(RepeatMode m) => m switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };

    /// <summary>A volume in percent: "70" sets it, "+5" and "-5" change it. Returns 0..1.</summary>
    public static double Volume(string arg, double current)
    {
        var text = arg.Trim().TrimEnd('%');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new RemoteException($"volume takes a percentage such as 70, +5 or -5, not “{arg}”.");
        var percent = text.StartsWith('+') || text.StartsWith('-') ? current * 100 + value : value;
        return Math.Clamp(percent, 0, 100) / 100;
    }

    /// <summary>
    /// Where to seek, in seconds: "+10" and "-10" move from <paramref name="position"/>; "90",
    /// "1:30" and "1:02:03" are from the start.
    /// </summary>
    public static double Seek(string arg, double position)
    {
        var text = arg.Trim();
        var relative = text.StartsWith('+') || text.StartsWith('-');
        var sign = text.StartsWith('-') ? -1 : 1;
        var seconds = Time(relative ? text[1..] : text) ?? throw new RemoteException($"seek takes seconds or m:ss (+10 and -10 move from here), not “{arg}”.");
        return Math.Max(0, relative ? position + sign * seconds : seconds);
    }

    /// <summary>"90", "1:30", "1:02:03" or "90.5" as seconds; null if it isn't one.</summary>
    public static double? Time(string text)
    {
        var parts = text.Split(':');
        if (parts.Length > 3) return null;
        double total = 0;
        foreach (var (part, i) in parts.Select((p, i) => (p, i)))
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || !double.IsFinite(v)) return null;
            if (i > 0 && v >= 60) return null;
            total = total * 60 + v;
        }
        return total;
    }

    /// <summary>A speed such as 1.5, 1.5x or "reset" (1).</summary>
    public static double Speed(string arg)
    {
        var text = arg.Trim().TrimEnd('x', 'X', '×');
        if (text.Equals("reset", StringComparison.OrdinalIgnoreCase) || text.Equals("normal", StringComparison.OrdinalIgnoreCase)) return 1;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) || speed < TimeStretcher.MinSpeed - 1e-9 || speed > TimeStretcher.MaxSpeed + 1e-9)
            throw new RemoteException($"speed takes {TimeStretcher.MinSpeed} to {TimeStretcher.MaxSpeed} (or reset), not “{arg}”.");
        return speed;
    }

    /// <summary>The one of <paramref name="choices"/> named (case and spaces ignored), else a message listing them.</summary>
    public static string Choose(string arg, IEnumerable<string> choices, string what)
    {
        static string Key(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var list = choices.ToList();
        return list.FirstOrDefault(c => Key(c) == Key(arg))
               ?? throw new RemoteException($"No {what} called “{arg}”. Choose from: {string.Join(", ", list)}.");
    }
}

/// <summary>The player's state as the CLI prints it.</summary>
public static class RemoteStatus
{
    /// <summary>Two or three lines: what's playing and where, then the switches.</summary>
    public static string Format(JsonObject state)
    {
        string? S(string key) => state[key]?.GetValueKind() == JsonValueKind.String ? state[key]!.GetValue<string>() : null;
        // Numbers built in this process may be ints; ones read from JSON are not. Their text reads either way.
        double? N(string key) => state[key]?.GetValueKind() == JsonValueKind.Number
            ? double.Parse(state[key]!.ToJsonString(), CultureInfo.InvariantCulture) : null;
        bool B(string key) => state[key]?.GetValueKind() == JsonValueKind.True;

        var playback = S("state") ?? "stopped";
        var icon = playback switch { "playing" => "▶", "paused" => "‖", "connecting" => "…", _ => "■" };
        var sb = new StringBuilder();
        var title = S("title");
        if (title is null) sb.Append($"{icon} {Capital(playback)}");
        else
        {
            var time = B("live") ? "live" : N("duration") is { } d ? $"{Clock(N("position") ?? 0)} / {Clock(d)}" : Clock(N("position") ?? 0);
            sb.Append($"{icon} {Capital(playback)}  {time}  {title}");
            if (S("stream_title") is { } now) sb.Append($" — {now}");
        }
        sb.AppendLine();
        var where = S("source") is { } source ? $"from {source}" : null;
        var position = N("track") is { } t && N("tracks") is { } n ? $"track {t:0} of {n:0}" : null;
        var details = S("info") is { Length: > 0 } info && playback is "playing" or "paused" ? info : null;
        if (where is not null || position is not null || details is not null)
            sb.AppendLine("  " + string.Join("  ·  ", new[] { details, position, where }.OfType<string>()));
        sb.Append($"  volume {N("volume") ?? 0:0}%  speed {N("speed") ?? 1:0.00}×  shuffle {(B("shuffle") ? "on" : "off")}  repeat {S("repeat") ?? "off"}  mono {(B("mono") ? "on" : "off")}  eq {S("eq") ?? "off"}");
        return sb.ToString();
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static string Clock(double seconds) => TimeText.Format(TimeSpan.FromSeconds(Math.Max(0, seconds)));
}
