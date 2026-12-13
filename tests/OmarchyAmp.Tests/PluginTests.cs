using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Plugins;

namespace OmarchyAmp.Tests;

/// <summary>The player as a plugin sees it, recording what plugins do.</summary>
internal sealed class FakePluginPlayer : IPluginPlayer
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ConcurrentQueue<(string Command, string[] Args)> Controls { get; } = new();
    public ConcurrentQueue<(string Title, string Body)> Notes { get; } = new();
    public double Volume { get; set; } = 80;

    public JsonNode? Call(string method, JsonObject args)
    {
        switch (method)
        {
            case "player.get":
                return new JsonObject { ["state"] = "playing", ["volume"] = Volume };
            case "track.get":
                return new JsonObject { ["name"] = "Harbour Lights - Night Drive", ["title"] = "Night Drive", ["artist"] = "Harbour Lights", ["duration"] = 221.0 };
            case "queue.get":
                return new JsonArray();
            default:
                var command = args["command"]!.ToString();
                var words = (args["args"] as JsonArray ?? []).Select(a => a!.ToString()).ToArray();
                if (command == "volume" && words.Length > 0) Volume = double.Parse(words[0], System.Globalization.CultureInfo.InvariantCulture);
                if (command == "nope") throw new PluginException("The player said no.");
                if (command == "crash") throw new InvalidOperationException("a bug in the player");
                Controls.Enqueue((command, words));
                return null;
        }
    }

    public void ShowMessage(string text, TimeSpan duration) => Messages.Enqueue(text);
    public void Notify(string title, string body) => Notes.Enqueue((title, body));
}

