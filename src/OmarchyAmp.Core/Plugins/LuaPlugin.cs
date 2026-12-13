using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MoonSharp.Interpreter;

namespace OmarchyAmp.Core.Plugins;

/// <summary>
/// A Lua plugin, run by MoonSharp (Lua 5.2 in managed code) on a thread of its own. The script
/// gets Lua's safe libraries (no io, os.execute, load or require) and the <c>amp</c> table, a
/// thin layer over the host calls. Every handler runs as a coroutine that is interrupted every
/// 1000 instructions, so one that runs too long (not counting time spent waiting in host calls)
/// stops the plugin instead of the player.
/// </summary>
public sealed class LuaPlugin : PluginRuntime
{
    public static TimeSpan HandlerLimit { get; set; } = TimeSpan.FromSeconds(5);
    public static TimeSpan CommandLimit { get; set; } = TimeSpan.FromSeconds(30);
    private const int QueueLength = 256;

    private readonly PluginHost _host;
    private readonly BlockingCollection<Action> _work = new(QueueLength);
    private readonly Thread _thread;
    private Script? _script;
    private Table? _handlers, _commands, _timers;
    private TimeSpan _hostTime;
    private volatile string[] _commandNames = [];
    private bool _warnedFull;

    public LuaPlugin(PluginManifest manifest, PluginHost host) : base(manifest)
    {
        _host = host;
        _thread = new Thread(Work) { IsBackground = true, Name = $"plugin {manifest.Id}" };
        _thread.Start();
    }

    public override IReadOnlyList<string> Commands => _commandNames;

