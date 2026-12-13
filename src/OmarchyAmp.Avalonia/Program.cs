using System.Runtime.InteropServices;
using Avalonia;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia;

internal static class Program
{
    /// <summary>"0.3.0", from the project's Version.</summary>
    public static string Version => typeof(Program).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    [STAThread]
    public static int Main(string[] args)
    {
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

    /// <summary>On Windows the app has no console of its own; borrow the one it was started from, so the CLI can print.</summary>
    private static void AttachParentConsole()
    {
        if (OperatingSystem.IsWindows()) AttachConsole(-1);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
