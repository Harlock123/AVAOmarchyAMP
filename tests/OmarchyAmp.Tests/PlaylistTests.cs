using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class PlaylistTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("omarchyamp-test").FullName;

    private string[] MakeFiles(params string[] names)
    {
        foreach (var n in names)
        {
            var path = Path.Combine(_dir, n);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, []);
        }
        return names.Select(n => Path.Combine(_dir, n)).ToArray();
    }

    [Fact]
    public void Folders_add_their_supported_files_in_order()
    {
        MakeFiles("b/2.mp3", "a/1.flac", "notes.txt", "c.ogg");
        var list = new Playlist();
        Assert.Equal(3, list.Add([_dir]));
        Assert.Equal(["1", "2", "c"], list.Tracks.Select(t => t.Title));
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=jfKfPfyJRdk", "youtube.com/watch?v=jfKfPfyJRdk")]
    [InlineData("https://youtu.be/jfKfPfyJRdk", "youtu.be/jfKfPfyJRdk")]
    [InlineData("https://artist.bandcamp.com/track/song/", "artist.bandcamp.com/track/song")]
    [InlineData("https://radio.example.com/jazz.mp3", "jazz")]
    [InlineData("http://radio.example.com:8000/stream", "radio.example.com/stream")]
    public void Untitled_addresses_get_readable_titles(string url, string title) => Assert.Equal(title, new Track(url).Title);

    [Fact]
    public void Next_stops_at_the_end_unless_repeating()
    {
        var list = new Playlist();
        list.Add(MakeFiles("1.mp3", "2.mp3"));
        Assert.Equal("1", list.Next()!.Title);
        Assert.Equal("2", list.Next(automatic: true)!.Title);
        Assert.Null(list.Next(automatic: true));

        list.Repeat = RepeatMode.All;
        Assert.Equal("1", list.Next(automatic: true)!.Title);
        list.Repeat = RepeatMode.One;
        Assert.Equal("1", list.Next(automatic: true)!.Title);
        Assert.Equal("2", list.Next()!.Title); // pressing Next still moves on
    }

    [Fact]
    public void Shuffle_plays_every_track_once_before_repeating()
    {
        var list = new Playlist(new Random(42));
        list.Add(MakeFiles(Enumerable.Range(1, 10).Select(i => $"{i}.mp3").ToArray()));
        list.Shuffle = true;
        var played = new List<string>();
        for (var i = 0; i < 10; i++) played.Add(list.Next(automatic: true)!.Title);
        Assert.Equal(10, played.Distinct().Count());
        Assert.Null(list.Next(automatic: true));
    }

    [Fact]
    public void Removing_a_track_before_the_current_one_keeps_it_current()
    {
        var list = new Playlist();
        list.Add(MakeFiles("1.mp3", "2.mp3", "3.mp3"));
        list.Select(2);
        list.RemoveAt(0);
        Assert.Equal("3", list.Current!.Title);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