    public override void Start()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { Load(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        });
        try
        {
            if (!done.Task.Wait(HandlerLimit + TimeSpan.FromSeconds(60))) throw new PluginException("It took too long to start.");
        }
        catch (AggregateException ex) when (ex.InnerException is { } inner)
        {
            throw inner as PluginException ?? new PluginException(inner.Message);
        }
    }

    private void Load()
    {
        var script = new Script(CoreModules.Preset_SoftSandbox & ~CoreModules.LoadMethods);
        script.Options.DebugPrint = text => _host.Log(Id, "print", text);
        script.Globals["__host"] = DynValue.NewCallback(HostCall);
        script.Globals["__json_encode"] = DynValue.NewCallback((_, a) => DynValue.NewString(ToJson(a.Count > 0 ? a[0] : DynValue.Nil)?.ToJsonString() ?? "null"));
        script.Globals["__json_decode"] = DynValue.NewCallback((_, a) =>
        {
            try { return FromJson(script, JsonNode.Parse(a.AsType(0, "decode", DataType.String).String)); }
            catch (JsonException ex) { throw new ScriptRuntimeException($"Not JSON: {ex.Message}"); }
        });
        var plugin = new Table(script);
        plugin["id"] = Manifest.Id;
        plugin["name"] = Manifest.Name;
        plugin["version"] = Manifest.Version;
        script.Globals["__plugin"] = plugin;
        _script = script;

        try
        {
            var tables = Run(script.LoadString(Prelude, null, "amp"), HandlerLimit);
            _handlers = tables.Tuple[0].Table;
            _commands = tables.Tuple[1].Table;
            _timers = tables.Tuple[2].Table;
            Run(script.LoadString(File.ReadAllText(Manifest.MainPath), null, Path.GetFileName(Manifest.MainPath)), HandlerLimit);
            UpdateCommands();
        }
        catch (InterpreterException ex)
        {
            throw new PluginException(Describe(ex));
        }
        catch (TimeoutException)
        {
            throw new PluginException($"Its script ran for over {HandlerLimit.TotalSeconds:0} seconds while starting.");
        }
    }

    public override void Deliver(string name, JsonObject payload) => Post(() =>
    {
        if (_script is null || _handlers?.Get(name) is not { Type: DataType.Table } list) return;
        var arg = FromJson(_script, payload);
        foreach (var fn in list.Table.Values.Where(v => v.Type == DataType.Function).ToList())
            if (!Guard(() => Run(fn, HandlerLimit, arg), $"its {name} handler")) return;
    });

    public override void Fire(string timerId) => Post(() =>
    {
        if (_timers?.Get(timerId) is not { Type: DataType.Table } entry) return;
        if (entry.Table.Get("once").CastToBool()) _timers.Set(timerId, DynValue.Nil);
        var fn = entry.Table.Get("fn");
        if (fn.Type == DataType.Function) Guard(() => Run(fn, HandlerLimit), "a timer");
    });

    public override Task<JsonNode?> RunCommandAsync(string name, IReadOnlyList<string> args)
    {
        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = Post(() =>
        {
            try
            {
                if (_script is null || _commands?.Get(name) is not { Type: DataType.Table } entry) throw new PluginException($"No command “{name}”.");
                var list = new Table(_script);
                foreach (var a in args) list.Append(DynValue.NewString(a));
                var result = Run(entry.Table.Get("fn"), CommandLimit, DynValue.NewTable(list));
                done.SetResult(ToJson(result.Type == DataType.Tuple ? result.Tuple.FirstOrDefault() ?? DynValue.Nil : result));
            }
            catch (InterpreterException ex)
            {
                _host.Log(Id, "error", $"command {name}: {Describe(ex)}");
                done.SetException(new PluginException(Describe(ex)));
            }
            catch (TimeoutException)
            {
                StopForGood($"Its {name} command ran for over {CommandLimit.TotalSeconds:0} seconds, so it was stopped.");
                done.SetException(new PluginException(Stopped!));
            }
            catch (PluginException ex) { done.SetException(ex); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Whatever went wrong, the caller (the CLI, waiting on a socket) must get an answer.
                _host.Log(Id, "error", $"command {name}: {ex.Message}");
                done.TrySetException(new PluginException(ex.Message));
            }
            finally { UpdateCommands(); }
        }, alwaysQueue: true);
        if (!posted) done.TrySetException(new PluginException(Stopped ?? "It's too busy to answer."));
        return done.Task;
    }

    // ---- Running Lua --------------------------------------------------------------------------

    /// <summary>Runs a function, interrupting it every 1000 instructions to check the time.</summary>
    private DynValue Run(DynValue fn, TimeSpan limit, params DynValue[] args)
    {
        _hostTime = TimeSpan.Zero;
        var co = _script!.CreateCoroutine(fn).Coroutine;
        co.AutoYieldCounter = 1000;
        var clock = Stopwatch.StartNew();
        var result = co.Resume(args);
        while (co.State == CoroutineState.ForceSuspended)
        {
            if (clock.Elapsed - _hostTime > limit) throw new TimeoutException();
            result = co.Resume();
        }
        return result;
    }

    /// <summary>Runs a handler; an error is logged, running too long stops the plugin. False once stopped.</summary>
    private bool Guard(Action run, string what)
    {
        try
        {
            run();
            UpdateCommands();
            return true;
        }
        catch (InterpreterException ex)
        {
            _host.Log(Id, "error", $"{what}: {Describe(ex)}");
            return true;
        }
        catch (TimeoutException)
        {
            StopForGood($"{char.ToUpperInvariant(what[0])}{what[1..]} ran for over {HandlerLimit.TotalSeconds:0} seconds, so it was stopped.");
            return false;
        }
    }

    private void StopForGood(string why)
    {
        Stopped = why;
        _host.ReportStopped(this, why);
    }

    private void UpdateCommands() =>
        _commandNames = _commands?.Keys.Where(k => k.Type == DataType.String).Select(k => k.String).Order(StringComparer.Ordinal).ToArray() ?? [];

    private static string Describe(InterpreterException ex) => ex.DecoratedMessage ?? ex.Message;

    private DynValue HostCall(ScriptExecutionContext context, CallbackArguments args)
    {
        var method = args.AsType(0, "host", DataType.String).String;
        var parameters = args.Count > 1 && args[1].Type == DataType.Table ? ToJson(args[1]) as JsonObject ?? [] : [];
        var clock = Stopwatch.StartNew();
        try
        {
            return FromJson(context.GetScript(), _host.Call(this, method, parameters));
        }
        catch (PluginException ex)
        {
            throw new ScriptRuntimeException(ex.Message);
        }
        catch (Exception ex) when (ex is not (InterpreterException or OutOfMemoryException))
        {
            // A host-side bug becomes a Lua error the plugin can pcall, not an escape from the handler.
            throw new ScriptRuntimeException($"{method} failed: {ex.Message}");
        }
        finally
        {
            _hostTime += clock.Elapsed; // waiting on the network or the player isn't the plugin's fault
        }
    }

    // ---- The worker thread ----------------------------------------------------------------------

    private bool Post(Action work, bool alwaysQueue = false)
    {
        if (Stopped is not null || _work.IsAddingCompleted) return false;
        try
        {
            // An event is dropped when the plugin is far behind; a command waits a moment for room.
            if (_work.TryAdd(work, alwaysQueue ? 1000 : 0)) return true;
        }
        catch (InvalidOperationException) { return false; }
        if (!_warnedFull)
        {
            _warnedFull = true;
            _host.Log(Id, "warn", $"over {QueueLength} events waiting; newer ones are dropped until it catches up");
        }
        return false;
    }

    private void Work()
    {
        foreach (var work in _work.GetConsumingEnumerable())
        {
            if (Stopped is not null) continue;
            try { work(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _host.Log(Id, "error", ex.Message); }
            _warnedFull = false;
        }
    }

    public override void Dispose()
    {
        _work.CompleteAdding(); // what's queued (app.quit) still runs, briefly
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(1.5));
    }

    // ---- JSON and Lua -------------------------------------------------------------------------

    internal static DynValue FromJson(Script script, JsonNode? node)
    {
        switch (node)
        {
            case null:
                return DynValue.Nil;
            case JsonObject obj:
                var table = new Table(script);
                foreach (var (key, value) in obj) table[key] = FromJson(script, value);
                return DynValue.NewTable(table);
            case JsonArray array:
                var list = new Table(script);
                foreach (var item in array) list.Append(FromJson(script, item));
                return DynValue.NewTable(list);
            default:
                return node.GetValueKind() switch
                {
                    JsonValueKind.String => DynValue.NewString(node.GetValue<string>()),
                    JsonValueKind.Number => DynValue.NewNumber(double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture)),
                    JsonValueKind.True => DynValue.True,
                    JsonValueKind.False => DynValue.False,
                    _ => DynValue.Nil,
                };
        }
    }

    /// <summary>A Lua value as JSON: a table with keys 1..n is an array, any other table an object.</summary>
    internal static JsonNode? ToJson(DynValue value, int depth = 0)
    {
        if (depth > 64) throw new ScriptRuntimeException("That table is nested too deeply (or contains itself) to be JSON.");
        switch (value.Type)
        {
            case DataType.Nil or DataType.Void:
                return null;
            case DataType.Boolean:
                return value.Boolean;
            case DataType.Number:
                var n = value.Number;
                if (!double.IsFinite(n)) throw new ScriptRuntimeException("JSON has no infinity or NaN.");
                return n == Math.Floor(n) && Math.Abs(n) < 9e15 ? JsonValue.Create((long)n) : JsonValue.Create(n);
            case DataType.String:
                return value.String;
            case DataType.Tuple:
                return value.Tuple.Length > 0 ? ToJson(value.Tuple[0], depth) : null;
            case DataType.Table:
                var table = value.Table;
                var count = table.Pairs.Count();
                var length = table.Length;
                if (count > 0 && length == count)
                {
                    var array = new JsonArray();
                    for (var i = 1; i <= length; i++) array.Add(ToJson(table.Get(i), depth + 1));
                    return array;
                }
                var obj = new JsonObject();
                foreach (var pair in table.Pairs)
                {
                    var key = pair.Key.Type switch
                    {
                        DataType.String => pair.Key.String,
                        DataType.Number => pair.Key.Number.ToString(CultureInfo.InvariantCulture),
                        DataType.Boolean => pair.Key.Boolean ? "true" : "false",
                        _ => throw new ScriptRuntimeException($"A {pair.Key.Type.ToLuaTypeString()} can't be a JSON key."),
                    };
                    obj[key] = ToJson(pair.Value, depth + 1);
                }
                return obj;
            default:
                throw new ScriptRuntimeException($"A {value.Type.ToLuaTypeString()} can't be turned into JSON.");
        }
    }

    /// <summary>The <c>amp</c> table, written in Lua over <c>__host</c>; returns the tables the player dispatches from.</summary>
    private const string Prelude = """
        local host, encode, decode, info = __host, __json_encode, __json_decode, __plugin
        __host, __json_encode, __json_decode, __plugin = nil, nil, nil, nil
        local handlers, commands, timers, serial = {}, {}, {}, 0

        amp = { id = info.id, name = info.name, version = info.version }

        function amp.call(method, args) return host(method, args or {}) end
        function amp.on(event, fn)
          assert(type(event) == "string" and type(fn) == "function", "amp.on(event, function)")
          handlers[event] = handlers[event] or {}
          table.insert(handlers[event], fn)
        end
        function amp.command(name, fn, description)
          assert(type(name) == "string" and type(fn) == "function", "amp.command(name, function)")
          commands[name] = { fn = fn, description = description }
        end

        function amp.player() return host("player.get", {}) end
        function amp.track() return host("track.get", {}) end
        function amp.playlist() return host("queue.get", {}) end
        function amp.control(command, ...)
          local args = {}
          for i, v in ipairs({ ... }) do args[i] = tostring(v) end
          return host("control", { command = command, args = args })
        end
        for _, name in ipairs({ "play", "pause", "toggle", "stop", "next", "prev", "volume", "seek", "speed", "eq" }) do
          amp[name] = function(...) return amp.control(name, ...) end
        end
        function amp.add(...) return amp.control("queue", ...) end

        function amp.message(text, seconds) host("ui.message", { text = tostring(text), seconds = seconds }) end
        function amp.notify(title, body) host("notify", { title = title and tostring(title) or nil, body = body and tostring(body) or "" }) end
        local function line(...)
          local parts = {}
          for i = 1, select("#", ...) do parts[#parts + 1] = tostring((select(i, ...))) end
          return table.concat(parts, " ")
        end
        function amp.log(...) host("log", { level = "info", message = line(...) }) end
        function amp.warn(...) host("log", { level = "warn", message = line(...) }) end
        function amp.error(...) host("log", { level = "error", message = line(...) }) end

        amp.config = host("config", {})
        function amp.time() return host("time", {}) end
        amp.store = {
          get = function(key) return host("store.get", { key = key }) end,
          set = function(key, value) host("store.set", { key = key, value = value }) end,
          delete = function(key) host("store.delete", { key = key }) end,
        }
        amp.json = { encode = encode, decode = decode }
        amp.http = {
          request = function(options) return host("http.request", options) end,
          get = function(url, headers) return host("http.request", { method = "GET", url = url, headers = headers }) end,
          post = function(url, body, headers)
            if type(body) == "table" then
              body = encode(body)
              headers = headers or {}
              headers["Content-Type"] = headers["Content-Type"] or "application/json"
            end
            return host("http.request", { method = "POST", url = url, body = body, headers = headers })
          end,
        }
        function amp.md5(data) return host("crypto.md5", { data = data }) end
        function amp.sha256(data) return host("crypto.sha256", { data = data }) end
        function amp.hmac_sha256(key, data) return host("crypto.hmac_sha256", { key = key, data = data }) end

        local function timer(kind, seconds, fn, once)
          assert(type(seconds) == "number" and type(fn) == "function", "amp." .. kind .. "(seconds, function)")
          serial = serial + 1
          local id = "t" .. serial
          timers[id] = { fn = fn, once = once }
          host("timer." .. kind, { id = id, seconds = seconds })
          return id
        end
        function amp.after(seconds, fn) return timer("after", seconds, fn, true) end
        function amp.every(seconds, fn) return timer("every", seconds, fn, false) end
        function amp.cancel(id)
          timers[id] = nil
          host("timer.cancel", { id = id })
        end

        return handlers, commands, timers
        """;
}
