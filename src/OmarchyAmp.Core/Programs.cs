namespace OmarchyAmp.Core;

/// <summary>Finds helper programs (ffmpeg, ffprobe, yt-dlp) the way a shell would.</summary>
public static class Programs
{
    /// <summary>The full path of a program on the PATH (and Homebrew's folders on macOS), or null.</summary>
    public static string? Find(string program)
    {
        var names = OperatingSystem.IsWindows() ? new[] { program + ".exe" } : [program];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (OperatingSystem.IsMacOS()) dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin"]);
        // pipx and `pip install --user` put yt-dlp here, often outside a desktop session's PATH.
        if (!OperatingSystem.IsWindows()) dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        foreach (var dir in dirs)
            foreach (var name in names)
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
            }
        return null;
    }
}