/// <summary>An HTTP server in memory: records requests, answers with a function.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage>? answer = null) : HttpMessageHandler
{
    public ConcurrentQueue<(HttpRequestMessage Request, string Body)> Requests { get; } = new();
    public TimeSpan Delay { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Enqueue((request, body));
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
        return answer?.Invoke(request, body) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""") };
    }
}

public sealed class PluginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amp-plugins-").FullName;
    private readonly List<PluginHost> _hosts = [];
    private string Folder => Path.Combine(_root, "plugins");
    private string Data => Path.Combine(_root, "data");

    public void Dispose()
    {
        foreach (var host in _hosts) host.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private string Write(string id, string lua, string? manifest = null)
    {
        var dir = Path.Combine(Folder, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), manifest ?? """{"name": "Test", "version": "1.0"}""");
        File.WriteAllText(Path.Combine(dir, "main.lua"), lua);
        return dir;
    }

    private PluginHost Host(FakePluginPlayer player, IEnumerable<PluginSetting>? settings = null, FakeHttp? http = null)
    {
        var host = new PluginHost(Folder, Data, settings ?? [], player, http is null ? null : new HttpClient(http));
        _hosts.Add(host);
        host.LoadAll();
        return host;
    }

    private void Until(Func<bool> done, double seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed.TotalSeconds > seconds)
                throw new TimeoutException("Waited too long. Log:\n" + string.Join("\n", _hosts.SelectMany(h => h.RecentLog(null))));
            Thread.Sleep(10);
        }
    }

    private static async Task<string?> Call(PluginHost host, string id, string command, params string[] args) =>
        (await host.RunCommandAsync(id, command, args))?.ToString();

    // ---- Manifests and approval ---------------------------------------------------------------

    [Fact]
    public void Manifests_are_checked()
    {
        var ok = PluginManifest.Load(Write("good-one", "", """{"name": "Good", "permissions": ["http"], "fields": [{"key": "url", "label": "Address"}, {"key": "token", "secret": true}]}"""));
        Assert.Equal(("good-one", "Good", "lua"), (ok.Id, ok.Name, ok.Runtime));
        Assert.Equal(["http"], ok.Permissions);
        Assert.Equal([new PluginField("url", "Address", false), new PluginField("token", "token", true)], ok.Fields);

        Assert.Contains("isn't a plugin id", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("Bad Name", ""))).Message);
        Assert.Contains("“exec” permission", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("greedy", "", """{"permissions": ["exec"]}"""))).Message);
        Assert.Contains("says its id is", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("named", "", """{"id": "other"}"""))).Message);
        Assert.Contains("isn't valid JSON", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("broken", "", "{"))).Message);
        Assert.Contains("“python” plugins aren't supported", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("py", "", """{"runtime": "python"}"""))).Message);
        Assert.Contains("module wasm.wasm is missing", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("wasm", "", """{"runtime": "wasm"}"""))).Message);
        Assert.Contains("inside its folder", Assert.Throws<PluginException>(() => PluginManifest.Load(Write("escape", "", """{"main": "../escape-x/main.lua"}"""))).Message);
        var dir = Write("no-main", "");
        File.Delete(Path.Combine(dir, "main.lua"));
        Assert.Contains("main.lua is missing", Assert.Throws<PluginException>(() => PluginManifest.Load(dir)).Message);
    }

    [Fact]
    public async Task Plugins_start_only_when_turned_on_and_unchanged()
    {
        var dir = Write("echo", """amp.command("hi", function() return "hi" end)""");
        var player = new FakePluginPlayer();
        var host = Host(player);
        Assert.Equal(PluginState.Off, Assert.Single(host.Plugins).State);

        var on = host.Enable("echo");
        Assert.Equal(PluginState.Running, on.State);
        Assert.Equal(["hi"], on.Commands);
        Assert.Equal("hi", await Call(host, "echo", "hi"));
        var approved = Assert.Single(host.Settings);
        Assert.True(approved.Enabled);
        Assert.Equal(PluginManifest.Load(dir).Fingerprint(), approved.Approved);

        // Edited after approval: it waits to be approved again, even after a restart.
        File.AppendAllText(Path.Combine(dir, "main.lua"), "\n-- changed");
        var again = Host(player, host.Settings);
        Assert.Equal(PluginState.NeedsApproval, Assert.Single(again.Plugins).State);
        Assert.Contains("changed", again.Plugins[0].Problem);
        await Assert.ThrowsAsync<PluginException>(() => again.RunCommandAsync("echo", "hi", []));
        Assert.Equal(PluginState.Running, again.Enable("echo").State);

        Assert.Equal(PluginState.Off, again.Disable("echo").State);
        Assert.False(Assert.Single(again.Settings).Enabled);
    }

    [Fact]
    public void A_broken_script_says_where()
    {
        Write("typo", "amp.on('track.change', function(t)\n  local x = = 1\nend)");
        var host = Host(new FakePluginPlayer());
        var info = host.Enable("typo");
        Assert.Equal(PluginState.Failed, info.State);
        Assert.Contains("main.lua", info.Problem);
        Assert.Contains("(2,", info.Problem); // line 2
    }

    // ---- The Lua side ---------------------------------------------------------------------------

    [Fact]
    public async Task The_sandbox_has_no_files_programs_or_loading()
    {
        Write("probe", """
            amp.command("probe", function()
              return { io = type(io), execute = type(os.execute), load = type(load), require = type(require),
                       dofile = type(dofile), time = type(os.time), string = type(string.format), math = type(math.floor) }
            end)
            """);
        var host = Host(new FakePluginPlayer());
        host.Enable("probe");
        var answer = JsonNode.Parse((await Call(host, "probe", "probe"))!)!.AsObject();
        Assert.Equal("nil", answer["io"]!.ToString());
        Assert.Equal("nil", answer["execute"]!.ToString());
        Assert.Equal("nil", answer["load"]!.ToString());
        Assert.Equal("nil", answer["require"]!.ToString());
        Assert.Equal("nil", answer["dofile"]!.ToString());
        Assert.Equal("function", answer["time"]!.ToString());
        Assert.Equal("function", answer["string"]!.ToString());
    }

    [Fact]
    public async Task Events_reach_handlers_and_messages_reach_the_player()
    {
        Write("listen", """
            amp.on("track.change", function(t) amp.message(t.artist .. " / " .. t.title .. " / " .. t.duration) end)
            amp.on("player.volume", function(e) amp.message("volume " .. e.volume) end)
            amp.on("player.volume", function(e) amp.log("second handler too") end)
            """);
        var player = new FakePluginPlayer();
        var host = Host(player);
        host.Enable("listen");
        host.Raise("track.change", new JsonObject { ["title"] = "Night Drive", ["artist"] = "Harbour Lights", ["duration"] = 221 });
        host.Raise("player.volume", new JsonObject { ["volume"] = 40 });
        host.Raise("queue.end", []); // no handler: nothing happens
        Until(() => player.Messages.Count == 2 && host.RecentLog("listen").Any(l => l.Contains("second handler")));
        Assert.Equal(["Test: Harbour Lights / Night Drive / 221", "Test: volume 40"], player.Messages);
    }

    [Fact]
    public async Task Control_needs_its_permission()
    {
        const string lua = """amp.command("louder", function() amp.volume(90); amp.next(); return amp.player().volume end)""";
        Write("free", lua);
        Write("allowed", lua, """{"name": "Allowed", "permissions": ["control"]}""");
        var player = new FakePluginPlayer();
        var host = Host(player);
        host.Enable("free");
        host.Enable("allowed");

        var refused = await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("free", "louder", []));
        Assert.Contains("needs the “control” permission", refused.Message);
        Assert.Empty(player.Controls);

        Assert.Equal("90", await Call(host, "allowed", "louder"));
        Assert.Equal([("volume", new[] { "90" }), ("next", Array.Empty<string>())], player.Controls.Select(c => (c.Command, c.Args)));
    }

    [Fact]
    public async Task Commands_take_arguments_and_errors_come_back()
    {
        Write("calc", """
            amp.command("add", function(args) return tonumber(args[1]) + tonumber(args[2]) end)
            amp.command("info", function() return { list = { 1, 2, 3 }, empty = {}, nested = { ok = true } } end)
            amp.command("fail", function() error("no luck") end)
            amp.command("caught", function()
              local ok, why = pcall(amp.control, "nope")
              return why
            end)
            """, """{"permissions": ["control"]}""");
        var host = Host(new FakePluginPlayer());
        host.Enable("calc");
        Assert.Equal("5", await Call(host, "calc", "add", "2", "3"));
        Assert.Equal("""{"list":[1,2,3],"empty":{},"nested":{"ok":true}}""", JsonNode.Parse((await Call(host, "calc", "info"))!)!.ToJsonString());
        Assert.Contains("no luck", (await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("calc", "fail", []))).Message);
        Assert.Contains("The player said no.", await Call(host, "calc", "caught"));
        Assert.Contains("no command “missing”", (await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("calc", "missing", []))).Message);
        Assert.Contains("command fail", host.RecentLog("calc").Last());
    }

    [Fact]
    public async Task A_bug_in_the_player_is_an_error_not_a_hang()
    {
        Write("crashy", """
            amp.command("raw", function() amp.control("crash") end)
            amp.command("caught", function() local ok, why = pcall(amp.control, "crash"); return why end)
            """, """{"permissions": ["control"]}""");
        var host = Host(new FakePluginPlayer());
        host.Enable("crashy");
        var ct = TestContext.Current.CancellationToken;
        var raw = host.RunCommandAsync("crashy", "raw", []);
        Assert.Same(raw, await Task.WhenAny(raw, Task.Delay(TimeSpan.FromSeconds(5), ct)));
        Assert.Contains("control failed: a bug in the player", (await Assert.ThrowsAsync<PluginException>(() => raw)).Message);
        Assert.Contains("a bug in the player", await Call(host, "crashy", "caught"));
        Assert.Equal(PluginState.Running, host.Plugins[0].State);
    }

    [Fact]
    public async Task Json_hashes_time_and_config()
    {
        Write("tools", """
            amp.command("go", function()
              local back = amp.json.decode(amp.json.encode({ a = 1, b = { "x", "y" }, c = "é" }))
              return {
                round = back.b[2] .. back.c,
                md5 = amp.md5(""),
                sha = amp.sha256("abc"),
                hmac = amp.hmac_sha256("key", "The quick brown fox jumps over the lazy dog"),
                recent = amp.time() > 1700000000000,
                url = amp.config.url, unset = amp.config.token,
                me = amp.id .. " " .. amp.name .. " " .. amp.version,
              }
            end)
            """, """{"name": "Tools", "version": "2.1", "fields": [{"key": "url"}, {"key": "token"}]}""");
        var host = Host(new FakePluginPlayer(), [new PluginSetting { Id = "tools", Config = new Dictionary<string, string> { ["url"] = "https://example.com" } }]);
        host.Enable("tools");
        var r = JsonNode.Parse((await Call(host, "tools", "go"))!)!;
        Assert.Equal("yé", r["round"]!.ToString());
        Assert.Equal("d41d8cd98f00b204e9800998ecf8427e", r["md5"]!.ToString());
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", r["sha"]!.ToString());
        Assert.Equal("f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", r["hmac"]!.ToString());
        Assert.True(r["recent"]!.GetValue<bool>());
        Assert.Equal(("https://example.com", ""), (r["url"]!.ToString(), r["unset"]!.ToString()));
        Assert.Equal("tools Tools 2.1", r["me"]!.ToString());

        // A new setting restarts it, and it reads the new value.
        host.SetConfig("tools", "url", "https://example.org");
        Assert.Equal("https://example.org", JsonNode.Parse((await Call(host, "tools", "go"))!)!["url"]!.ToString());
    }

    [Fact]
    public async Task Timers_fire_and_can_be_cancelled()
    {
        Write("clock", """
            local ticks, once = 0, 0
            local every = amp.every(0.25, function() ticks = ticks + 1 end)
            amp.after(0.1, function() once = once + 1 end)
            local never = amp.after(0.2, function() once = once + 100 end)
            amp.cancel(never)
            amp.command("read", function() return ticks .. " " .. once end)
            amp.command("stop", function() amp.cancel(every); return ticks end)
            """);
        var host = Host(new FakePluginPlayer());
        host.Enable("clock");
        await Task.Delay(1100, TestContext.Current.CancellationToken);
        var stopped = int.Parse((await Call(host, "clock", "stop"))!);
        Assert.InRange(stopped, 2, 5);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        Assert.Equal($"{stopped} 1", await Call(host, "clock", "read"));
    }

    [Fact]
    public async Task The_store_lasts_between_runs()
    {
        Write("memory", """
            amp.command("bump", function() local n = (amp.store.get("n") or 0) + 1; amp.store.set("n", n); return n end)
            amp.command("forget", function() amp.store.delete("n"); return amp.store.get("n") == nil end)
            """);
        var host = Host(new FakePluginPlayer());
        host.Enable("memory");
        Assert.Equal("1", await Call(host, "memory", "bump"));
        Assert.Equal("2", await Call(host, "memory", "bump"));

        var later = Host(new FakePluginPlayer(), host.Settings);
        Assert.Equal("3", await Call(later, "memory", "bump"));
        Assert.True(File.Exists(Path.Combine(Data, "plugin-data", "memory.json")));
        Assert.Equal("true", await Call(later, "memory", "forget"));
    }

    [Fact]
    public async Task Http_needs_its_permission_and_sends_what_it_says()
    {
        const string lua = """
            amp.command("send", function()
              local r = amp.http.post("https://hooks.example.com/in", { hello = "world" }, { Authorization = "Token abc" })
              local g = amp.http.get("https://hooks.example.com/status?x=1")
              return r.status .. " " .. r.body .. " " .. g.status
            end)
            amp.command("bad", function() return amp.http.get("file:///etc/passwd") end)
            """;
        Write("net", lua, """{"permissions": ["http"]}""");
        Write("offline", lua);
        var http = new FakeHttp();
        var host = Host(new FakePluginPlayer(), http: http);
        host.Enable("net");
        host.Enable("offline");

        Assert.Equal("""200 {"status":"ok"} 200""", await Call(host, "net", "send"));
        var (post, body) = http.Requests.First();
        Assert.Equal((HttpMethod.Post, "https://hooks.example.com/in"), (post.Method, post.RequestUri!.ToString()));
        Assert.Equal("Token abc", post.Headers.Authorization!.ToString());
        Assert.Equal("application/json", post.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("""{"hello":"world"}""", body);
        Assert.Contains("AVAOmarchyAMP", post.Headers.UserAgent.ToString());

        Assert.Contains("Only http and https", (await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("net", "bad", []))).Message);
        Assert.Contains("“http” permission", (await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("offline", "send", []))).Message);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_runaway_plugin_is_stopped_and_the_others_carry_on()
    {
        var limit = LuaPlugin.HandlerLimit;
        LuaPlugin.HandlerLimit = TimeSpan.FromSeconds(0.3);
        try
        {
            Write("spin", """amp.on("track.change", function() while true do end end)""");
            Write("slow-net", """
                amp.on("track.change", function()
                  amp.http.get("https://slow.example.com/")  -- waiting on the network isn't counted
                  amp.message("got it")
                end)
                """, """{"permissions": ["http"]}""");
            Write("calm", """amp.on("track.change", function(t) amp.message("calm") end)""");
            var player = new FakePluginPlayer();
            var host = Host(player, http: new FakeHttp { Delay = TimeSpan.FromSeconds(0.8) });
            foreach (var id in new[] { "spin", "slow-net", "calm" }) host.Enable(id);

            host.Raise("track.change", new JsonObject { ["title"] = "x" });
            Until(() => host.Plugins.First(p => p.Id == "spin").State == PluginState.Failed && player.Messages.Count == 2);
            Assert.Contains("ran for over", host.Plugins.First(p => p.Id == "spin").Problem);
            Assert.Equal(["Test: calm", "slow-net: got it"], player.Messages.Order(StringComparer.Ordinal));
            await Assert.ThrowsAsync<PluginException>(() => host.RunCommandAsync("spin", "anything", []));
            Assert.Equal(PluginState.Running, host.Plugins.First(p => p.Id == "calm").State);
        }
        finally
        {
            LuaPlugin.HandlerLimit = limit;
        }
    }

    [Fact]
    public async Task A_plugin_that_keeps_failing_still_shuts_down()
    {
        Write("broken-timer", """
            amp.every(0.25, function() error("still broken") end)
            amp.on("track.change", function() error("broken too") end)
            """);
        var host = Host(new FakePluginPlayer());
        host.Enable("broken-timer");
        for (var i = 0; i < 300; i++) host.Raise("track.change", new JsonObject { ["n"] = i }); // more than the queue holds
        Until(() => host.RecentLog("broken-timer").Count(l => l.Contains("still broken")) >= 2);
        var clock = Stopwatch.StartNew();
        var ct = TestContext.Current.CancellationToken;
        var disposing = Task.Run(host.Dispose, ct);
        Assert.Same(disposing, await Task.WhenAny(disposing, Task.Delay(TimeSpan.FromSeconds(5), ct)));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 5);
    }

    [Fact]
    public void Settings_keep_plugins()
    {
        var path = Path.Combine(_root, "settings.json");
        new AppSettings { Plugins = [new PluginSetting { Id = "hello", Enabled = true, Approved = "abc", Config = new Dictionary<string, string> { ["prefix"] = "On" } }] }.Save(path);
        var back = Assert.Single(AppSettings.Load(path).Plugins);
        Assert.Equal(("hello", true, "abc", "On"), (back.Id, back.Enabled, back.Approved, back.Config["prefix"]));
    }

    // ---- The examples in plugins/ -------------------------------------------------------------

    private void CopyExample(string id)
    {
        var dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "plugins", "hello"))) dir = Path.GetDirectoryName(dir) ?? throw new DirectoryNotFoundException("plugins/");
        var target = Path.Combine(Folder, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(Path.Combine(dir, "plugins", id))) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
    }

    [Fact]
    public async Task Example_hello_counts_tracks()
    {
        CopyExample("hello");
        var player = new FakePluginPlayer();
        var host = Host(player);
        Assert.Equal(PluginState.Running, host.Enable("hello").State);
        host.Raise("track.change", new JsonObject { ["name"] = "Harbour Lights - Night Drive" });
        host.Raise("track.change", new JsonObject { ["name"] = "Glass Coast - Tidal" });
        Until(() => player.Messages.Count == 2);
        Assert.Equal("Hello: Now playing: Harbour Lights - Night Drive", player.Messages.First());
        Assert.Equal("You've started 2 tracks with Hello on.", await Call(host, "hello", "count"));
    }

    [Fact]
    public async Task Example_sleep_timer_fades_and_stops()
    {
        CopyExample("sleep-timer");
        var player = new FakePluginPlayer { Volume = 60 };
        var host = Host(player, [new PluginSetting { Id = "sleep-timer", Config = new Dictionary<string, string> { ["fade"] = "2" } }]);
        host.Enable("sleep-timer");
        Assert.Equal("No sleep timer.", await Call(host, "sleep-timer", "status"));
        Assert.Equal("Stopping in 0.05 minutes.", await Call(host, "sleep-timer", "start", "0.05")); // 3 s: 1 s, then a 2 s fade
        Assert.StartsWith("Stopping in 0:0", await Call(host, "sleep-timer", "status"));
        Until(() => player.Controls.Any(c => c.Command == "stop"), 8);
        var volumes = player.Controls.Where(c => c.Command == "volume").Select(c => c.Args[0]).ToList();
        Assert.Equal(["30", "0", "60"], volumes); // down by half, to silence, then back for next time
        Assert.Equal("No sleep timer.", await Call(host, "sleep-timer", "status"));
        Assert.Contains("good night", player.Messages.Last());
    }

    [Fact]
    public void Example_listenbrainz_scrobbles()
    {
        CopyExample("listenbrainz");
        var http = new FakeHttp();
        var player = new FakePluginPlayer();
        var host = Host(player, [new PluginSetting { Id = "listenbrainz", Config = new Dictionary<string, string> { ["token"] = "user-token" } }], http);
        host.Enable("listenbrainz");
        var track = new JsonObject { ["name"] = "Harbour Lights - Night Drive", ["artist"] = "Harbour Lights", ["title"] = "Night Drive", ["duration"] = 221.0, ["live"] = false };
        host.Raise("track.change", (JsonObject)track.DeepClone());
        host.Raise("track.change", new JsonObject { ["name"] = "Groove Salad", ["title"] = "Groove Salad", ["live"] = true }); // radio: skipped
        var scrobble = (JsonObject)track.DeepClone();
        scrobble["played_secs"] = 111;
        host.Raise("track.scrobble", scrobble);
        Until(() => http.Requests.Count == 2);

        var requests = http.Requests.ToList();
        Assert.All(requests, r => Assert.Equal("https://api.listenbrainz.org/1/submit-listens", r.Request.RequestUri!.ToString()));
        Assert.All(requests, r => Assert.Equal("Token user-token", r.Request.Headers.Authorization!.ToString()));
        var now = JsonNode.Parse(requests[0].Body)!;
        Assert.Equal("playing_now", now["listen_type"]!.ToString());
        var meta = now["payload"]![0]!["track_metadata"]!;
        Assert.Equal(("Harbour Lights", "Night Drive", 221000L), (meta["artist_name"]!.ToString(), meta["track_name"]!.ToString(), meta["additional_info"]!["duration_ms"]!.GetValue<long>()));
        var listen = JsonNode.Parse(requests[1].Body)!;
        Assert.Equal("single", listen["listen_type"]!.ToString());
        Assert.InRange(listen["payload"]![0]!["listened_at"]!.GetValue<long>(), DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    [Fact]
    public void Example_webhook_posts_tracks()
    {
        CopyExample("webhook");
        var http = new FakeHttp();
        var host = Host(new FakePluginPlayer(), [new PluginSetting { Id = "webhook", Config = new Dictionary<string, string> { ["url"] = "https://hooks.example.com/amp" } }], http);
        host.Enable("webhook");
        host.Raise("track.change", new JsonObject { ["name"] = "Glass Coast - Tidal" });
        host.Raise("playback.stop", []);
        Until(() => http.Requests.Count == 2);
        var bodies = http.Requests.Select(r => JsonNode.Parse(r.Body)!).ToList();
        Assert.Equal(("track.change", "Glass Coast - Tidal"), (bodies[0]["event"]!.ToString(), bodies[0]["track"]!["name"]!.ToString()));
        Assert.Equal("playback.stop", bodies[1]["event"]!.ToString());
    }

    // ---- Through the control CLI --------------------------------------------------------------

    [Fact]
    public async Task The_cli_lists_turns_on_sets_and_calls_plugins()
    {
        CopyExample("hello");
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), settingsPath: Path.Combine(_root, "s.json"));
        var commands = new RemoteCommands(vm);
        var host = Host(new FakePluginPlayer());
        commands.Plugins = host;

        var list = await commands.PluginCommand([]);
        var hello = Assert.Single(list.Items!)!;
        Assert.Equal(("hello", "off", false), (hello["id"]!.ToString(), hello["state"]!.ToString(), hello["enabled"]!.GetValue<bool>()));

        Assert.Equal("Turned on Hello. It needs no permissions.", (await commands.PluginCommand(["enable", "hello"])).Message);
        Assert.Equal("Set Hello's Message prefix.", (await commands.PluginCommand(["set", "hello", "prefix", "On", "air"])).Message);
        Assert.Equal("On air", host.ConfigOf("hello")["prefix"]);
        Assert.Equal("You've started 0 tracks with Hello on.", (await commands.PluginCommand(["call", "hello", "count"])).Message);
        Assert.Contains("settings are: prefix", (await commands.PluginCommand(["set", "hello", "colour", "red"])).Message);
        Assert.False((await commands.PluginCommand(["call", "nobody", "x"])).Ok);
        Assert.Contains("[hello] info: started", (await commands.PluginCommand(["logs", "hello"])).Items!.First()!.ToString());
        Assert.Equal("Turned off Hello.", (await commands.PluginCommand(["disable", "hello"])).Message);
    }
}
