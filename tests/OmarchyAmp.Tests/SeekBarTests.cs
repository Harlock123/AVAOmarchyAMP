using OmarchyAmp.Avalonia.ViewModels;

namespace OmarchyAmp.Tests;

/// <summary>The seek bar seeks when the user moves it, and only then.</summary>
public class SeekBarTests
{
    /// <summary>
    /// A slider pulls its value down when its maximum drops below it. When a shorter track followed a longer one, that
    /// passed for the user dragging the bar to the end, and the shorter track was skipped as soon as it started.
    /// </summary>
    [Fact]
    public async Task A_shorter_track_after_a_longer_one_plays_from_its_start()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var player = new StandInPlayer();
        using var vm = new MainViewModel(player, settingsPath: Path.Combine(folder, "s.json"));
        vm.PropertyChanged += (_, e) => // as the window's slider does
        {
            if (e.PropertyName == nameof(vm.DurationSeconds) && vm.PositionSeconds > vm.DurationSeconds) vm.PositionSeconds = vm.DurationSeconds;
        };
        vm.AddPaths([Wav(folder, "long", 5), Wav(folder, "short", 2)]);

        await Play(vm, 0);
        player.Position = TimeSpan.FromSeconds(5); // played out
        vm.Tick(0.016);
        Assert.Equal(5, vm.PositionSeconds);

        await Play(vm, 1);
        Assert.Equal(2, vm.DurationSeconds);
        Assert.Equal(0, vm.PositionSeconds);
        vm.Tick(0.016);
        Assert.Empty(player.Seeks);

        vm.PositionSeconds = 1.5; // the user, dragging
        vm.Tick(0.016);
        Assert.Equal([TimeSpan.FromSeconds(1.5)], player.Seeks);
    }

    private static async Task Play(MainViewModel vm, int index)
    {
        var started = new TaskCompletionSource();
        void OnStarted() => started.TrySetResult();
        vm.TrackStarted += OnStarted;
        vm.PlayIndex(index);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        vm.TrackStarted -= OnStarted;
    }

    private static string Wav(string folder, string name, int seconds)
    {
        var path = Path.Combine(folder, name + ".wav");
        using var w = new BinaryWriter(File.Create(path));
        var bytes = 8000 * seconds * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes); w.Write(new byte[bytes]);
        return path;
    }
}
