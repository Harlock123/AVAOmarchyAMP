using System.Runtime.InteropServices;
using Avalonia;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia;

internal static class Program
{
    /// <summary>"1.0.0", from the project's Version.</summary>
    public static string Version => typeof(Program).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    [STAThread]
    public static int Main(string[] args)
    {
        // Linux: put the player in the app launcher, with its icon (or take it out). Done here, not by a player.
        if (DesktopEntry.IsCommand(args)) return DesktopCommand(args[0].ToLowerInvariant());

        // The version, and whether the packed-in FFmpeg loads: the build checks both from this.
        if (args is ["version" or "--version" or "-v"])
        {
            AttachParentConsole();
            Console.WriteLine($"AVAOmarchyAMP {Version}");
            Console.WriteLine(OmarchyAmp.Audio.LibAv.Version is { } ffmpeg ? $"Built-in FFmpeg {ffmpeg}" : "Built-in FFmpeg: missing");
            return 0;
        }

        // A control command (AVAOmarchyAMP next, status, volume +5...) goes to the running player.
        if (RemoteCli.IsCommand(args))
        {
            AttachParentConsole();
            return RemoteCli.RunAsync(args, Console.Out, Console.Error, Version).GetAwaiter().GetResult();
        }

        // Files given while a player is running: that player plays them, rather than a second window.
        if (args.Length > 0 && RemoteControl.IsRunning())
        {
            AttachParentConsole();
            var code = RemoteCli.RunAsync(["open", .. args], TextWriter.Null, Console.Error, Version).GetAwaiter().GetResult();
            if (code != RemoteCli.NotRunning) return code; // it quit meanwhile: start one instead
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static int DesktopCommand(string command)
    {
        AttachParentConsole();
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine($"{command} is for Linux desktops; on Windows and macOS the app has its icon already.");
            return RemoteCli.Usage;
        }
        var dataHome = DesktopEntry.DataHome(Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        try
        {
            if (command == DesktopEntry.UninstallCommand)
            {
                var removed = DesktopEntry.Uninstall(dataHome);
                Console.WriteLine(removed.Count == 0 ? "There was no desktop entry to remove." : "Removed " + string.Join(" and ", removed) + ".");
                return RemoteCli.Ok;
            }
            if (Environment.ProcessPath is not { } executable)
            {
                Console.Error.WriteLine("Can't tell where this program is, so there's nothing to point the entry at.");
                return RemoteCli.Refused;
            }
            using var png = typeof(Program).Assembly.GetManifestResourceStream("AppIcon.png")!;
            using var bytes = new MemoryStream();
            png.CopyTo(bytes);
            var written = DesktopEntry.Install(dataHome, executable, bytes.ToArray());
            Console.WriteLine($"AVAOmarchyAMP is in the app launcher now ({written[0]}), with its icon. If you move the player, run install-desktop again.");
            return RemoteCli.Ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Couldn't {(command == DesktopEntry.UninstallCommand ? "remove" : "write")} the desktop entry: {ex.Message}");
            return RemoteCli.Refused;
        }
    }

    /// <summary>On Windows the app has no console of its own; borrow the one it was started from, so the CLI can print.</summary>
    private static void AttachParentConsole()
    {
        if (OperatingSystem.IsWindows()) AttachConsole(-1);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
