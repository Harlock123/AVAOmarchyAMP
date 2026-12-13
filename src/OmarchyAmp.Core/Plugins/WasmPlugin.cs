using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wacs.Core;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Text;
using Wacs.Core.Types;
using WasmModule = Wacs.Core.Module;

namespace OmarchyAmp.Core.Plugins;

/// <summary>
/// A WebAssembly plugin in cliamp's ABI 1, run by WACS (a WebAssembly interpreter in managed
/// code) on a thread of its own. The module exports <c>memory</c>, <c>cliamp_alloc(i32) -> i32</c>
/// and <c>cliamp_handle(i32) -> i64</c> (and usually <c>_initialize</c>), and imports
/// <c>cliamp.call</c> and <c>cliamp.read</c> for host calls; every message is JSON,
/// <c>{"method", "params"}</c> one way and <c>{"result"}</c> or <c>{"error"}</c> the other.
/// It gets WASI preview 1 with no files, directories, environment or arguments: clocks,
/// random numbers and sleeping work, and what it prints goes to its log.
/// <para>
/// Each call has a budget of instructions (WebAssembly can't be interrupted from outside here,
/// so the budget is the time limit; waiting in host calls costs nothing). Running out stops
/// the plugin until it's reloaded. A crash (a trap) discards the instance, and the next event
/// starts a fresh one, as cliamp does; five crashes in a row stop it.
/// </para>
/// </summary>
public sealed class WasmPlugin : PluginRuntime
{
    /// <summary>Instructions per event or timer: about 5 seconds' work on a typical computer.</summary>
    public static long HandlerGas { get; set; } = 1_000_000_000;
    /// <summary>Instructions per command (about 30 seconds).</summary>
    public static long CommandGas { get; set; } = 6_000_000_000;
    /// <summary>Instructions to start (a Go or Rust runtime sets itself up in <c>_initialize</c>).</summary>
    public static long StartGas { get; set; } = 2_000_000_000;

    /// <summary>cliamp's limits: 64 MiB of memory, 8 MiB messages.</summary>
    public const int MaxPages = 1024;
    public const int MaxMessage = 8 << 20;
    private const int QueueLength = 256;
    private const int MaxCrashes = 5;

    private readonly PluginHost _host;
    private readonly BlockingCollection<Action> _work = new(QueueLength);
    private readonly Thread _thread;
    private byte[]? _binary;
    private string? _text;
    private Instance? _instance;
    private int _crashes;
    private bool _warnedFull;

    public WasmPlugin(PluginManifest manifest, PluginHost host) : base(manifest)
    {
        _host = host;
        _thread = new Thread(Work, 16 << 20) { IsBackground = true, Name = $"plugin {manifest.Id}" };
        _thread.Start();
    }

    public override IReadOnlyList<string> Commands => Manifest.DeclaredCommands;

