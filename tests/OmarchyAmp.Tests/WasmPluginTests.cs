using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core.Plugins;
using Wacs.Core.Bin;
using Wacs.Core.Text;

namespace OmarchyAmp.Tests;

/// <summary>
/// Builds WebAssembly plugins for the tests: WAT text to a binary module (WACS writes it), with
/// the manifest in a custom section named "cliamp", as cliamp's build tool does.
/// </summary>
internal static class WasmBuild
{
    public static byte[] Binary(string wat, string? manifest = null)
    {
        var stream = new MemoryStream();
        BinaryModuleWriter.WriteTo(stream, TextModuleParser.ParseWat(wat));
        if (manifest is not null) AppendCustomSection(stream, "cliamp", Encoding.UTF8.GetBytes(manifest));
        return stream.ToArray();
    }

    public static void AppendCustomSection(Stream stream, string name, byte[] payload)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var body = new MemoryStream();
        Leb(body, (uint)nameBytes.Length);
        body.Write(nameBytes);
        body.Write(payload);
        stream.WriteByte(0);
        Leb(stream, (uint)body.Length);
        body.WriteTo(stream);
    }

    private static void Leb(Stream s, uint value)
    {
        do
        {
            var b = (byte)(value & 0x7f);
            value >>= 7;
            if (value != 0) b |= 0x80;
            s.WriteByte(b);
        } while (value != 0);
    }

    /// <summary>
    /// The test guest. Events: each one's params are saved in the store under the event's name.
    /// queue.change is a proxy: its params are sent as a host call, and the reply saved as "reply".
    /// Commands: echo (its args), get KEY (a stored value), spin, trap, fail, print, exit, grow,
    /// sleep, initreply (the reply to the host call it tried while initializing).
    /// </summary>
    public static string Guest()
    {
        var data = new StringBuilder();
        var offsets = new Dictionary<string, (int At, int Length)>();
        var next = 256;
        string S(string name)
        {
            var (at, length) = offsets[name];
            return $"(i32.const {at}) (i32.const {length})";
        }
        void Text(string name, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            offsets[name] = (next, bytes.Length);
            data.Append($"  (data (i32.const {next}) \"{string.Concat(bytes.Select(b => $"\\{b:x2}"))}\")\n");
            next += bytes.Length + 16;
        }
        Text("queue.change", "queue.change");
        Text("command.", "command.");
        foreach (var c in new[] { "echo", "get", "spin", "trap", "fail", "print", "exit", "grow", "sleep", "initreply" }) Text(c, "command." + c);
        Text("result(", "{\"result\":");
        Text(")", "}");
        Text("true", "{\"result\":true}");
        Text("false", "{\"result\":false}");
        Text("no luck", "{\"error\":\"no luck\"}");
        Text("unknown", "{\"error\":\"unknown command\"}");
        Text("set(", "{\"method\":\"store.set\",\"params\":{\"key\":\"");
        Text("value", "\",\"value\":");
        Text("))", "}}");
        Text("get(", "{\"method\":\"store.get\",\"params\":{\"key\":\"");
        Text("\"))", "\"}}");
        Text("reply", "reply");
        Text("init", "{\"method\":\"log\",\"params\":{\"message\":\"starting\"}}");
        Text("hello", "hello from wasm\n");

        const int Input = 65536, Out = 1 << 20, Save = 3 << 19, Reply = 1 << 21, InitSave = 5 << 19, Iov = 4096, Sub = 4160, Evt = 4224, Nev = 4288;
        return $$"""
            (module
              (import "cliamp" "call" (func $call (param i32 i32) (result i32)))
              (import "cliamp" "read" (func $read (param i32 i32) (result i32)))
              (import "wasi_snapshot_preview1" "fd_write" (func $fd_write (param i32 i32 i32 i32) (result i32)))
              (import "wasi_snapshot_preview1" "proc_exit" (func $proc_exit (param i32)))
              (import "wasi_snapshot_preview1" "poll_oneoff" (func $poll (param i32 i32 i32 i32) (result i32)))
              (memory (export "memory") 48)
            {{data}}
              (global $initlen (mut i32) (i32.const 0))
              (func $same (param $a i32) (param $al i32) (param $b i32) (param $bl i32) (result i32) (local $i i32)
                (if (i32.ne (local.get $al) (local.get $bl)) (then (return (i32.const 0))))
                (block $d (loop $l
                  (br_if $d (i32.ge_u (local.get $i) (local.get $al)))
                  (if (i32.ne (i32.load8_u (i32.add (local.get $a) (local.get $i))) (i32.load8_u (i32.add (local.get $b) (local.get $i))))
                    (then (return (i32.const 0))))
                  (local.set $i (i32.add (local.get $i) (i32.const 1))) (br $l)))
                (i32.const 1))
              (func $put (param $dst i32) (param $src i32) (param $len i32) (result i32)
                (memory.copy (local.get $dst) (local.get $src) (local.get $len))
                (i32.add (local.get $dst) (local.get $len)))
              (func $host (param $p i32) (param $l i32) (result i32) (local $r i32)
                (local.set $r (call $call (local.get $p) (local.get $l)))
                (drop (call $read (i32.const {{Reply}}) (local.get $r)))
                (local.get $r))
              (func $answer (param $p i32) (param $l i32) (result i64)
                (i64.or (i64.shl (i64.extend_i32_u (local.get $p)) (i64.const 32)) (i64.extend_i32_u (local.get $l))))
              ;; store.set {key, value}, built at Save.
              (func $save (param $k i32) (param $kl i32) (param $v i32) (param $vl i32) (local $o i32)
                (local.set $o (call $put (i32.const {{Save}}) {{S("set(")}}))
                (local.set $o (call $put (local.get $o) (local.get $k) (local.get $kl)))
                (local.set $o (call $put (local.get $o) {{S("value")}}))
                (local.set $o (call $put (local.get $o) (local.get $v) (local.get $vl)))
                (local.set $o (call $put (local.get $o) {{S("))")}}))
                (drop (call $host (i32.const {{Save}}) (i32.sub (local.get $o) (i32.const {{Save}})))))
              (func (export "_initialize")
                (global.set $initlen (call $host {{S("init")}}))
                (memory.copy (i32.const {{InitSave}}) (i32.const {{Reply}}) (global.get $initlen)))
              (func (export "cliamp_alloc") (param i32) (result i32) (i32.const {{Input}}))
              (func (export "cliamp_handle") (param $n i32) (result i64)
                (local $m i32) (local $ml i32) (local $p i32) (local $pl i32) (local $o i32) (local $r i32)
                (local.set $m (i32.const {{Input + 11}}))
                (block $e (loop $l
                  (br_if $e (i32.eq (i32.load8_u (i32.add (local.get $m) (local.get $ml))) (i32.const 34)))
                  (local.set $ml (i32.add (local.get $ml) (i32.const 1))) (br $l)))
                (local.set $p (i32.add (i32.add (local.get $m) (local.get $ml)) (i32.const 11)))
                (local.set $pl (i32.sub (i32.add (i32.const {{Input}}) (i32.sub (local.get $n) (i32.const 1))) (local.get $p)))

                (if (call $same (local.get $m) (local.get $ml) {{S("echo")}}) (then
                  (local.set $o (call $put (i32.const {{Out}}) {{S("result(")}}))
                  (local.set $o (call $put (local.get $o) (local.get $p) (local.get $pl)))
                  (local.set $o (call $put (local.get $o) {{S(")")}}))
                  (return (call $answer (i32.const {{Out}}) (i32.sub (local.get $o) (i32.const {{Out}}))))))
                (if (call $same (local.get $m) (local.get $ml) {{S("get")}}) (then
                  ;; params is ["KEY"]
                  (local.set $o (call $put (i32.const {{Out}}) {{S("get(")}}))
                  (local.set $o (call $put (local.get $o) (i32.add (local.get $p) (i32.const 2)) (i32.sub (local.get $pl) (i32.const 4))))
                  (local.set $o (call $put (local.get $o) {{S("\"))")}}))
                  (local.set $r (call $host (i32.const {{Out}}) (i32.sub (local.get $o) (i32.const {{Out}}))))
                  (return (call $answer (i32.const {{Reply}}) (local.get $r)))))
                (if (call $same (local.get $m) (local.get $ml) {{S("initreply")}}) (then
                  (return (call $answer (i32.const {{InitSave}}) (global.get $initlen)))))
                (if (call $same (local.get $m) (local.get $ml) {{S("spin")}}) (then (loop $x (br $x)) (unreachable)))
                (if (call $same (local.get $m) (local.get $ml) {{S("trap")}}) (then (unreachable)))
                (if (call $same (local.get $m) (local.get $ml) {{S("fail")}}) (then (return (call $answer {{S("no luck")}}))))
                (if (call $same (local.get $m) (local.get $ml) {{S("print")}}) (then
                  (i32.store (i32.const {{Iov}}) (i32.const {{offsets["hello"].At}}))
                  (i32.store (i32.const {{Iov + 4}}) (i32.const {{offsets["hello"].Length}}))
                  (drop (call $fd_write (i32.const 1) (i32.const {{Iov}}) (i32.const 1) (i32.const {{Iov + 8}})))
                  (return (call $answer {{S("true")}}))))
                (if (call $same (local.get $m) (local.get $ml) {{S("exit")}}) (then (call $proc_exit (i32.const 3)) (unreachable)))
                (if (call $same (local.get $m) (local.get $ml) {{S("grow")}}) (then
                  (if (i32.eq (memory.grow (i32.const 2000)) (i32.const -1)) (then (return (call $answer {{S("true")}}))))
                  (return (call $answer {{S("false")}}))))
                (if (call $same (local.get $m) (local.get $ml) {{S("sleep")}}) (then
                  ;; one subscription: clock 1 (monotonic), 50 ms from now
                  (i64.store (i32.const {{Sub}}) (i64.const 7))
                  (i32.store8 (i32.const {{Sub + 8}}) (i32.const 0))
                  (i32.store (i32.const {{Sub + 16}}) (i32.const 1))
                  (i64.store (i32.const {{Sub + 24}}) (i64.const 50000000))
                  (i64.store (i32.const {{Sub + 32}}) (i64.const 0))
                  (i32.store16 (i32.const {{Sub + 40}}) (i32.const 0))
                  (drop (call $poll (i32.const {{Sub}}) (i32.const {{Evt}}) (i32.const 1) (i32.const {{Nev}})))
                  (if (i64.eq (i64.load (i32.const {{Evt}})) (i64.const 7)) (then (return (call $answer {{S("true")}}))))
                  (return (call $answer {{S("false")}}))))
                (if (i32.ge_u (local.get $ml) (i32.const 8)) (then
                  (if (call $same (local.get $m) (i32.const 8) {{S("command.")}}) (then (return (call $answer {{S("unknown")}}))))))
                (if (call $same (local.get $m) (local.get $ml) {{S("queue.change")}}) (then
                  (local.set $r (call $host (local.get $p) (local.get $pl)))
                  (memory.copy (i32.const {{Out}}) (i32.const {{Reply}}) (local.get $r))
                  (call $save {{S("reply")}} (i32.const {{Out}}) (local.get $r))
                  (return (call $answer {{S("true")}}))))
                ;; any other event: save its params under its name
                (call $save (local.get $m) (local.get $ml) (local.get $p) (local.get $pl))
                (call $answer {{S("true")}}))
            )
            """;
    }

    public const string AllEvents = """["app.start","app.quit","track.change","track.scrobble","playback.state","playback.stop","queue.end","queue.change","player.volume","player.mode","stream.title"]""";
    public const string GuestCommands = """["echo","get","spin","trap","fail","print","exit","grow","sleep","initreply"]""";

    public static string Manifest(string id, string permissions = "[]", string events = AllEvents, string? extra = null) =>
        $$"""{"abi":1,"id":"{{id}}","name":"Guest {{id}}","version":"0.1","permissions":{{permissions}},"events":{{events}},"commands":{{GuestCommands}}{{extra}}}""";
}

