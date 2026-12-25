using System.Reflection;
using System.Text;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

/// <summary>Picking where the sound goes: the device list, switching, and remembering the choice.</summary>
public class OutputDeviceTests
{
    [Fact]
    public unsafe void Device_lists_are_read_up_to_the_empty_name()
    {
        var bytes = Encoding.UTF8.GetBytes("OpenAL Soft on Speakers\0OpenAL Soft on Kopfhörer (USB)\0\0");
        fixed (byte* p = bytes)
            Assert.Equal(["OpenAL Soft on Speakers", "OpenAL Soft on Kopfhörer (USB)"], OpenAlPlayer.ParseList(p));
        Assert.Empty(OpenAlPlayer.ParseList(null));
    }

    [Theory]
    [InlineData("OpenAL Soft on Speakers (Realtek(R) Audio)", "Speakers (Realtek(R) Audio)")]
    [InlineData("Built-in Audio Analog Stereo", "Built-in Audio Analog Stereo")]
    public void Names_lose_the_OpenAL_Soft_prefix(string device, string shown) => Assert.Equal(shown, MainViewModel.ShortOutputName(device));

    [Fact]
    public void The_choice_is_saved_and_read_back()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "s.json");
        new AppSettings { OutputDevice = "OpenAL Soft on HDMI" }.Save(path);
        Assert.Equal("OpenAL Soft on HDMI", AppSettings.Load(path).OutputDevice);
        Assert.Null(new AppSettings().OutputDevice);
    }

    [Fact]
    public void Only_macOS_hides_the_choice() => Assert.Equal(!OperatingSystem.IsMacOS(), OpenAlPlayer.OutputChoosable);

    [Fact]
    public void Without_sound_there_is_nothing_to_choose()
    {
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), settingsPath: TempSettings());
        Assert.False(vm.CanChooseOutput);
        Assert.Empty(vm.OutputDevices);
    }

    [Fact]
    public void Choosing_moves_the_sound_and_is_remembered()
    {
        var path = TempSettings();
        var player = FakeOutputs.Create("OpenAL Soft on Speakers", "OpenAL Soft on Headphones");
        using (var vm = new MainViewModel(player, new AppSettings { OutputDevice = "OpenAL Soft on Unplugged" }, path))
        {
            Assert.True(vm.CanChooseOutput);
            Assert.Equal("Output: Default", vm.OutputText); // the saved one isn't there, so the default plays...
            vm.SaveSettings();
            Assert.Equal("OpenAL Soft on Unplugged", AppSettings.Load(path).OutputDevice); // ...but it's kept for next time

            vm.ChooseOutput("OpenAL Soft on Headphones");
            Assert.Equal("Output: Headphones", vm.OutputText);
            Assert.Equal("Sound goes to Headphones.", vm.Status);
            vm.SaveSettings();
            Assert.Equal("OpenAL Soft on Headphones", AppSettings.Load(path).OutputDevice);

            vm.ChooseOutput("OpenAL Soft on Gone"); // the fake refuses names it doesn't have
            Assert.Equal("Output: Headphones", vm.OutputText);
            Assert.StartsWith("Couldn't switch", vm.Status);

            vm.ChooseOutput(null);
            Assert.Equal("Output: Default", vm.OutputText);
            vm.SaveSettings();
            Assert.Null(AppSettings.Load(path).OutputDevice);
        }
    }

    /// <summary>
    /// The output going (unplugged, or after sleep) leaves the player waiting, not racing silently through the track,
    /// and the window says so, and says where the sound goes when the default takes over from the one picked.
    /// </summary>
    [Fact]
    public void A_lost_output_is_shown_and_so_is_its_replacement()
    {
        var player = new StandInPlayer();
        using var vm = new MainViewModel(player, settingsPath: TempSettings());
        vm.ChooseOutput("OpenAL Soft on Headphones");
        vm.Tick(0.016);
        Assert.Contains("PLAYING", vm.StateText);

        player.OutputLost = true;
        vm.Tick(0.016);
        Assert.Contains("NO OUTPUT", vm.StateText);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        player.OutputLost = false;
        player.SetOutputDevice(null); // what the player does by itself
        vm.Tick(0.016);
        Assert.Contains("PLAYING", vm.StateText);
        Assert.Contains(nameof(vm.OutputText), changed);
        Assert.Equal("Output: Default", vm.OutputText);
    }

    /// <summary>On a computer with sound: the real list, and a switch there and back. Skipped where there's no output.</summary>
    [Fact]
    public void A_real_device_can_be_listed_and_switched()
    {
        using var player = OpenAlPlayer.CreateOrSilent("No such output, surely");
        if (!player.IsAvailable) return;
        Assert.Null(player.OutputDevice); // a missing output falls back to the default
        if (!player.CanChooseOutput) { Assert.True(OperatingSystem.IsMacOS()); Assert.Empty(player.OutputDevices); return; }
        var devices = player.OutputDevices;
        Assert.NotEmpty(devices);
        TestContext.Current.TestOutputHelper?.WriteLine("Outputs: " + string.Join(" | ", devices));
        Assert.True(player.SetOutputDevice(devices[0]));
        Assert.Equal(devices[0], player.OutputDevice);
        Assert.True(player.SetOutputDevice(null));
        Assert.Null(player.OutputDevice);
    }

    private static string TempSettings() => Path.Combine(Directory.CreateTempSubdirectory().FullName, "s.json");

    /// <summary>A silent player that has outputs to choose from: everything else is a <see cref="NullPlayer"/>'s.</summary>
    public class FakeOutputs : DispatchProxy
    {
        private readonly NullPlayer _silent = new("fake");
        private string[] _devices = [];
        private string? _current;

        public static IPlayer Create(params string[] devices)
        {
            var player = Create<IPlayer, FakeOutputs>();
            ((FakeOutputs)(object)player)._devices = devices;
            return player;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_CanChooseOutput" => true,
            "get_OutputDevices" => _devices,
            "get_OutputDevice" => _current,
            "SetOutputDevice" when args![0] is not string name || _devices.Contains(name) => Set((string?)args[0]),
            "SetOutputDevice" => false,
            _ => method.Invoke(_silent, args),
        };

        private bool Set(string? name) { _current = name; return true; }
    }
}