    public override void Start()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                if (Manifest.MainPath.EndsWith(".wat", StringComparison.OrdinalIgnoreCase)) _text = File.ReadAllText(Manifest.MainPath);
                else _binary = File.ReadAllBytes(Manifest.MainPath);
                _instance = Instantiate();
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        try
        {
            if (!done.Task.Wait(TimeSpan.FromSeconds(120))) throw new PluginException("It took too long to start.");
        }
        catch (AggregateException ex) when (ex.InnerException is { } inner)
        {
            throw inner as PluginException ?? new PluginException(inner.Message);
        }
    }

    // ---- Events, timers and commands ----------------------------------------------------------

    public override void Deliver(string name, JsonObject payload)
    {
        if (Manifest.Events?.Contains(name) == false) return; // only what it subscribed to, as in cliamp
        Post(() => Guard(() => Run(name, CliampAbi.Event(name, payload), HandlerGas), $"its {name} handler"));
    }

    public override void Fire(string timerId) =>
        Post(() => Guard(() => Run("timer", new JsonObject { ["id"] = timerId }, HandlerGas), "a timer"));

    public override Task<JsonNode?> RunCommandAsync(string name, IReadOnlyList<string> args)
    {
        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = Post(() =>
        {
            try
            {
                if (!Manifest.DeclaredCommands.Contains(name)) throw new PluginException($"No command “{name}”.");
                done.SetResult(Run("command." + name, new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()), CommandGas));
            }
            catch (PluginException ex)
            {
                if (Stopped is null) _host.Log(Id, "error", $"command {name}: {ex.Message}");
                done.TrySetException(ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Whatever went wrong, the caller (the CLI, waiting on a socket) must get an answer.
                _host.Log(Id, "error", $"command {name}: {ex.Message}");
                done.TrySetException(new PluginException(ex.Message));
            }
        }, alwaysQueue: true);
        if (!posted) done.TrySetException(new PluginException(Stopped ?? "It's too busy to answer."));
        return done.Task;
    }

    private void Guard(Action run, string what)
    {
        try { run(); }
        catch (PluginException ex)
        {
            if (Stopped is null) _host.Log(Id, "error", $"{what}: {ex.Message}");
        }
    }

    /// <summary>Calls <c>cliamp_handle</c> with one message and returns its result; a plugin's own error comes back as a <see cref="PluginException"/>.</summary>
    private JsonNode? Run(string method, JsonNode parameters, long gas)
    {
        if (Stopped is not null) throw new PluginException(Stopped);
        _instance ??= Instantiate(); // fresh after a crash
        var instance = _instance;
        var message = Encoding.UTF8.GetBytes(new JsonObject { ["method"] = method, ["params"] = parameters }.ToJsonString());
        if (message.Length > MaxMessage) throw new PluginException($"The {method} message is over 8 MB.");
        JsonObject reply;
        try
        {
            var at = instance.Alloc(gas)(message.Length);
            message.CopyTo(instance.Span(at, message.Length));
            var packed = (ulong)instance.Handle(gas)(message.Length);
            var (ptr, length) = ((int)(packed >> 32), (int)(packed & 0xffffffff));
            if (length is < 0 or > MaxMessage) throw new PluginException("It answered with more than 8 MB.");
            reply = JsonNode.Parse(instance.Span(ptr, length)) as JsonObject ?? throw new PluginException("Its answer isn't a JSON object.");
        }
        catch (Exception raw) when (raw is not (PluginException or OutOfMemoryException))
        {
            var ex = Unwrap(raw);
            if (ex is PluginException plugin) throw plugin;
            if (ex is InsufficientGasException)
            {
                var budget = gas == CommandGas ? "Its command" : method == "timer" ? "A timer" : $"Its {method} handler";
                StopForGood($"{budget} ran for too long (over {gas / 1_000_000:N0} million instructions), so it was stopped.");
                throw new PluginException(Stopped!);
            }
            if (ex is JsonException json) throw new PluginException($"Its answer isn't valid JSON: {json.Message}");
            // A trap: the instance can't be trusted now. The next call starts a fresh one.
            _instance = null;
            if (++_crashes >= MaxCrashes)
            {
                StopForGood($"It crashed {MaxCrashes} times in a row, so it was stopped. The last: {Describe(ex)}");
                throw new PluginException(Stopped!);
            }
            throw new PluginException($"It crashed: {Describe(ex)}");
        }
        _crashes = 0;
        if (reply["error"] is { } error) throw new PluginException(error.ToString());
        if (!reply.ContainsKey("result")) throw new PluginException("It returned no result.");
        return reply["result"]?.DeepClone();
    }

    private static Exception Unwrap(Exception ex)
    {
        while (ex is TargetInvocationException or AggregateException && ex.InnerException is { } inner) ex = inner;
        return ex;
    }

    private static string Describe(Exception ex) => ex is WasmExit exit ? $"it exited (code {exit.Code})" : ex.Message;

    private void StopForGood(string why)
    {
        Stopped = why;
        _instance = null;
        _host.ReportStopped(this, why);
    }

    // ---- Loading ------------------------------------------------------------------------------

    private static readonly HashSet<string> AllowedImports = ["cliamp", Wasi.Module];

    private Instance Instantiate()
    {
        WasmModule module;
        try
        {
            module = _text is not null ? TextModuleParser.ParseWat(_text) : BinaryModuleParser.ParseWasm(new MemoryStream(_binary!));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new PluginException($"It isn't a WebAssembly module this player can read: {Unwrap(ex).Message}");
        }

        foreach (var import in module.Imports)
        {
            if (!AllowedImports.Contains(import.ModuleName) || import.Desc is not WasmModule.ImportDesc.FuncDesc)
                throw new PluginException($"It needs {import.ModuleName}.{import.Name}, which this player doesn't provide (only cliamp's calls and WASI preview 1).");
        }
        if (module.StartIndex.Value != uint.MaxValue)
            throw new PluginException("It has a start function. A plugin must be built as a library (a reactor) that exports _initialize.");
        if (module.ImportedMems.Count > 0 || module.Memories.Count == 0) throw new PluginException("It must have its own memory, exported as “memory”.");
        for (var i = 0; i < module.Memories.Count; i++)
        {
            var limits = module.Memories[i].Limits;
            if (limits.Minimum > MaxPages) throw new PluginException("It asks for more than 64 MB of memory to start.");
            var max = Math.Min(limits.Maximum ?? MaxPages, MaxPages);
            module.Memories[i] = new MemoryType(new Limits(limits.AddressType, limits.Minimum, max, limits.Shared));
        }
        var exports = module.Exports.Select(e => e.Name).ToHashSet();
        foreach (var name in new[] { "memory", "cliamp_alloc", "cliamp_handle" })
            if (!exports.Contains(name))
                throw new PluginException(exports.Contains("_start")
                    ? "It's built as a program (with main), not a plugin library: build it as a reactor (Go: -buildmode=c-shared; Rust: crate-type cdylib)."
                    : $"It doesn't export {name}: is it a cliamp plugin?");

        var instance = new Instance(this);
        var runtime = instance.Runtime;
        Wasi.Bind(runtime, instance);
        runtime.BindHostFunction<Func<ExecContext, int, int, int>>(("cliamp", "call"), instance.HostCall);
        runtime.BindHostFunction<Func<ExecContext, int, int, int>>(("cliamp", "read"), instance.HostRead);
        try
        {
            var moduleInstance = runtime.InstantiateModule(module, new RuntimeOptions { SkipStartFunction = true });
            runtime.RegisterModule("plugin", moduleInstance);
            instance.Memory = runtime.GetExportedMemory(("plugin", "memory"));
            instance.AllocAddress = runtime.GetExportedFunction(("plugin", "cliamp_alloc"));
            instance.HandleAddress = runtime.GetExportedFunction(("plugin", "cliamp_handle"));
        }
        catch (Exception ex) when (ex is not (PluginException or OutOfMemoryException))
        {
            throw new PluginException($"It can't be started: {Unwrap(ex).Message}");
        }

        if (runtime.TryGetExportedFunction(("plugin", "_initialize"), out var initialize))
        {
            instance.Starting = true; // cliamp's rule: no host calls while initializing
            try { runtime.CreateInvokerAction(initialize, new InvokerOptions { GasLimit = StartGas })(); }
            catch (Exception raw) when (raw is not OutOfMemoryException)
            {
                var ex = Unwrap(raw);
                throw new PluginException(ex is InsufficientGasException
                    ? $"It ran for too long while starting (over {StartGas / 1_000_000:N0} million instructions)."
                    : $"It crashed while starting: {Describe(ex)}");
            }
            finally { instance.Starting = false; }
        }
        return instance;
    }

    /// <summary>One instance of the module, with the state its host functions need.</summary>
    private sealed class Instance(WasmPlugin plugin)
    {
        public WasmRuntime Runtime { get; } = new();
        public MemoryInstance? Memory { get; set; }
        public FuncAddr AllocAddress { get; set; }
        public FuncAddr HandleAddress { get; set; }
        public bool Starting { get; set; }
        private byte[]? _reply;
        private readonly StringBuilder _stdout = new(), _stderr = new();
        private readonly Dictionary<long, (Func<int, int> Alloc, Func<int, long> Handle)> _invokers = [];

        public WasmPlugin Plugin => plugin;

        public Func<int, int> Alloc(long gas) => Invokers(gas).Alloc;
        public Func<int, long> Handle(long gas) => Invokers(gas).Handle;

        private (Func<int, int> Alloc, Func<int, long> Handle) Invokers(long gas)
        {
            if (!_invokers.TryGetValue(gas, out var pair))
            {
                var options = new InvokerOptions { GasLimit = gas };
                _invokers[gas] = pair = (Runtime.CreateInvokerFunc<int, int>(AllocAddress, options), Runtime.CreateInvokerFunc<int, long>(HandleAddress, options));
            }
            return pair;
        }

        public Span<byte> Span(int at, int length)
        {
            if (at < 0 || length < 0) throw new PluginException("It gave an address outside its memory.");
            try { return Memory!.AsSpan(at, length); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { throw new PluginException("It gave an address outside its memory."); }
        }

        /// <summary><c>cliamp.call(ptr, len) -> len</c>: runs a host call and keeps the reply for <see cref="HostRead"/>; 0 if the request can't be read.</summary>
        public int HostCall(ExecContext context, int at, int length)
        {
            _reply = null;
            if (length is <= 0 or > MaxMessage) return 0;
            string request;
            try { request = Encoding.UTF8.GetString(context.DefaultMemory.AsSpan(at, length)); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { return 0; }

            JsonObject reply;
            var method = "?";
            try
            {
                var json = JsonNode.Parse(request) as JsonObject ?? throw new PluginException("A host call must be a JSON object.");
                method = json["method"]?.ToString() ?? throw new PluginException("A host call needs a “method”.");
                if (Starting) throw new PluginException("The host isn't available while the plugin is initializing.");
                var parameters = json["params"] as JsonObject ?? [];
                reply = new JsonObject { ["result"] = CliampAbi.Call(plugin._host, plugin, method, (JsonObject)parameters.DeepClone()) };
            }
            catch (Exception ex) when (ex is PluginException or JsonException or InvalidOperationException or FormatException)
            {
                reply = new JsonObject { ["error"] = ex.Message };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A host-side bug becomes an error the plugin can handle, never a crash of the plugin.
                plugin._host.Log(plugin.Id, "error", $"{method} failed: {ex.Message}");
                reply = new JsonObject { ["error"] = $"{method} failed: {ex.Message}" };
            }
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            if (bytes.Length > MaxMessage) bytes = """{"error":"host response too large"}"""u8.ToArray();
            _reply = bytes;
            return bytes.Length;
        }

        /// <summary><c>cliamp.read(ptr, len) -> len</c>: copies the last reply, once; 0 if the length is wrong.</summary>
        public int HostRead(ExecContext context, int at, int length)
        {
            if (_reply is null || length != _reply.Length) return 0;
            try { _reply.CopyTo(context.DefaultMemory.AsSpan(at, length)); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { return 0; }
            _reply = null;
            return length;
        }

        /// <summary>What it prints (stdout and stderr) goes to its log, a line at a time.</summary>
        public void Print(int fd, string text)
        {
            var buffer = fd == 1 ? _stdout : _stderr;
            buffer.Append(text);
            int newline;
            while ((newline = buffer.ToString().IndexOf('\n')) >= 0 || buffer.Length > 4096)
            {
                var cut = newline >= 0 ? newline : 4096;
                var line = buffer.ToString(0, cut).TrimEnd('\r');
                buffer.Remove(0, Math.Min(buffer.Length, cut + (newline >= 0 ? 1 : 0)));
                if (line.Length > 0) plugin._host.Log(plugin.Id, fd == 1 ? "print" : "warn", line);
            }
        }
    }

    /// <summary>proc_exit: the module ended itself; its instance is finished.</summary>
    private sealed class WasmExit(int code) : Exception($"exit {code}")
    {
        public int Code { get; } = code;
    }

    // ---- WASI preview 1, deny by default ------------------------------------------------------

    /// <summary>
    /// Every WASI preview 1 function, so any module links. There are no files, directories,
    /// sockets, arguments or environment (and no preopened directories, so paths can't be
    /// opened); stdin is empty; stdout and stderr go to the log; clocks, random numbers,
    /// poll_oneoff's clock waits (at most 10 seconds) and sched_yield work.
    /// </summary>
    private static class Wasi
    {
        public const string Module = "wasi_snapshot_preview1";
        private const int Success = 0, Badf = 8, Fault = 21, Inval = 28, Nosys = 52, Spipe = 70, Notcapable = 76;

        private static Span<byte> M(ExecContext c, int at, int length)
        {
            if (at < 0 || length < 0) throw new ArgumentOutOfRangeException(nameof(at));
            return c.DefaultMemory.AsSpan(at, length);
        }

        private static int Safe(Func<int> body)
        {
            try { return body(); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { return Fault; }
        }

        private static bool Std(int fd) => fd is >= 0 and <= 2;

        private static long Now(int clock) => clock == 0
            ? (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100
            : (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency));

        public static void Bind(WasmRuntime r, Instance instance)
        {
            void F<T>(string name, T body) where T : Delegate => r.BindHostFunction((Module, name), body);

            static int Zeros(ExecContext c, int a, int b) => Safe(() =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(M(c, a, 4), 0);
                BinaryPrimitives.WriteInt32LittleEndian(M(c, b, 4), 0);
                return Success;
            });
            F<Func<ExecContext, int, int, int>>("args_sizes_get", Zeros);
            F<Func<ExecContext, int, int, int>>("environ_sizes_get", Zeros);
            F<Func<ExecContext, int, int, int>>("args_get", (_, _, _) => Success);
            F<Func<ExecContext, int, int, int>>("environ_get", (_, _, _) => Success);

            F<Func<ExecContext, int, int, int>>("clock_res_get", (c, id, at) => Safe(() =>
            {
                if (id is < 0 or > 3) return Inval;
                BinaryPrimitives.WriteInt64LittleEndian(M(c, at, 8), 1000);
                return Success;
            }));
            F<Func<ExecContext, int, long, int, int>>("clock_time_get", (c, id, _, at) => Safe(() =>
            {
                if (id is < 0 or > 3) return Inval;
                BinaryPrimitives.WriteInt64LittleEndian(M(c, at, 8), Now(id));
                return Success;
            }));

            F<Func<ExecContext, int, int, int, int, int>>("fd_write", (c, fd, iovs, count, written) => Safe(() =>
            {
                if (fd is not (1 or 2)) return Badf;
                var total = 0;
                var text = new StringBuilder();
                for (var i = 0; i < count; i++)
                {
                    var at = BinaryPrimitives.ReadInt32LittleEndian(M(c, iovs + i * 8, 4));
                    var length = BinaryPrimitives.ReadInt32LittleEndian(M(c, iovs + i * 8 + 4, 4));
                    text.Append(Encoding.UTF8.GetString(M(c, at, length)));
                    total += length;
                }
                instance.Print(fd, text.ToString());
                BinaryPrimitives.WriteInt32LittleEndian(M(c, written, 4), total);
                return Success;
            }));
            F<Func<ExecContext, int, int, int, int, int>>("fd_read", (c, fd, _, _, read) => Safe(() =>
            {
                if (fd != 0) return Badf;
                BinaryPrimitives.WriteInt32LittleEndian(M(c, read, 4), 0); // stdin is empty
                return Success;
            }));
            F<Func<ExecContext, int, int, int>>("fd_fdstat_get", (c, fd, at) => Safe(() =>
            {
                if (!Std(fd)) return Badf;
                var stat = M(c, at, 24);
                stat.Clear();
                stat[0] = 2; // character device
                BinaryPrimitives.WriteInt64LittleEndian(stat[8..], 0x40 | 0x2); // fd_write, fd_read rights... enough for a terminal-less runtime
                return Success;
            }));
            F<Func<ExecContext, int, int, int>>("fd_filestat_get", (c, fd, at) => Safe(() =>
            {
                if (!Std(fd)) return Badf;
                var stat = M(c, at, 64);
                stat.Clear();
                stat[16] = 2;
                return Success;
            }));
            F<Func<ExecContext, int, int, int>>("fd_fdstat_set_flags", (_, fd, _) => Std(fd) ? Success : Badf);
            F<Func<ExecContext, int, long, long, int>>("fd_fdstat_set_rights", (_, fd, _, _) => Std(fd) ? Success : Badf);
            F<Func<ExecContext, int, int>>("fd_close", (_, fd) => Std(fd) ? Success : Badf);
            F<Func<ExecContext, int, int>>("fd_sync", (_, fd) => Std(fd) ? Success : Badf);
            F<Func<ExecContext, int, int>>("fd_datasync", (_, fd) => Std(fd) ? Success : Badf);
            F<Func<ExecContext, int, long, int, int, int>>("fd_seek", (_, fd, _, _, _) => Std(fd) ? Spipe : Badf);
            F<Func<ExecContext, int, int, int>>("fd_tell", (_, fd, _) => Std(fd) ? Spipe : Badf);
            // No preopened directories: a runtime looking for them finds none, so no path can be opened.
            F<Func<ExecContext, int, int, int>>("fd_prestat_get", (_, _, _) => Badf);
            F<Func<ExecContext, int, int, int, int>>("fd_prestat_dir_name", (_, _, _, _) => Badf);
            F<Func<ExecContext, int, long, long, int, int>>("fd_advise", (_, _, _, _, _) => Badf);
            F<Func<ExecContext, int, long, long, int>>("fd_allocate", (_, _, _, _) => Badf);
            F<Func<ExecContext, int, long, int>>("fd_filestat_set_size", (_, _, _) => Badf);
            F<Func<ExecContext, int, long, long, int, int>>("fd_filestat_set_times", (_, _, _, _, _) => Badf);
            F<Func<ExecContext, int, int, int, long, int, int>>("fd_pread", (_, _, _, _, _, _) => Badf);
            F<Func<ExecContext, int, int, int, long, int, int>>("fd_pwrite", (_, _, _, _, _, _) => Badf);
            F<Func<ExecContext, int, int, int, long, int, int>>("fd_readdir", (_, _, _, _, _, _) => Badf);
            F<Func<ExecContext, int, int, int>>("fd_renumber", (_, _, _) => Badf);
            F<Func<ExecContext, int, int, int, int>>("path_create_directory", (_, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, int>>("path_filestat_get", (_, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, long, long, int, int>>("path_filestat_set_times", (_, _, _, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, int, int, int>>("path_link", (_, _, _, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, long, long, int, int, int>>("path_open", (_, _, _, _, _, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, int, int>>("path_readlink", (_, _, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int>>("path_remove_directory", (_, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, int, int>>("path_rename", (_, _, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int, int, int>>("path_symlink", (_, _, _, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int>>("path_unlink_file", (_, _, _, _) => Notcapable);
            F<Func<ExecContext, int, int, int, int>>("sock_accept", (_, _, _, _) => Nosys);
            F<Func<ExecContext, int, int, int, int, int, int, int>>("sock_recv", (_, _, _, _, _, _, _) => Nosys);
            F<Func<ExecContext, int, int, int, int, int, int>>("sock_send", (_, _, _, _, _, _) => Nosys);
            F<Func<ExecContext, int, int, int>>("sock_shutdown", (_, _, _) => Nosys);

            F<Func<ExecContext, int, int, int>>("random_get", (c, at, length) => Safe(() =>
            {
                RandomNumberGenerator.Fill(M(c, at, length));
                return Success;
            }));
            F<Func<ExecContext, int>>("sched_yield", _ => Success);
            F<Func<ExecContext, int, int>>("proc_raise", (_, _) => Nosys);
            F<Action<ExecContext, int>>("proc_exit", (_, code) => throw new WasmExit(code));
            F<Func<ExecContext, int, int, int, int, int>>("poll_oneoff", PollOneoff);
        }

        /// <summary>Clock subscriptions wait (at most 10 seconds); file ones fail at once, as there are no files.</summary>
        private static int PollOneoff(ExecContext c, int input, int output, int count, int eventsAt) => Safe(() =>
        {
            if (count <= 0) return Inval;
            var waits = new long?[count];
            var anyFile = false;
            for (var i = 0; i < count; i++)
            {
                var sub = M(c, input + i * 48, 48);
                if (sub[8] == 0)
                {
                    var clock = BinaryPrimitives.ReadInt32LittleEndian(sub[16..]);
                    var timeout = BinaryPrimitives.ReadInt64LittleEndian(sub[24..]);
                    var absolute = (BinaryPrimitives.ReadUInt16LittleEndian(sub[40..]) & 1) != 0;
                    waits[i] = Math.Max(0, absolute ? timeout - Now(clock is >= 0 and <= 3 ? clock : 1) : timeout);
                }
                else anyFile = true;
            }
            var shortest = waits.Where(w => w is not null).Select(w => w!.Value).DefaultIfEmpty(long.MaxValue).Min();
            if (!anyFile && shortest != long.MaxValue) Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(shortest / 1_000_000.0, 10_000)));

            var written = 0;
            for (var i = 0; i < count; i++)
            {
                var sub = M(c, input + i * 48, 48);
                var due = waits[i] is { } w && w <= shortest;
                var file = waits[i] is null;
                if (!due && !file) continue;
                var ev = M(c, output + written * 32, 32);
                ev.Clear();
                sub[..8].CopyTo(ev); // userdata
                BinaryPrimitives.WriteUInt16LittleEndian(ev[8..], (ushort)(file ? Badf : Success));
                ev[10] = sub[8];
                written++;
            }
            BinaryPrimitives.WriteInt32LittleEndian(M(c, eventsAt, 4), written);
            return Success;
        });
    }

    // ---- The worker thread --------------------------------------------------------------------

    private bool Post(Action work, bool alwaysQueue = false)
    {
        if (Stopped is not null || _work.IsAddingCompleted) return false;
        try
        {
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
        _instance = null;
    }

    public override void Dispose()
    {
        _work.CompleteAdding(); // what's queued (app.quit) still runs, briefly
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(1.5));
    }
}
