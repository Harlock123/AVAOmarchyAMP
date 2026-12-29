using System.Text.Json.Nodes;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class RemoteTests
{
    // ---- Reading the words --------------------------------------------------------------------

    [Theory]
    [InlineData("70", 0.5, 0.70)]
    [InlineData("70%", 0.5, 0.70)]
    [InlineData("+5", 0.5, 0.55)]
    [InlineData("-10", 0.5, 0.40)]
    [InlineData("150", 0.5, 1.0)]
    [InlineData("-80", 0.5, 0.0)]
    public void Volumes_are_percentages_set_or_changed(string arg, double current, double expected) =>
        Assert.Equal(expected, RemoteArgs.Volume(arg, current), 6);

    [Theory]
    [InlineData("90", 30, 90)]
    [InlineData("1:30", 30, 90)]
    [InlineData("1:02:03", 0, 3723)]
    [InlineData("+10", 30, 40)]
    [InlineData("-45", 30, 0)]
    [InlineData("-0:15", 30, 15)]
    public void Seeks_go_to_a_time_or_move_from_here(string arg, double position, double expected) =>
        Assert.Equal(expected, RemoteArgs.Seek(arg, position), 6);

    [Theory]
    [InlineData("1:75")]
    [InlineData("soon")]
    [InlineData("")]
    public void Bad_times_are_refused(string arg) => Assert.Throws<RemoteException>(() => RemoteArgs.Seek(arg, 0));

    [Fact]
    public void Switches_speeds_repeat_and_names()
    {
        Assert.True(RemoteArgs.Switch([], false, "shuffle"));
        Assert.False(RemoteArgs.Switch(["off"], true, "shuffle"));
        Assert.True(RemoteArgs.Switch(["ON"], false, "mono"));
        Assert.Contains("on, off or toggle", Assert.Throws<RemoteException>(() => RemoteArgs.Switch(["maybe"], false, "mono")).Message);

        Assert.Equal(RepeatMode.One, RemoteArgs.Repeat(["one"], RepeatMode.Off));
        Assert.Equal(RepeatMode.All, RemoteArgs.Repeat([], RepeatMode.Off));
        Assert.Equal(RepeatMode.Off, RemoteArgs.Repeat(["cycle"], RepeatMode.One));

        Assert.Equal(1.5, RemoteArgs.Speed("1.5x"));
        Assert.Equal(1, RemoteArgs.Speed("reset"));
        Assert.Throws<RemoteException>(() => RemoteArgs.Speed("3"));

        Assert.Equal("Catppuccin Latte", RemoteArgs.Choose("catppuccin-latte", BuiltInThemes.Choices, "theme"));
        Assert.Contains("Choose from: System", Assert.Throws<RemoteException>(() => RemoteArgs.Choose("Neon", BuiltInThemes.Choices, "theme")).Message);
    }

    [Fact]
    public void Requests_and_answers_are_one_line_of_json()
    {
        var request = new RemoteRequest("volume", ["+5"]);
        Assert.Equal("""{"version":1,"command":"volume","args":["+5"]}""", request.ToJson());
        Assert.Equal(request.Args, RemoteRequest.Parse(request.ToJson()).Args);
        Assert.Throws<RemoteException>(() => RemoteRequest.Parse("""{"version":2,"command":"play"}"""));
        Assert.Throws<RemoteException>(() => RemoteRequest.Parse("play"));

        var answer = RemoteResponse.Parse(new RemoteResponse(false, "No.").ToJson());
        Assert.Equal((false, "No."), (answer.Ok, answer.Message));
    }

    [Fact]
    public void Status_reads_like_the_player()
    {
        var text = RemoteStatus.Format(new JsonObject
        {
            ["state"] = "playing", ["title"] = "Harbour Lights - Night Drive", ["position"] = 92.4, ["duration"] = 221.0,
            ["info"] = "FLAC · 44.1 kHz · stereo", ["track"] = 3, ["tracks"] = 8, ["volume"] = 72.0, ["speed"] = 1.0,
            ["shuffle"] = false, ["repeat"] = "all", ["mono"] = false, ["eq"] = "Rock",
        });
        Assert.Equal("""
            ▶ Playing  1:32 / 3:41  Harbour Lights - Night Drive
              FLAC · 44.1 kHz · stereo  ·  track 3 of 8
              volume 72%  speed 1.00×  shuffle off  repeat all  mono off  eq Rock
            """.ReplaceLineEndings(), text.ReplaceLineEndings());

        Assert.StartsWith("■ Stopped", RemoteStatus.Format(new JsonObject { ["state"] = "stopped" }));
        Assert.Contains("live  Groove Salad — Song", RemoteStatus.Format(new JsonObject
            { ["state"] = "playing", ["title"] = "Groove Salad", ["live"] = true, ["stream_title"] = "Song", ["source"] = "Groove Salad" }));
    }

    // ---- Over the socket ----------------------------------------------------------------------

    private static string SocketPath() => Path.Combine(Directory.CreateTempSubdirectory("amp-").FullName, "player.sock");

    private static async Task<(int Code, string Out, string Err)> Cli(string socket, params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var code = await RemoteCli.RunAsync(args, output, errors, "9.9.9", socket);
        return (code, output.ToString().TrimEnd(), errors.ToString().TrimEnd());
    }

    [Fact]
    public async Task The_cli_talks_to_the_player_over_its_socket()
    {
        var socket = SocketPath();
        var seen = new List<RemoteRequest>();
        using var server = RemoteServer.Start(r =>
        {
            seen.Add(r);
            return Task.FromResult(r.Command switch
            {
                "status" => new RemoteResponse(true, State: new JsonObject { ["state"] = "paused", ["volume"] = 40.0 }),
                "volume" => new RemoteResponse(true, "Volume 45%"),
                "theme" => new RemoteResponse(true, Items: [JsonValue.Create("System"), JsonValue.Create("Nord")]),
                _ => RemoteResponse.Error("Nothing is playing."),
            });
        }, socket);
        Assert.NotNull(server);
        Assert.True(RemoteControl.IsRunning(socket));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));

        var status = await Cli(socket, "status");
        Assert.Equal(0, status.Code);
        Assert.StartsWith("‖ Paused", status.Out);
        Assert.Contains("volume 40%", status.Out);

        Assert.Equal((0, "Volume 45%", ""), await Cli(socket, "VOLUME", "+5"));
        Assert.Equal(["+5"], seen[^1].Args);
        Assert.Equal("volume", seen[^1].Command);
        var themes = await Cli(socket, "theme", "list");
        Assert.Equal((0, "System\nNord"), (themes.Code, themes.Out.ReplaceLineEndings("\n")));

        var refused = await Cli(socket, "seek", "+10");
        Assert.Equal((1, "AVAOmarchyAMP: Nothing is playing."), (refused.Code, refused.Err));

        var json = await Cli(socket, "status", "--json");
        Assert.Equal("paused", JsonNode.Parse(json.Out)!["state"]!["state"]!.GetValue<string>());

        // Files are made absolute (the player runs elsewhere) and checked here first.
        var file = Path.Combine(Path.GetDirectoryName(socket)!, "song.mp3");
        await File.WriteAllTextAsync(file, "", TestContext.Current.CancellationToken);
        var cwd = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(Path.GetDirectoryName(socket)!);
        try { await Cli(socket, "queue", "song.mp3", "https://example.com/stream"); }
        finally { Directory.SetCurrentDirectory(cwd); }
        Assert.Equal([file, "https://example.com/stream"], seen[^1].Args);
        Assert.Equal(2, (await Cli(socket, "open", "nope.mp3")).Code);
        Assert.Equal(2, (await Cli(socket, "queue")).Code);

        // A second player doesn't take the socket over.
        Assert.Null(RemoteServer.Start(_ => Task.FromResult(new RemoteResponse(true)), socket));
    }

    [Fact]
    public async Task Without_a_player_it_says_so()
    {
        var socket = SocketPath();
        var (code, _, err) = await Cli(socket, "next");
        Assert.Equal(RemoteCli.NotRunning, code);
        Assert.Contains("isn't running", err);
        Assert.False(RemoteControl.IsRunning(socket));

        // Help and the version need no player.
        var help = await Cli(socket, "--help");
        Assert.Equal(0, help.Code);
        Assert.Contains("volume [N|+N|-N]", help.Out);
        Assert.Equal((0, "AVAOmarchyAMP 9.9.9", ""), await Cli(socket, "--version"));
    }

    [Fact]
    public async Task A_socket_left_behind_is_replaced()
    {
        var socket = SocketPath();
        await File.WriteAllTextAsync(socket, "stale", TestContext.Current.CancellationToken);
        using var server = RemoteServer.Start(_ => Task.FromResult(new RemoteResponse(true, "here")), socket);
        Assert.NotNull(server);
        Assert.Equal((0, "here", ""), await Cli(socket, "stop"));
        server!.Dispose();
        Assert.False(File.Exists(socket));
    }

    [Theory]
    [InlineData(new[] { "next" }, true)]
    [InlineData(new[] { "STATUS", "--json" }, true)]
    [InlineData(new[] { "--help" }, true)]
    [InlineData(new[] { "song.mp3" }, false)]
    [InlineData(new string[0], false)]
    public void Commands_are_told_from_files(string[] args, bool command) => Assert.Equal(command, RemoteCli.IsCommand(args));

    // ---- The player's side --------------------------------------------------------------------

    [Fact]
    public void Commands_change_the_player()
    {
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), settingsPath: Path.Combine(Directory.CreateTempSubdirectory().FullName, "s.json"));
        var commands = new RemoteCommands(vm);
        RemoteResponse Run(string command, params string[] args) => commands.Execute(new RemoteRequest(command, args));

        Assert.Equal("Volume 30%", Run("volume", "30").Message);
        Assert.Equal(0.3, vm.Volume, 6);
        Assert.Equal("Shuffle on", Run("shuffle").Message);
        Assert.True(vm.Shuffle);
        Assert.Equal("Repeat one", Run("repeat", "one").Message);
        Assert.Equal("Mono on", Run("mono", "on").Message);
        Assert.Equal("Speed 1.25×", Run("speed", "1.25").Message);
        Assert.Equal("Equalizer: Rock", Run("eq", "rock").Message);
        Assert.Equal("Equalizer: off", Run("eq", "off").Message);
        Assert.Equal("Theme: Nord", Run("theme", "nord").Message);
        Assert.Equal("Visualizer: scope", Run("vis", "next").Message);
        Assert.Equal("Visualizer: mirror", Run("vis", "next").Message);
        Assert.Equal("Visualizer: nightrider", Run("vis", "Nightrider").Message);
        Assert.Equal("Visualizer: starfield", Run("vis", "next").Message);
        Assert.Equal("Visualizer: invaders", Run("vis", "invaders").Message);
        Assert.Equal("Visualizer: off", Run("vis", "next").Message);
        Assert.Equal("Visualizer: bars", Run("vis", "next").Message); // round again
        Assert.Equal(24, Run("vis", "list").Items!.Count);
        Assert.Equal("Visualizer: retro", Run("vis", "retro").Message);
        Assert.False(Run("vis", "popout").Ok); // no window to open it
        var popped = new List<VisualizerMode>();
        vm.PopOutRequested += mode => { popped.Add(mode); return popped.Count <= 2; };
        Assert.Equal("Popped out: retro", Run("vis", "popout").Message); // the current one
        Assert.Equal("Popped out: flame", Run("vis", "popout", "flame").Message);
        Assert.False(Run("vis", "popout", "flame").Ok); // full
        Assert.False(Run("vis", "popout", "off").Ok);
        Assert.Equal([VisualizerMode.Retro, VisualizerMode.Flame, VisualizerMode.Flame], popped);
        Assert.False(Run("quit").Ok); // only from the socket: Execute is what plugins reach
        Assert.Contains("Flat", Run("eq", "list").Items!.Select(i => i!.ToString()));

        var state = Run("status").State!;
        Assert.Equal(("stopped", 30.0, true, "one", true, 1.25, "off", "Nord"),
            (state["state"]!.GetValue<string>(), state["volume"]!.GetValue<double>(), state["shuffle"]!.GetValue<bool>(),
             state["repeat"]!.GetValue<string>(), state["mono"]!.GetValue<bool>(), state["speed"]!.GetValue<double>(),
             state["eq"]!.GetValue<string>(), state["theme"]!.GetValue<string>()));
        Assert.Null(state["title"]);

        Assert.Equal("Added 2 tracks.", Run("queue", "https://example.com/a.mp3", "https://example.com/b.ogg").Message);
        var list = Run("playlist").Items!;
        Assert.Equal(["a", "b"], list.Select(i => i!["title"]!.GetValue<string>()));
        Assert.Equal("https://example.com/b.ogg", list[1]!["url"]!.GetValue<string>());

        Assert.Contains("1 to 2", Run("play", "5").Message);
        Assert.False(Run("play", "5").Ok);
        Assert.Equal("Nothing is playing.", Run("seek", "+10").Message);
        Assert.Contains("no command", Run("dance").Message);
        Assert.Equal("The playlist is empty.", Run("clear").Message);
        Assert.Equal(0, Run("status").State!["tracks"]!.GetValue<int>());
    }
}