public sealed class WasmPluginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amp-wasm-").FullName;
    private readonly List<PluginHost> _hosts = [];
    private string Folder => Path.Combine(_root, "plugins");
    private string Data => Path.Combine(_root, "data");
    private static readonly Lazy<string> GuestWat = new(WasmBuild.Guest);

    public WasmPluginTests() => Directory.CreateDirectory(Folder);

    public void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string WriteWasm(string id, string? manifest = null, string? wat = null)
    {
        var path = Path.Combine(Folder, id + ".wasm");
        File.WriteAllBytes(path, WasmBuild.Binary(wat ?? GuestWat.Value, manifest ?? WasmBuild.Manifest(id)));
        return path;
    }

    private PluginHost Host(FakePluginPlayer player, IEnumerable<PluginSetting>? settings = null, FakeHttp? http = null)
    {
        var host = new PluginHost(Folder, Data, settings ?? [], player, http is null ? null : new HttpClient(http));
        _hosts.Add(host);
        host.LoadAll();
        return host;
    }

    private PluginHost Running(string id, FakePluginPlayer? player = null, string? manifest = null, FakeHttp? http = null)
    {
        WriteWasm(id, manifest);
        var host = Host(player ?? new FakePluginPlayer(), http: http);
        var info = host.Enable(id);
        Assert.True(info.State == PluginState.Running, info.Problem);
        return host;
    }

    private void Until(Func<bool> done, double seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed.TotalSeconds > seconds)
                throw new TimeoutException("Waited too long. Log:\n" + string.Join("\n", _hosts.SelectMany(h => h.RecentLog(null))));
            Thread.Sleep(10);
        }
    }

    private static async Task<JsonNode?> Call(PluginHost host, string id, string command, params string[] args) =>
        await host.RunCommandAsync(id, command, args);

    /// <summary>What the guest saved under <paramref name="key"/> (an event's payload, or "reply").</summary>
    private static async Task<JsonNode?> Saved(PluginHost host, string id, string key) => await Call(host, id, "get", key);

    private JsonNode? WaitSaved(PluginHost host, string id, string key)
    {
        JsonNode? value = null;
        Until(() => (value = Saved(host, id, key).GetAwaiter().GetResult()) is not null);
        return value;
    }

    /// <summary>Sends a host call through the guest (as queue.change's payload) and returns the reply it got.</summary>
    private JsonObject Proxy(PluginHost host, string id, string method, JsonObject? args = null)
    {
        host.Call(host.PluginsRuntime(id), "store.delete", new JsonObject { ["key"] = "reply" });
        host.Raise("queue.change", new JsonObject { ["method"] = method, ["params"] = args ?? [] });
        return (JsonObject)WaitSaved(host, id, "reply")!;
    }

    // ---- Manifests ----------------------------------------------------------------------------

    [Fact]
    public void A_wasm_file_carries_its_manifest()
    {
        var path = WriteWasm("guest", WasmBuild.Manifest("guest", """["http","keymap","ui"]""", """["track.change"]"""));
        var m = PluginManifest.LoadWasmFile(path);
        Assert.Equal(("guest", "Guest guest", "0.1", PluginManifest.Wasm, true), (m.Id, m.Name, m.Version, m.Runtime, m.SingleFile));
        Assert.Equal(["track.change"], m.Events);
        Assert.Equal(["echo", "get", "spin", "trap", "fail", "print", "exit", "grow", "sleep", "initreply"], m.DeclaredCommands);
        Assert.Equal(["http"], m.Offered);
        Assert.Equal(["keymap", "ui"], m.NotOffered);

        string Problem(string id, string manifest) =>
            Assert.Throws<PluginException>(() => PluginManifest.LoadWasmFile(WriteWasm(id, manifest))).Message;
        Assert.Contains("ABI 2", Problem("future", """{"abi":2}"""));
        Assert.Contains("visualizer", Problem("vis", """{"abi":1,"visualizer":true}"""));
        Assert.Contains("provider", Problem("prov", """{"abi":1,"provider":{}}"""));
        Assert.Contains("says its id is", Problem("named", """{"abi":1,"id":"other"}"""));
        Assert.Contains("“track.skip”", Problem("events", """{"abi":1,"events":["track.skip"]}"""));
        Assert.Contains("“teleport”", Problem("perms", """{"abi":1,"permissions":["teleport"]}"""));

        var bare = Path.Combine(Folder, "bare.wasm");
        File.WriteAllBytes(bare, WasmBuild.Binary(GuestWat.Value));
        Assert.Contains("no manifest", Assert.Throws<PluginException>(() => PluginManifest.LoadWasmFile(bare)).Message);
        var junk = Path.Combine(Folder, "junk.wasm");
        File.WriteAllText(junk, "not wasm at all");
        Assert.Contains("isn't a WebAssembly module", Assert.Throws<PluginException>(() => PluginManifest.LoadWasmFile(junk)).Message);
    }

    [Fact]
    public void Lua_plugins_still_refuse_cliamp_only_permissions()
    {
        var dir = Path.Combine(Folder, "luaish");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), """{"permissions": ["keymap"]}""");
        File.WriteAllText(Path.Combine(dir, "main.lua"), "");
        Assert.Contains("“keymap”", Assert.Throws<PluginException>(() => PluginManifest.Load(dir)).Message);
    }

    [Fact]
    public async Task A_changed_wasm_needs_approving_again()
    {
        var host = Running("guest");
        Assert.Equal("""["a"]""", (await Call(host, "guest", "echo", "a"))!.ToJsonString());
        WriteWasm("guest", WasmBuild.Manifest("guest", extra: ",\"description\":\"a new version\""));
        var again = Host(new FakePluginPlayer(), host.Settings);
        Assert.Equal(PluginState.NeedsApproval, again.Plugins.Single(p => p.Id == "guest").State);
    }

    // ---- Running ------------------------------------------------------------------------------

    [Fact]
    public async Task Commands_get_their_arguments_and_errors_come_back()
    {
        var host = Running("guest");
        Assert.Equal("""["2","three"]""", (await Call(host, "guest", "echo", "2", "three"))!.ToJsonString());
        Assert.Equal("[]", (await Call(host, "guest", "echo"))!.ToJsonString());
        Assert.Equal("no luck", (await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "fail"))).Message);
        Assert.Contains("no command “nope”", (await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "nope"))).Message);
        Assert.Equal(["echo", "get", "spin", "trap", "fail", "print", "exit", "grow", "sleep", "initreply"], host.Plugins.Single().Commands);
    }

    [Fact]
    public async Task The_host_is_closed_while_it_initializes()
    {
        var host = Running("guest");
        // The guest hands back the reply it got in _initialize, an {"error"}, which arrives as its error.
        var refused = await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "initreply"));
        Assert.Contains("isn't available while the plugin is initializing", refused.Message);
    }

    [Fact]
    public async Task Events_arrive_in_cliamps_shape()
    {
        var host = Running("guest");
        host.Raise("track.change", new JsonObject
        {
            ["name"] = "Harbour Lights - Night Drive", ["title"] = "Night Drive", ["artist"] = "Harbour Lights",
            ["path"] = "/music/night-drive.flac", ["duration"] = 221.4, ["live"] = false, ["track_number"] = 3,
        });
        var track = WaitSaved(host, "guest", "track.change")!;
        Assert.Equal(("Night Drive", "Harbour Lights", "/music/night-drive.flac", 221, false, 3),
            (track["title"]!.ToString(), track["artist"]!.ToString(), track["path"]!.ToString(), track["duration"]!.GetValue<int>(), track["stream"]!.GetValue<bool>(), track["track_number"]!.GetValue<int>()));

        host.Raise("track.change", new JsonObject { ["name"] = "Groove Salad", ["url"] = "https://ice.somafm.com/groovesalad", ["live"] = true });
        Until(() => WaitSaved(host, "guest", "track.change")?["stream"]?.GetValue<bool>() == true);
        var station = (await Saved(host, "guest", "track.change"))!;
        Assert.Equal(("https://ice.somafm.com/groovesalad", 0), (station["path"]!.ToString(), station["duration"]!.GetValue<int>()));

        host.Raise("player.volume", new JsonObject { ["volume"] = 50 });
        Assert.Equal(-6.0, WaitSaved(host, "guest", "player.volume")!["db"]!.GetValue<double>());
        host.Raise("player.mode", new JsonObject { ["shuffle"] = true, ["repeat"] = "all", ["mono"] = false });
        Assert.Equal("All", WaitSaved(host, "guest", "player.mode")!["repeat"]!.ToString());
        host.Raise("playback.state", new JsonObject { ["status"] = "starting", ["position"] = 0 });
        Assert.Equal("playing", WaitSaved(host, "guest", "playback.state")!["status"]!.ToString());
        host.Raise("track.scrobble", new JsonObject { ["name"] = "A - B", ["duration"] = 200.0, ["played_secs"] = 100.0 });
        var scrobble = WaitSaved(host, "guest", "track.scrobble")!;
        Assert.Equal(("A", "B", 100), (scrobble["artist"]!.ToString(), scrobble["title"]!.ToString(), scrobble["played_secs"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Only_the_events_it_asked_for_arrive()
    {
        var host = Running("picky", manifest: WasmBuild.Manifest("picky", events: """["player.volume"]"""));
        host.Raise("track.change", new JsonObject { ["name"] = "A - B" });
        host.Raise("player.volume", new JsonObject { ["volume"] = 100 });
        Assert.Equal(0.0, WaitSaved(host, "picky", "player.volume")!["db"]!.GetValue<double>());
        Assert.Null(await Saved(host, "picky", "track.change"));
    }

    [Fact]
    public void Host_calls_speak_cliamp()
    {
        var player = new FakePluginPlayer { Volume = 80 };
        var host = Running("guest", player, WasmBuild.Manifest("guest", """["control"]"""));

        var state = Proxy(host, "guest", "player.get")["result"]!;
        Assert.Equal(("playing", -1.9, "Off"), (state["status"]!.ToString(), state["volume"]!.GetValue<double>(), state["repeat"]!.ToString()));
        Assert.Equal(10, state["eq_bands"]!.AsArray().Count);
        var track = Proxy(host, "guest", "track.get")["result"]!;
        Assert.Equal(("Night Drive", 221), (track["title"]!.ToString(), track["duration"]!.GetValue<int>()));
        Assert.Equal("""{"count":0,"index":-1,"has_next":false}""", Proxy(host, "guest", "queue.get")["result"]!.ToJsonString());

        Assert.Equal("true", Proxy(host, "guest", "player.set_volume", new JsonObject { ["db"] = -6 })["result"]!.ToJsonString());
        Proxy(host, "guest", "player.seek", new JsonObject { ["seconds"] = -2.5 });
        Proxy(host, "guest", "player.next");
        Proxy(host, "guest", "player.play_pause");
        Proxy(host, "guest", "queue.add", new JsonObject { ["track"] = new JsonObject { ["path"] = "/music/x.flac" } });
        Proxy(host, "guest", "queue.jump", new JsonObject { ["index"] = 2 });
        Assert.Equal(
            [("volume", "50"), ("seek", "-2.5"), ("next", ""), ("toggle", ""), ("queue", "/music/x.flac"), ("play", "3")],
            player.Controls.Select(c => (c.Command, string.Join(' ', c.Args))));

        Assert.Contains("“keymap” permission", Proxy(host, "guest", "keymap.bind", new JsonObject { ["key"] = "alt+h" })["error"]!.ToString());
        Assert.Contains("fs", Proxy(host, "guest", "fs.read", new JsonObject { ["path"] = "/etc/passwd" })["error"]!.ToString());
        Assert.Contains("isn't available", Proxy(host, "guest", "player.set_eq_band", new JsonObject { ["band"] = 1, ["db"] = 3 })["error"]!.ToString());
        Assert.Equal("null", Proxy(host, "guest", "audio.get")["result"]!?.ToJsonString() ?? "null");
        Assert.Contains("There's no host call", Proxy(host, "guest", "teleport")["error"]!.ToString());
    }

    [Fact]
    public void Control_needs_its_permission()
    {
        var player = new FakePluginPlayer();
        var host = Running("guest", player);
        Assert.Contains("“control” permission", Proxy(host, "guest", "player.next")["error"]!.ToString());
        Assert.Empty(player.Controls);
    }

    [Fact]
    public void Store_timers_http_and_messages()
    {
        var http = new FakeHttp();
        var player = new FakePluginPlayer();
        var host = Running("guest", player, WasmBuild.Manifest("guest", """["http"]"""), http);

        Proxy(host, "guest", "store.set", new JsonObject { ["key"] = "b", ["value"] = 2 });
        Proxy(host, "guest", "store.set", new JsonObject { ["key"] = "a", ["value"] = new JsonObject { ["n"] = 1 } });
        var keys = Proxy(host, "guest", "store.keys")["result"]!.AsArray().Select(k => k!.ToString()).ToList();
        Assert.Equal(["a", "b"], keys.Where(k => k.Length == 1));

        var got = Proxy(host, "guest", "http.post", new JsonObject { ["url"] = "https://hooks.example.com/in", ["json"] = new JsonObject { ["n"] = 1 } })["result"]!;
        Assert.Equal(200, got["status"]!.GetValue<int>());
        var (request, body) = http.Requests.Single();
        Assert.Equal((HttpMethod.Post, """{"n":1}""", "application/json"), (request.Method, body, request.Content!.Headers.ContentType!.MediaType));
        var binary = Proxy(host, "guest", "http.request", new JsonObject { ["url"] = "https://hooks.example.com/b", ["binary"] = true })["result"]!;
        Assert.Equal("""{"status":"ok"}""", Encoding.UTF8.GetString(Convert.FromBase64String(binary["body"]!.ToString())));

        Proxy(host, "guest", "ui.message", new JsonObject { ["text"] = "hi from wasm" });
        Assert.Contains("Guest guest: hi from wasm", player.Messages);

        Proxy(host, "guest", "timer.after", new JsonObject { ["id"] = "t1", ["seconds"] = 0.1 });
        Assert.Equal("""{"id":"t1"}""", WaitSaved(host, "guest", "timer")!.ToJsonString());
    }

    [Fact]
    public async Task Printing_goes_to_the_log_and_sleeping_works()
    {
        var host = Running("guest");
        await Call(host, "guest", "print");
        Assert.Contains(host.RecentLog("guest"), l => l.EndsWith("print: hello from wasm", StringComparison.Ordinal));
        var clock = Stopwatch.StartNew();
        Assert.Equal("true", (await Call(host, "guest", "sleep"))!.ToJsonString());
        Assert.InRange(clock.ElapsedMilliseconds, 40, 5000);
    }

    [Fact]
    public async Task Memory_is_capped_at_64_MB()
    {
        var host = Running("guest");
        Assert.Equal("true", (await Call(host, "guest", "grow"))!.ToJsonString()); // 48 + 2000 pages is past 1024: refused
    }

    [Fact]
    public async Task A_crash_starts_a_fresh_instance_and_too_many_stop_it()
    {
        var host = Running("guest");
        Assert.Contains("crashed", (await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "trap"))).Message);
        Assert.Equal("""["ok"]""", (await Call(host, "guest", "echo", "ok"))!.ToJsonString()); // fresh, and working
        Assert.Contains("exited (code 3)", (await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "exit"))).Message);
        for (var i = 0; i < 4; i++) await Assert.ThrowsAsync<PluginException>(() => Call(host, "guest", "trap"));
        var info = host.Plugins.Single();
        Assert.Equal(PluginState.Failed, info.State);
        Assert.Contains("crashed 5 times", info.Problem);
    }

    [Fact]
    public async Task A_runaway_plugin_is_stopped_and_the_others_carry_on()
    {
        var gas = WasmPlugin.CommandGas;
        WasmPlugin.CommandGas = 20_000_000;
        try
        {
            WriteWasm("spinner");
            WriteWasm("calm");
            var host = Host(new FakePluginPlayer());
            host.Enable("spinner");
            host.Enable("calm");
            var stopped = await Assert.ThrowsAsync<PluginException>(() => Call(host, "spinner", "spin"));
            Assert.Contains("ran for too long", stopped.Message);
            Assert.Equal(PluginState.Failed, host.Plugins.Single(p => p.Id == "spinner").State);
            Assert.Equal("""["fine"]""", (await Call(host, "calm", "echo", "fine"))!.ToJsonString());
        }
        finally { WasmPlugin.CommandGas = gas; }
    }

    [Fact]
    public void Modules_that_arent_plugins_are_refused()
    {
        string Problem(string id, string wat)
        {
            WriteWasm(id, WasmBuild.Manifest(id), wat);
            var host = Host(new FakePluginPlayer());
            return host.Enable(id).Problem ?? "";
        }
        Assert.Contains("doesn't export cliamp_handle", Problem("noabi", """(module (memory (export "memory") 1) (func (export "cliamp_alloc") (param i32) (result i32) (i32.const 0)))"""));
        Assert.Contains("built as a program", Problem("program", """(module (memory (export "memory") 1) (func (export "_start")))"""));
        Assert.Contains("env.open", Problem("env", """(module (import "env" "open" (func (param i32) (result i32))) (memory (export "memory") 1))"""));
        Assert.Contains("start function", Problem("starter", """(module (memory (export "memory") 1) (func $s) (start $s) (func (export "cliamp_alloc") (param i32) (result i32) (i32.const 0)) (func (export "cliamp_handle") (param i32) (result i64) (i64.const 0)))"""));
        Assert.Contains("64 MB", Problem("hungry", """(module (memory (export "memory") 2000) (func (export "cliamp_alloc") (param i32) (result i32) (i32.const 0)) (func (export "cliamp_handle") (param i32) (result i64) (i64.const 0)))"""));
    }

    [Fact]
    public async Task Wasi_gives_no_files()
    {
        // path_open needs a preopened directory; there are none, so a runtime can't open anything.
        const string wat = """
            (module
              (import "wasi_snapshot_preview1" "fd_prestat_get" (func $prestat (param i32 i32) (result i32)))
              (import "wasi_snapshot_preview1" "path_open" (func $open (param i32 i32 i32 i32 i32 i64 i64 i32 i32) (result i32)))
              (import "wasi_snapshot_preview1" "environ_sizes_get" (func $env (param i32 i32) (result i32)))
              (memory (export "memory") 1)
              (data (i32.const 100) "/etc/passwd")
              (data (i32.const 200) "{\"result\":[")
              (data (i32.const 300) "]}")
              (func (export "cliamp_alloc") (param i32) (result i32) (i32.const 1024))
              (func $digit (param $at i32) (param $n i32)
                (i32.store8 (local.get $at) (i32.add (i32.const 48) (i32.rem_u (local.get $n) (i32.const 10)))))
              (func (export "cliamp_handle") (param i32) (result i64)
                (local $a i32) (local $b i32) (local $c i32)
                (local.set $a (call $prestat (i32.const 3) (i32.const 400)))
                (local.set $b (call $open (i32.const 3) (i32.const 0) (i32.const 100) (i32.const 11) (i32.const 0) (i64.const 0) (i64.const 0) (i32.const 0) (i32.const 400)))
                (drop (call $env (i32.const 400) (i32.const 404)))
                (local.set $c (i32.load (i32.const 400)))
                ;; {"result":[A,BB,C]} with a = 8 (EBADF), b = 76 (ENOTCAPABLE), c = 0 variables
                (memory.copy (i32.const 500) (i32.const 200) (i32.const 11))
                (call $digit (i32.const 511) (local.get $a))
                (i32.store8 (i32.const 512) (i32.const 44))
                (call $digit (i32.const 513) (i32.div_u (local.get $b) (i32.const 10)))
                (call $digit (i32.const 514) (local.get $b))
                (i32.store8 (i32.const 515) (i32.const 44))
                (call $digit (i32.const 516) (local.get $c))
                (memory.copy (i32.const 517) (i32.const 300) (i32.const 2))
                (i64.or (i64.shl (i64.const 500) (i64.const 32)) (i64.const 19)))
            )
            """;
        WriteWasm("nosy", """{"abi":1,"id":"nosy","commands":["try"]}""", wat);
        var host = Host(new FakePluginPlayer());
        Assert.Equal(PluginState.Running, host.Enable("nosy").State);
        Assert.Equal("[8,76,0]", (await host.RunCommandAsync("nosy", "try", []))!.ToJsonString());
    }

    // ---- The example, and the CLI ---------------------------------------------------------------

    private static string Examples()
    {
        var dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "plugins", "wasm-hello"))) dir = Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("plugins/");
        return Path.Combine(dir, "plugins");
    }

    [Fact]
    public async Task Example_wasm_hello_runs_from_its_text_and_as_a_built_wasm()
    {
        // As shipped: a folder with plugin.json and hello.wat.
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "wasm-hello")).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(Examples(), "wasm-hello"))) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        var player = new FakePluginPlayer();
        var host = Host(player);
        Assert.Equal(PluginState.Running, host.Enable("wasm-hello").State);
        host.Raise("track.change", new JsonObject { ["name"] = "Harbour Lights - Night Drive" });
        host.Raise("track.change", new JsonObject { ["name"] = "Glass \"Coast\" - Tidal" });
        Until(() => player.Messages.Count == 2);
        Assert.Equal(["Hello (WebAssembly): Now playing: Night Drive", "Hello (WebAssembly): Now playing: Tidal"], player.Messages);
        Assert.Equal("2", (await Call(host, "wasm-hello", "count"))!.ToJsonString());

        // Built the way cliamp ships plugins: one .wasm with plugin.json inside it.
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "plugin.json")))!.AsObject();
        manifest.Remove("runtime");
        manifest.Remove("main");
        manifest["id"] = "built-hello";
        Directory.Delete(folder, recursive: true);
        File.WriteAllBytes(Path.Combine(Folder, "built-hello.wasm"), WasmBuild.Binary(File.ReadAllText(Path.Combine(Examples(), "wasm-hello", "hello.wat")), manifest.ToJsonString()));
        var built = Host(new FakePluginPlayer());
        Assert.Equal(PluginState.Running, built.Enable("built-hello").State);
        built.Raise("track.change", new JsonObject { ["name"] = "X - Y" });
        Until(() => built.RunCommandAsync("built-hello", "count", []).GetAwaiter().GetResult()!.ToJsonString() == "1");
    }

    [Fact]
    public async Task A_folder_and_a_wasm_with_the_same_id_clash()
    {
        WriteWasm("twin");
        var dir = Directory.CreateDirectory(Path.Combine(Folder, "twin")).FullName;
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "main.lua"), "");
        var host = Host(new FakePluginPlayer());
        Assert.Contains("two plugins called twin", host.Plugins.Single().Problem);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_cli_shows_wasm_plugins_and_what_they_cant_have()
    {
        WriteWasm("guest", WasmBuild.Manifest("guest", """["http","keymap"]"""));
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), settingsPath: Path.Combine(_root, "s.json"));
        var commands = new RemoteCommands(vm) { Plugins = Host(new FakePluginPlayer()) };
        var item = (await commands.PluginCommand([])).Items!.Single()!;
        Assert.Equal(("wasm", """["http"]""", """["keymap"]"""), (item["runtime"]!.ToString(), item["permissions"]!.ToJsonString(), item["unavailable"]!.ToJsonString()));
        var on = (await commands.PluginCommand(["enable", "guest"])).Message!;
        Assert.Contains("It may use the internet.", on);
        Assert.Contains("keymap, which this player doesn't have", on);
        Assert.Equal("""["x"]""", (await commands.PluginCommand(["call", "guest", "echo", "x"])).Message!.ReplaceLineEndings("").Replace(" ", ""));
    }
}

internal static class PluginHostTestExtensions
{
    /// <summary>A running plugin's runtime, for host calls made on its behalf in tests.</summary>
    public static PluginRuntime PluginsRuntime(this PluginHost host, string id) =>
        (PluginRuntime)typeof(PluginHost).GetMethod("Running", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(host, [id])!;
}
